# 0026. Optional substream chains in producer pipeline + per-substream runnability gate

- Date: 2026-05-20
- Status: Accepted
- Related: [ADR-0011](0011-shared-source-capture-refcount.md) (shared-capture refcount, demand-driven hardware), [ADR-0015](0015-branch-gating-via-inter-elements.md) (inter-element fan-out), [ADR-0023](0023-producer-audio-gate-by-first-video-buffer.md) (producer audio gate by first video buffer — narrowed, not superseded).

## Context

Until this ADR, the Source media plane treated video + audio as a non-decomposable pair. `CapturePipelineHost.OpenAsync` always built BOTH a video chain and an audio chain into a single GstPipeline. `RtspServerHost.TryMountFactory`'s runnability gate required all six fields (`capture.{video,audio}.deviceId`, `capture.{video,audio}.format`, `encoder.{video,audio}.element`) to be populated. `RtspLaunchBuilder.Build` hard-threw if either format was null. The `PreviewEndpoints.StreamMjpeg` path bypassed the gate entirely and hit a defensive throw in `CapturePipelineHost.OpenAsync` (Bug #3a, 2026-05-20).

This was fine while real operator setups always had both substreams configured. The 2026-05-20 test-machine triage exposed two scenarios where the all-or-nothing model becomes blocking:

1. **Audio capture endpoints invisible to user-session WASAPI** (RDP / RustDesk virtualization — see [`project-rdp-session-blocks-wasapi2`](../../../C:/Users/admin/.claude-personal/projects/D--Projects-claude-p-RizoCast/memory/project_rdp_session_blocks_wasapi2.md)). The operator wanted to verify video capture before adding audio later; the gate refused to do anything until both were configured.
2. **DeckLink Mini Recorder is video-only by operator design.** The catalog still exposes a `dlb:audio:in:0` entry, but for the operator's actual workflow it is just noise that auto-seed used to pick + then preview / RTSP would fail because there was no real audio signal arriving on SDI.

Operator requirement (2026-05-20): "if audio does not work, try to show video; if video does not work, try to show audio levels". Either substream must be usable alone, and the runtime must not require both.

ADR-0011's shared-capture-refcount and ADR-0015's inter-element fan-out remain in force — those were never about whether both substreams exist, they're about how multiple consumer kinds (preview, rtsp) share a single producer. ADR-0023's audio gate addressed a producer-side ~50–200 ms audio pre-fill that only matters when there is a video frame to align against; with no video chain the gate has nothing to do.

### Why not split into two independent producer pipelines

Considered and rejected (operator-confirmed 2026-05-20):

- Splitting into video-producer + audio-producer would require per-substream lifecycle refcounts (`AcquireAsync("preview-video", ...)` vs `AcquireAsync("preview-audio", ...)`), per-substream RTSP mount points, and consumer-side A/V re-alignment via monotonic timestamps.
- ~3 days of refactor + 2 new ADRs vs ~1 day for optional-chains.
- Hot-swap was the main scenario where split-producer wins, and operator explicitly excluded hot-swap: "hot-swap is not needed; if a device drops out, we stop its consumers, if any". For our use case the single-producer architecture remains correct.

### Why not delete decklink-audio from the catalog

Considered and rejected. The operator confirmed decklink should "stay in catalog" — filtering it out would be a hidden behavior gap operator did not ask for, and a future operator with a real SDI audio signal might legitimately use it. The optional-chain design lets the operator clear the audio fields manually when they want video-only without us deciding for them.

## Decision

### Per-substream runnability check

`RizoCast.Contracts.Source.SourceConfigRunnability` exposes:

- `CheckVideoRunnability(SourceConfig)` → `SubstreamRunnability { IsRunnable, MissingFields }`. Three-field gate (`capture.video.deviceId`, `capture.video.format`, `encoder.video.element`).
- `CheckAudioRunnability(SourceConfig)` → same shape, three audio fields.
- `CheckRunnability(SourceConfig)` → `RunnabilityResult { Video, Audio, IsAnyRunnable, IsFullyRunnable, AllMissingFields }`.

`RunnabilityResult.IsAnyRunnable == true` iff at least one substream is runnable — that is the new "can the producer pipeline open?" predicate. `IsFullyRunnable` is retained for diagnostic / future-use callers but no production gate currently asserts it.

### Producer pipeline build

`CapturePipelineHost.OpenAsync` now:

1. Computes `CheckVideoRunnability` + `CheckAudioRunnability` at entry.
2. Defensive throw iff NEITHER is runnable (catches gate bugs in callers; the throw replaces the former always-throw on null format).
3. Builds the video chain (videoSrc → convert → caps → tee → intervideosink, plus first-buffer probe on intervideosink.sink) ONLY when video is runnable.
4. Builds the audio chain (audioSrc → convert → caps → tee → level tap + interaudiosink) ONLY when audio is runnable.
5. Constructs the ADR-0023 audio publication valve (`audio_inter_gate`, `drop=true`) ONLY when BOTH chains are present. When audio runs alone there is no video first-buffer event to align against, so the gate is omitted and audio flows immediately. The video first-buffer probe still opens the gate via the existing null-conditional call (`audioInterGate?.Prop("drop", false)`).
6. Installs a fallback first-buffer probe on `interaudiosink.sink` when only the audio chain is built (so OpenAsync still has a producer-ready signal — consumer pipelines via `interaudiosrc` need the producer to have emitted ≥1 buffer before caps negotiation completes).
7. Constructs `LevelsCollector` only when audio chain was built.

