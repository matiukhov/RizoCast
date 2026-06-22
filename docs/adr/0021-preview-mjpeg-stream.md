# 0021. Preview as MJPEG stream (multipart/x-mixed-replace), HTTP request = lifecycle

- Date: 2026-05-15
- Status: Accepted
- Related: [ADR-0011](0011-shared-source-capture-refcount.md) (shared-capture refcount + 15 s producer grace), [ADR-0020](0020-preview-explicit-subscribe-unsubscribe.md) (superseded by this ADR).
- Supersedes: [ADR-0020](0020-preview-explicit-subscribe-unsubscribe.md). The explicit subscribe / unsubscribe ceremony, `PreviewSubscriberRegistry`, the `PreviewSubscriptionIdRequired` error code, and the `pagehide`-beacon machinery are all removed.

## Context

ADR-0020 replaced the prior 2 s sliding-TTL preview session model with an explicit subscribe/unsubscribe pair. The frontend posted to `/subscribe` on PreviewPage mount and `/unsubscribe` on unmount (plus a `navigator.sendBeacon` on `pagehide`); the server's `PreviewSubscriberRegistry` held a `"preview"` lifecycle handle per registered subscription id.

The preview image itself was still pulled by JS polling: `GET /api/capture/preview` at 10 Hz, blob URL + `URL.createObjectURL`, off-screen `Image.decode()` to avoid a flash, then swap onto a visible `<img>`.

### Failure observed (2026-05-15, post-ADR-0020 deploy)

Operator left the Preview tab open. Within ~2 minutes:

- Chrome RAM grew unbounded (~100 MB / min).
- CPU pegged.
- Windows GPU driver crashed (TDR — external monitor disconnected).
- Host log: `GLib-ERROR: failed to allocate 777746 bytes` from the producer pipeline.

Root causes:

1. **`useEffect(... , [error])` on `PreviewImage` and `LevelsMeter`.** Every `setError(null)` after a recovered 503 (or `setError(...)` on a new failure) re-ran the effect → new parallel polling loop. Old loops set `cancelled=true` but their in-flight fetches, Image objects, and decoded bitmaps stayed alive until GC. After several error/recover cycles, N polling loops ran in parallel.
2. **Double-decode per frame.** `Image.decode()` produced a decoded RGBA bitmap in VRAM (~8 MB at 1080p × 10 fps); the visible `<img>` then decoded the SAME blob URL a second time. With N parallel loops × 2 decodes × ~10 fps the GPU memory pressure exhausted the driver.
3. **Producer-side back-pressure.** Aggressive N-loop polling pulled JPEGs faster than the appsink could emit; the `queue` in the preview branch backed up, hitting the GLib OOM.

ADR-0020 was the right architectural call (no inferred liveness, no churn under tab throttling) but it kept the client-driven decode/blob/swap pattern, which produced a different class of memory bug.

## Decision

Switch `GET /api/capture/preview` to **MJPEG** (`multipart/x-mixed-replace; boundary=rzc-preview-frame`). The HTTP request lifecycle IS the lifecycle:

- **Open:** the server's handler calls `ICaptureLifecycle.AcquireAsync("preview", connectionId, RequestAborted)`, registers the connection's CTS in `PreviewConnectionRegistry`, writes the multipart headers, and streams parts.
- **Steady state:** each `PreviewFrameStore.WaitForUpdateAsync` await returns the next latched JPEG (the producer-side appsink writes via `Set`, which pulses a shared `TaskCompletionSource`). The handler writes a part and flushes.
- **Close:** client disconnect cancels `RequestAborted`, the loop exits, the `using` disposal of the lifecycle handle decrements the refcount; the standard 15 s ADR-0011 producer grace timer arms on refcount→0.
- **Force-close (runtime/stop, config-change):** `PreviewConnectionRegistry.CancelAllAsync` fires every connection's CTS; streams exit via `OperationCanceledException`, handles dispose.

