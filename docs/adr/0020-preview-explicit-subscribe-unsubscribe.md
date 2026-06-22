# 0020. Preview lifecycle via explicit subscribe / unsubscribe (replaces sliding TTL)

- Date: 2026-05-15
- Status: Superseded by [ADR-0021](0021-preview-mjpeg-stream.md)
- Related: [ADR-0011](0011-shared-source-capture-refcount.md) (shared-capture refcount + 15 s producer grace), [ADR-0015](0015-branch-gating-via-inter-elements.md) (inter-element fan-out), [api.md](../api.md), [phase-1b.md](../phases/phase-1b.md).
- Supersedes (partial): the "Preview subscriber" section of [ADR-0011](0011-shared-source-capture-refcount.md) — specifically the 2 s sliding-TTL session model and the `PreviewSessionRegistry` + `PreviewSessionSweeper` machinery it implied.

## Context

The W1b4 implementation of `GET /api/capture/preview` and `/levels` inferred listener
liveness from poll cadence:

- The frontend generated a UUID per tab via `crypto.randomUUID()`, cached it in
  `sessionStorage`, and sent it as `X-RizoCast-Preview-Session` on every 100 ms poll.
- The server's `PreviewSessionRegistry` held a `"preview"` lifecycle handle keyed by that
  UUID. Each poll Touch'd the entry, sliding a 2 s expiry forward.
- A 500 ms `PreviewSessionSweeper` removed expired entries; expiry disposed the
  handle, decremented the per-kind refcount, and tore down the preview consumer
  pipeline (per ADR-0011 "consumer tears immediately on 1 → 0").

The 2 s window was sized to handle one-tick gaps from network jitter and the
visibility-aware poll-pause in the frontend.

### Failure observed (2026-05-15)

On the operator's dev machine (Lenovo Legion 5 Pro, Lenovo FHD webcam mf:video:0,
WASAPI default mic), entering the Preview tab and Alt-Tabbing twice produced:

1. CPU pegged + Chrome RAM growing to ~2.4 GB.
2. External monitors disconnecting (Windows GPU TDR — display driver reset).
3. `Source.Host.exe` crashing with `GLib-ERROR: failed to allocate 3,686,543 bytes`
   (≈ 1280×720×4 — full-frame RGBA-sized buffer pool allocation during caps
   negotiation in the rebuilt preview consumer pipeline).

The log sequence at crash time:

```
10:33:46  preview-session-expired
10:33:47  branch-pipeline-dispose · kind=preview
10:33:47  capture-grace-start (15s)
10:33:48  capture-grace-cancelled — pipeline kept open
10:33:48  Preview consumer pipeline built (2nd time)
10:33:49  GLib-ERROR ...  ← crash
```

Pattern: each Alt-Tab > 2 s ⇒ TTL expires ⇒ consumer pipeline disposed ⇒ Alt-Tab back
⇒ Touch ⇒ rebuild. The producer's 15 s grace timer saved it from a full hardware
reopen, but the consumer pipeline rebuilt on every cycle. On the second rebuild a
downstream allocation failed — likely fragmentation in the producer's MediaFoundation
/ inter-element buffer pools after rapid attach/detach.

Frontend symptoms (Chrome RAM, monitor TDR) also point to leaked decoded image data
in the visible JPEG poller plus mfvideosrc D3D11 surfaces not releasing cleanly
across consumer recycles.

### Root cause

The TTL model required the consumer pipeline to support rapid open/close cycles
that GStreamer plugins (gst-plugins-bad / inter-elements / mfvideosrc) do not
guarantee. Any browser-side pause longer than 2 s — Alt-Tab, OS sleep, GC pause,
network reload — triggered a teardown / rebuild cycle that the underlying media
stack could not tolerate indefinitely.

## Decision

**Replace the TTL machinery with an explicit, operator-driven subscription model.**

### Server

