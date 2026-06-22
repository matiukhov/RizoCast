/**
 * Generic MJPEG preview image — the shared engine behind both the device-scoped preview
 * (GET /api/devices/{name}/preview, ADR-0057 (d)) and the per-source raw preview
 * (GET /api/sources/{id}/preview, ADR-0069).
 *
 * WHY this teardown pattern matters: Chrome does NOT cancel `multipart/x-mixed-replace` streams
 * when the `<img>` element is removed from DOM. Only explicitly replacing `src` cancels the
 * underlying HTTP socket. Without this, the server's preview pipeline never disposes and the source
 * hardware stays acquired (refcount never reaches 0 → no 15 s grace close) forever. The unmount
 * effect below swaps `src` for a transparent GIF to force the abort. See ADR-0015 / the deleted
 * per-source PreviewImage.tsx for the full analysis this pattern descends from.
 */

import { useEffect, useRef, useState } from 'react';

/** Auto-retry backoff after the stream ends: 1, 2, 4, capped 10 s. */
const RETRY_BACKOFF_MS = [1_000, 2_000, 4_000, 10_000];

interface PreviewImageProps {
  /** Endpoint URL WITHOUT the cache-busting nonce — the component appends `?n=<nonce>`. */
  endpoint: string;
  /** Accessible label / alt text identifying what is being previewed (device or source name). */
  label: string;
}

/**
 * Renders an MJPEG stream from {@link PreviewImageProps.endpoint}: mounts an `<img>`, detects stalls
 * via `onError`, retries with backoff, and explicitly cancels the stream on unmount (the Chrome
 * multipart socket-keep-alive workaround). Stateless beyond its own retry bookkeeping — callers own
 * mount/unmount (closing a modal unmounts this → the stream is torn down server-side).
 */
export function PreviewImage({ endpoint, label }: PreviewImageProps): React.JSX.Element {
  // Nonce forces a fresh request on retry — without it the browser may serve a cached ended
  // response despite Cache-Control: no-store.
  const [nonce, setNonce] = useState(0);
  const [stalled, setStalled] = useState(false);
  // Server-reported failure reason (e.g. "device busy", "desktop_capture_unavailable"). `<img>.onError`
  // exposes no response body, so on a STARTUP failure we fetch the endpoint once to read the error text
  // and show it in the banner. Null = no specific reason (clean disconnect / not yet probed).
  const [errorReason, setErrorReason] = useState<string | null>(null);
  const imgRef = useRef<HTMLImageElement>(null);
  const retryTimer = useRef<number | null>(null);
  const attempt = useRef(0);
  // True once any frame has rendered. An onError BEFORE the first frame = a startup failure worth probing
  // for a reason; an onError AFTER frames flowed = a normal end/disconnect (no probe, no scary message).
  const hasLoaded = useRef(false);

  // One-shot probe to surface the server's error text. Re-requests the endpoint: a non-2xx response
  // carries the JSON/text reason; a 2xx means it is actually streaming (the prior onError was transient)
  // so we abort immediately without consuming the body (which would hold a second preview connection open).
  const probeReason = (): void => {
    const sep = endpoint.includes('?') ? '&' : '?';
    const ctrl = new AbortController();
    void (async () => {
      try {
        const res = await fetch(`${endpoint}${sep}probe=err`, { signal: ctrl.signal });
        if (res.ok) {
          ctrl.abort();
          return;
        }
        const text = await res.text();
        let msg = text;
        try {
          const parsed: unknown = JSON.parse(text);
          if (parsed && typeof parsed === 'object') {
            const o = parsed as { error?: { message?: string }; message?: string };
            msg = o.error?.message ?? o.message ?? text;
          }
        } catch {
          // Plain-text body (the 503 path) — use as-is.
        }
        setErrorReason(msg.trim().slice(0, 300) || `HTTP ${res.status}`);
      } catch {
        // Aborted / network error — leave the generic banner.
      }
    })();
  };

  // CRITICAL: on unmount, explicitly cancel the MJPEG stream. Chrome keeps the HTTP socket alive
  // after the <img> is removed from DOM, so Kestrel's WriteAsync keeps succeeding and the server's
  // preview lifecycle handle is never disposed — the source stays acquired forever. Replacing src
  // with a 1×1 transparent GIF data URI forces the browser to abort the in-flight multipart request.
  useEffect(() => {
    const node = imgRef.current;
    return () => {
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
        // Append the cache-busting nonce with the right separator — the catalog endpoint already
        // carries a `?deviceId=…` query, so a second `?` would corrupt the URL.
        src={`${endpoint}${endpoint.includes('?') ? '&' : '?'}n=${nonce}`}
        alt={`${label} preview`}
        className={`preview-image__slot${stalled ? ' preview-image__slot--stalled' : ''}`}
        onLoad={() => {
          // MJPEG fires onLoad on the first frame. Reset backoff and clear any stale stall/error banner.
          attempt.current = 0;
          hasLoaded.current = true;
          if (stalled) setStalled(false);
          if (errorReason !== null) setErrorReason(null);
        }}
        onError={() => {
          // Fires when the stream ends (server cancel, runtime stop), the host died, or the endpoint
          // returned a non-image error (404/409/503 — e.g. source not runnable, device busy). Show stall
          // banner and schedule auto-retry with backoff.
          setStalled(true);
          // Only probe for a reason on a STARTUP failure (no frame ever rendered) — an onError after
          // frames flowed is a normal end, not a hardware error.
          if (!hasLoaded.current) probeReason();
          if (retryTimer.current !== null) window.clearTimeout(retryTimer.current);
          const delay =
            RETRY_BACKOFF_MS[Math.min(attempt.current, RETRY_BACKOFF_MS.length - 1)] ?? 10_000;
          attempt.current++;
          // Clear stalled when the timer fires — the reconnect is in progress; keeping the banner
          // visible would allow a second Retry click that spawns a duplicate request (nonce race).
          retryTimer.current = window.setTimeout(() => {
            setStalled(false);
            setNonce((n) => n + 1);
          }, delay);
        }}
      />
      {stalled && (
        <div className="preview-image__error" role="alert">
          {errorReason !== null ? `Preview failed: ${errorReason}` : 'Preview stream disconnected.'}{' '}
          <button
            type="button"
            className="preview-image__retry"
            onClick={() => {
              if (retryTimer.current !== null) window.clearTimeout(retryTimer.current);
              attempt.current = 0;
              setStalled(false);
              setErrorReason(null);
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
