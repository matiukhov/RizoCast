import { useEffect, useRef, useState } from 'react';

// Auto-retry backoff after the stream ends: 1, 2, 4, capped 10 s. Mirrors the
// capture-feed WS reconnect so a host restart restores the preview on its own.
const RETRY_BACKOFF_MS = [1_000, 2_000, 4_000, 10_000];

/**
 * REWORK(W10.10 J2): currently UNMOUNTED — the per-source endpoint this component
 * targets was deleted in W10.9 I3 (preview is device-scoped:
 * GET /api/devices/{name}/preview). J2 adapts this lifecycle pattern (explicit src
 * teardown, backoff remount) into a device-scoped DevicePreviewImage on the Devices page.
 *
 * MJPEG-based preview (ADR-0021). The browser binds &lt;img src&gt; to the multipart
 * endpoint and swaps decoded bitmaps in place natively — no polling, no blob URLs, no
 * canvas, no subscribe/unsubscribe ceremony.
 *
 * The HTTP connection's open/close IS the subscription:
 *  - Mount: browser opens GET /api/capture/preview. Server's MJPEG handler acquires
 *    the "preview" lifecycle handle and starts pushing frames.
 *  - Unmount / tab close / navigation: the unmount effect forces the browser to abort
 *    the underlying request (see the explicit src reset below for why this cannot be
 *    left to the browser alone). Server catches the cancel, disposes the handle,
 *    producer enters its standard 15 s grace.
 *  - Server stop / config change: PreviewConnectionRegistry.CancelAllAsync triggers
 *    cancellation on every active stream; the &lt;img&gt; fires onError.
 */
export function PreviewImage(): React.JSX.Element {
  // Nonce in the URL forces a fresh request when the operator clicks Retry — without
  // it the browser may serve a stale ended response from cache despite Cache-Control:
  // no-store.
  const [nonce, setNonce] = useState(0);
  const [stalled, setStalled] = useState(false);
  const imgRef = useRef<HTMLImageElement>(null);
  const retryTimer = useRef<number | null>(null);
  const attempt = useRef(0);

  // Unmount must explicitly tear down the MJPEG request. Removing the <img> from DOM
  // is NOT sufficient for `multipart/x-mixed-replace` streams: Chrome (confirmed
  // 2026-05-17) keeps the underlying HTTP socket alive after the element is gone, so
  // Kestrel's WriteAsync continues to succeed (bytes drain into the kernel buffer
  // which the browser silently discards), RequestAborted never fires, and the server's
  // "preview" lifecycle handle is never disposed. Result: producer pipeline stays
  // open with refcount=1 forever, hardware never closes, log shows
  // preview-frame-progress climbing indefinitely after the operator left the page.
  // Replacing src with an empty data: URI forces the browser to cancel the in-flight
  // multipart request immediately (the new src resolves locally, so the old fetch is
  // dropped). The transparent-pixel GIF avoids onError side-effects that would fire
  // for an unresolvable src; we also clear the ref's complete-state by reassigning
  // outside React so the unmount path doesn't race with a pending paint.
  useEffect(() => {
    const node = imgRef.current;
    return () => {
      // Cancel any pending auto-retry so it doesn't bump nonce on an unmounted tree.
      if (retryTimer.current !== null) window.clearTimeout(retryTimer.current);
      if (node) {
        node.src = 'data:image/gif;base64,R0lGODlhAQABAAAAACw=';
      }
    };
  }, []);

  return (
    <div className="preview-image">
      <img
        ref={imgRef}
        src={`/api/capture/preview?n=${nonce}`}
        alt="preview"
        // --stalled hides the <img> while disconnected so the dead host's last decoded
        // frame doesn't sit frozen behind the banner (an <img> keeps its last bitmap
        // until a new src resolves). The container's black background shows through.
        className={`preview-image__slot${stalled ? ' preview-image__slot--stalled' : ''}`}
        onLoad={() => {
          // The MJPEG stream fires onLoad on the FIRST frame (browsers don't surface
          // per-part load events). Once we've seen a frame we know the connection is
          // healthy; reset backoff and clear any stalled banner from a prior reconnect.
          attempt.current = 0;
          if (stalled) setStalled(false);
        }}
        onError={() => {
          // onError fires when the stream ends (server cancelled the response, e.g.
          // runtime/stop or config change) or the host died. Show the banner, then
          // auto-retry on a backoff so a host restart restores the preview without the
          // operator clicking Retry — mirrors the capture-feed WS reconnect. The manual
          // button stays as an immediate override.
          setStalled(true);
          if (retryTimer.current !== null) window.clearTimeout(retryTimer.current);
          const delay = RETRY_BACKOFF_MS[Math.min(attempt.current, RETRY_BACKOFF_MS.length - 1)] ?? 10_000;
          attempt.current++;
          retryTimer.current = window.setTimeout(() => setNonce((n) => n + 1), delay);
        }}
      />
      {stalled && (
        <div className="preview-image__error" role="alert">
          Preview stream disconnected.{' '}
          <button
            type="button"
            className="preview-image__retry"
            onClick={() => {
              // Immediate reconnect: cancel the scheduled auto-retry and reset backoff
              // so the next failure (if any) starts from the short delay again.
              if (retryTimer.current !== null) window.clearTimeout(retryTimer.current);
              attempt.current = 0;
              setNonce((n) => n + 1);
            }}
          >
            Retry
          </button>
        </div>
      )}
    </div>
  );
}