- New `PreviewSubscriberRegistry` (singleton) holds `IAsyncDisposable` lifecycle handles
  keyed by client-generated `subscriptionId`. No timers, no sweeper.
- New `POST /api/capture/preview/subscribe` — body `{ "subscriptionId": "<uuid>" }` —
  acquires a `"preview"` lifecycle handle. Idempotent for the same id.
- New `POST /api/capture/preview/unsubscribe` — same body — disposes the handle.
  Refcount → 0 arms the standard 15 s producer grace (ADR-0011 unchanged).
- `GET /api/capture/preview` and `GET /api/capture/levels` become **pure reads**:
  no session header, no acquire, no Touch. Read the latched frame / RMS snapshot,
  return 200 if present, 503 otherwise.
- `POST /api/runtime/stop` calls `PreviewSubscriberRegistry.ClearAllAsync` to force-release
  every outstanding handle (operator's "stop now" wins, same role the old
  `ClearAllAsync` played).
- `RtspServerHost.OnConfigChanged` calls `ClearAllAsync` on config recycle so a stale
  tab's next poll observes the new config rather than racing the still-cached one.
- `PreviewSessionRegistry` and `PreviewSessionSweeper` types removed entirely. No
  backward-compat aliases (CLAUDE.md §Никакого backward-compatibility кода).

### Frontend

- `PreviewPage` owns the subscription:
  - On mount: `POST /preview/subscribe` with `crypto.randomUUID()` id.
  - On unmount: `POST /preview/unsubscribe` with `keepalive: true`.
  - On `pagehide`: `navigator.sendBeacon('/preview/unsubscribe', ...)` so tab close
    / navigation away / browser quit fire the unsubscribe even when fetch is cancelled
    by the browser unload.
- `PreviewImage` and `LevelsMeter` drop the `sessionId` prop and the
  `X-RizoCast-Preview-Session` header. They poll the GET endpoints unchanged.
- `usePreviewSessionId` hook removed — no per-tab persisted UUID needed.

### Audio levels — transient capture (companion change)

Operator note during the redesign: short hand-claps were invisible on the meter even
during normal operation, independent of the TTL bug. Cause: the producer-side
`level` element used `interval=100ms` with default `peak-ttl=0` — a 20 ms clap
landed entirely within one 100 ms peak window, was reported once, then the next
window's peak (already back to baseline) overwrote the snapshot before the
100-ms-cadence frontend poll could read it.

Companion fix in `CapturePipelineHost`:

- `interval=50ms` — halves the peak/rms window so transients have their own slot.
- `peak-ttl=300ms` — the level element holds the most-recent peak across ~6 message
  intervals. Every clap registers in ≥ 3 consecutive snapshots, so 100 ms client
  polls cannot miss it.
- `peak-falloff=40 dB/s` — held peak decays gracefully back to baseline after TTL.

Frontend `LevelsMeter` already has a 0.96-per-100ms peak-hold decay; the two layers
stack additively (server holds 300 ms, client extends visual lifetime to ~1 s) with
no double-counting.

### Trade-off: lost-cleanup leak

If a tab is hard-killed without firing `pagehide` (process crash, OS hard kill,
browser sandbox eviction), the subscription stays registered until the operator
presses Stop in the SourceAdminClient. Operator explicitly chose this trade-off:
*"если не осталось слушателей и RTSP клиентов, то ждем 15 секунд и закрываем подключение
к железу (если это сложно, то сразу закрываем подключение к железу)"* — leak
acceptable, no heartbeat machinery required.

The producer 15 s grace timer (ADR-0011) continues to apply for the normal case where
all listeners cleanly unsubscribe.

## Consequences

**Positive.**

- No consumer-pipeline rebuild churn. Alt-Tab is a no-op at the GStreamer level —
  the producer + preview consumer pipeline stay open across tab focus changes.
- Removes the 500 ms `PreviewSessionSweeper` background loop and one timer-driven
  state machine.