### RTSP launch string

`RtspLaunchBuilder.Build` becomes conditional:

- Video branch emitted iff video runnable; `pay0`/`pt=96` slot taken by video.
- Audio branch emitted iff audio runnable. `pay`-element index passed via new `payIndex` param to `EncoderLaunchBuilder.AppendAudioEncoderAndPayloader`:
  - Both chains present: first audio track = `pay1` (pt=97), subsequent tracks `pay2..payN`.
  - Audio-only: first audio track = `pay0` (pt=96), subsequent tracks `pay1..payN-1`.
- Audio gate at producer is conditional; the gst-rtsp-server side just sees whatever SDP comes out of the assembled pipeline.

### Per-endpoint runnability gates

| Endpoint | Gates on | Failure |
| --- | --- | --- |
| `GET /api/capture/preview` (MJPEG) | `video.IsRunnable` | 409 `config_not_runnable` with `details.substream="video"` + `details.missingFields=[...]`. |
| `GET /api/capture/levels` | `audio.IsRunnable` | 409 `config_not_runnable` with `details.substream="audio"` + `details.missingFields=[...]`. |
| `RtspServerHost.TryMountFactory` | `IsAnyRunnable` | Factory not mounted; ConfigChanged re-evaluates on next config write. |
| `RtspServerHost.IsConfigRunnable` (boot defer) | `IsAnyRunnable` | Boot defers BindAndAttach until next ConfigChanged brings runnability. |
| `SourceStartupHostedService.IsRunnable` (seeder skip) | `IsAnyRunnable` | Seeder skips re-run only when at least one substream is already runnable. |

### Runtime device failure (per operator)

Out of scope for this ADR. Operator policy: "if a device drops out, we stop its consumers, if any". The minimum behavior is preserved by existing producer-bus ERROR handling — a failing chain will tear down the producer + all consumers. Per-substream isolation (one chain dying without killing the other) is deferred to a separate ADR when there is a concrete operator use case.

## Consequences

- **ADR-0011 unchanged.** Single producer, single lifecycle refcount, shared across consumer kinds. The PER-KIND part of ADR-0011 (preview vs rtsp consumer kinds) is orthogonal to per-SUBSTREAM (video vs audio chain).
- **ADR-0023 narrowed, not superseded.** The audio publication valve still exists and still opens on first video buffer — but only when both chains are present. Audio-only configurations do not need the valve.
- **ADR-0019 unchanged.** `do-timestamp=false` on consumer inter sources still applies; PTS is end-to-end producer-stamped where chains exist.
- **error-catalog.md updated.** `config_not_runnable` 409 response now carries `details.substream` to disambiguate video vs audio missing-field sets.
- **No backward-compatibility surface.** RTSP clients that hard-coded "pay0 = video, pay1 = audio" need to read SDP — but those clients were always supposed to. VLC, gst-launch, and dash.js all derive payload assignment from SDP.

## Implementation summary

- `src/RizoCast.Contracts/Source/SourceConfigRunnability.cs` — `SubstreamRunnability`, `RunnabilityResult`, `CheckRunnability` / `CheckVideoRunnability` / `CheckAudioRunnability`.
- `src/RizoCast.MediaCore.Source/Pipeline/CapturePipelineHost.cs` — `OpenAsync` per-substream conditional build, conditional audio gate, audio-only first-buffer fallback probe, conditional `LevelsCollector` construction.
- `src/RizoCast.MediaCore.Source/Rtsp/RtspLaunchBuilder.cs` — conditional video / audio branches, `audioBasePayIndex` plumbed.
- `src/RizoCast.MediaCore.Source/Encoding/EncoderLaunchBuilder.cs` — `AppendAudioEncoderAndPayloader` parameter renamed `trackIndex` → `payIndex` with global numbering.
- `src/RizoCast.MediaCore.Source/Rtsp/RtspServerHost.cs` — `IsConfigRunnable` + `TryMountFactory` use `IsAnyRunnable` + `AllMissingFields`.
- `src/RizoCast.Source/Api/PreviewEndpoints.cs` — gates on `CheckVideoRunnability`.
- `src/RizoCast.Source/Api/LevelsEndpoint.cs` — gates on `CheckAudioRunnability`.
- `src/RizoCast.Source/Api/ErrorResults.cs` — `JsonForRunnability` canonical helper.
- `src/RizoCast.Source/Hosting/SourceStartupHostedService.cs` — `IsRunnable` predicate aligned to `IsAnyRunnable`.
- `docs/error-catalog.md`, `docs/api.md` — endpoint behavior + error envelope details documented.