The frontend becomes a single `<img src="/api/capture/preview">`. No polling, no blob URLs, no `Image.decode()`, no parallel-loop accumulation, no subscribe/unsubscribe ceremony.

`POST /api/capture/preview/subscribe` and `/unsubscribe` are removed. `PreviewSubscriberRegistry` is replaced by `PreviewConnectionRegistry` (tracks per-connection `CancellationTokenSource`, exposes `CancelAllAsync`). `ErrorCodes.PreviewSubscriptionIdRequired` is removed.

## Consequences

### Wins

- **No client-side memory bug class.** The browser's native MJPEG handling swaps decoded bitmaps in place on the existing `<img>` element. Zero JS object lifecycle to leak.
- **No useEffect-dep race.** No polling loop on the preview image at all.
- **No producer back-pressure.** The server pushes at the producer's appsink cadence, never faster; slow clients back-pressure Kestrel directly via the write socket.
- **Simpler lifecycle.** The HTTP request open/close IS the subscribe/unsubscribe. No `pagehide` beacon, no `navigator.sendBeacon`, no "hard-kill leaks until /runtime/stop" trade-off — TCP/HTTP already handles that.
- **Same GPU TDR + GLib-OOM fix as ADR-0020.** No acquire/release churn from poll cadence inference.

### Costs

- **JPEG-only preview transport.** The MJPEG endpoint is bound to `image/jpeg` parts. Switching to a different codec for the preview branch (e.g. `image/webp` for bandwidth) is a future ADR. Today this is fine — the preview branch is dedicated to JPEG via `jpegenc` (W1b2/P4).
- **No per-frame metadata headers.** The previous endpoint emitted `X-Preview-Generated-At` / `X-Preview-Width` / `X-Preview-Height`. With multipart the browser doesn't surface part headers to JS. The operator doesn't need these in the UI; the JSON-Lines log records the appsink's frame timing.
- **`GET /api/capture/levels` still uses JSON polling.** Levels need numeric per-channel data, not a streaming image. The poll loop there got the `useEffect` `[error]` fix (via `errorRef` mirror) so it no longer accumulates parallel loops, but it remains a poll.
- **Browser `<img>` does not auto-retry MJPEG on disconnect.** When the server cancels the response (runtime/stop, config change) the operator sees a manual "Retry" button. Acceptable — config changes are operator-initiated, the operator is already at the UI.
- **The previous `pagehide` beacon hard-kill trade-off is fully gone.** TCP RST on tab kill disposes the handle deterministically.

### Invariants surfaced

- The preview branch's `jpegenc` element is the only producer of `PreviewFrameStore` writes (W1b2/P4 unchanged). Format change there requires updating the MJPEG endpoint's part `Content-Type`.
- `PreviewFrameStore.Clear()` is a stream-end signal (returns `null` from `WaitForUpdateAsync`); every consumer must treat null as "close cleanly".
- `PreviewConnectionRegistry.CancelAllAsync` must run BEFORE `ICaptureLifecycle.ForceCloseAsync` in any teardown path — otherwise streaming endpoints block on `WaitForUpdateAsync` indefinitely after the producer's gone.
- `RtspServerHost.OnConfigChanged` and `RuntimeEndpointHandlers.Stop` both honour this ordering.

## Implementation notes

- Boundary string: `rzc-preview-frame` (ASCII-safe; JPEG SOI `0xFFD8` can't collide).
- Each part: `Content-Type: image/jpeg`, `Content-Length: <n>`, then `<jpeg>`, then `\r\n`.
- Per-frame `body.FlushAsync(ct)` so Kestrel doesn't buffer and stall the swap.
- Initial frame: if the latch is non-null at open time, push it immediately before entering the wait loop. Avoids a ~100 ms blank-image gap on tab re-open.
- `X-Accel-Buffering: no` set for future-proofing against reverse proxies that might otherwise buffer the response.