- Endpoint surface is simpler: no required header, no per-tab UUID plumbing.
- Symmetric model for RTSP and preview — both are now "long-lived consumers" that
  acquire on explicit start and release on explicit stop; ADR-0011's "consumer
  tears immediately on 1 → 0" still holds, but the trigger for that 1 → 0
  transition for preview is the unsubscribe request, not a timer.

**Negative.**

- Tab hard-kill leaks the subscription until `/api/runtime/stop`. Operator-tolerable.
- The frontend has slightly more code at mount/unmount (subscribe call + beacon
  registration + cleanup branch). Trade-off accepted; the alternative TTL design
  hid this complexity in the server's sweeper but caused the very failure this ADR
  resolves.
- The 503 "preview unavailable" path now means "no subscriber" more often than
  "pipeline opening" — `PreviewUnavailable` error code's docstring updated to
  reflect both cases; recovery instructions point to `/subscribe`.

**Unchanged.**

- ADR-0011 §"Producer 15 s grace timer" still applies between the last consumer
  release and hardware close.
- ADR-0011 §"Demand-driven hardware" still applies — hardware does not open on
  process start or passive status calls; the first `/subscribe` (or
  `/api/runtime/start`'s manual handle, or an RTSP client connecting) is the
  trigger.
- ADR-0015 inter-element topology untouched.

## Implementation

Code:

- `src/RizoCast.MediaCore.Source/Preview/PreviewSubscriberRegistry.cs` — new.
- `src/RizoCast.MediaCore.Source/Preview/PreviewSessionRegistry.cs` — deleted.
- `src/RizoCast.MediaCore.Source/Preview/PreviewSessionSweeper.cs` — deleted.
- `src/RizoCast.MediaCore.Source/MediaCoreServicesExtensions.cs` — DI updated.
- `src/RizoCast.MediaCore.Source/Pipeline/CapturePipelineHost.cs` — level element
  retuned (interval / peak-ttl / peak-falloff).
- `src/RizoCast.MediaCore.Source/Rtsp/RtspServerHost.cs` — uses new registry on
  config recycle.
- `src/RizoCast.Source/Api/PreviewEndpoints.cs` — new subscribe / unsubscribe
  endpoints, GET turned into a pure read.
- `src/RizoCast.Source/Api/LevelsEndpoint.cs` — pure read; no session header.
- `src/RizoCast.Source/Runtime/RuntimeEndpointHandlers.cs` — Stop uses new registry.
- `src/RizoCast.Contracts/Errors/ErrorCodes.cs` — `PreviewSessionRequired` →
  `PreviewSubscriptionIdRequired`; `PreviewUnavailable` docstring updated.
- `clients/SourceAdminClient/src/hooks/usePreviewSessionId.ts` — deleted.
- `clients/SourceAdminClient/src/pages/Preview/PreviewPage.tsx` — owns
  subscribe / unsubscribe.
- `clients/SourceAdminClient/src/pages/Preview/PreviewImage.tsx` — no session
  header; explicit probe.src release to fix the decoded-bitmap leak.
- `clients/SourceAdminClient/src/pages/Preview/LevelsMeter.tsx` — no session header.
- `clients/SourceAdminClient/src/api/contracts.ts` — error code renamed.

Docs in same PR:

- This ADR (0020).
- `docs/adr/0011-shared-source-capture-refcount.md` — Status note pointing to 0020 for the
  preview-subscriber sub-section.
- `docs/api.md` — `/preview/subscribe`, `/preview/unsubscribe` added; session header
  language removed from `/preview` and `/levels` sections.
- `docs/error-catalog.md` — `preview_subscription_id_required` row replaces the old
  `preview_session_required` row.
- `docs/phases/phase-1b.md` and `docs/phases/phase-1b-plan.md` — preview subscriber
  model rewritten.
- `docs/ux/source-admin.md` — Preview tab section reflects the new lifecycle.
- `CLAUDE.md` — no change required (the existing "preview/levels long-lived consumer"
  language already matches).
