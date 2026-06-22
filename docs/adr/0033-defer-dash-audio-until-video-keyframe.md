# 0033. Defer DASH audio publication until `cmafmux` confirms first video keyframe

- Date: 2026-05-21
- Status: Accepted
- Supersedes (partially): [ADR-0011 §Producer-side audio gate](0011-shared-source-capture-refcount.md) — clarifies that Receiver-side LL-DASH adds its own keyframe-confirmation step on top of the Source-side ADR-0023 valve; does not change Source semantics. The Receiver-side `BranchManager` startup-gate logic documented in W2.2 `BranchManager.cs` class XML-doc (buffer-flag-based `!DeltaUnit` check at `parser.src`) is replaced for the mixed-stream DASH path.
- Related: [ADR-0023](0023-producer-audio-gate-by-first-video-buffer.md) (Source-side producer valve), [ADR-0025](0025-cmafmux-with-managed-mpd-writer.md) (`cmafmux` per Representation), [ADR-0004](0004-codecs-av1-opus-primary-h264-aac-fallback.md) (codec policy + AV1 as supported preset).

## Context

W2.3 shipped Receiver-side LL-DASH with one `cmafmux` per Representation and a managed `MpdWriter`. The wave passed acceptance for **H.264 + AAC** end-to-end (operator clap-test 2026-05-18, then visual confirmation 2026-05-20 with glass-to-glass ~3 s). Operator manual test with **AV1 + Opus** in Chrome on 2026-05-21 surfaced a hard A/V sync regression: audio plays the content of a moment ~3 s *later* than what the video shows — i.e. audio drifts ahead of video by approximately the AV1 software encoder's first-frame latency on the test box.

Investigation localised the root cause in `RizoCast.MediaCore.Receiver.Branching.BranchManager.InstallStartupGate`. The W2.2 design installs a one-shot `Buffer` pad probe on each `parser.src` pad that drops upstream buffers until an encoding-specific predicate matches:

| Encoding         | Predicate at `parser.src`                                |
| ---------------- | -------------------------------------------------------- |
| H264             | `!buf.HasFlags(BufferFlags.DeltaUnit)` (first IDR slice) |
| AV1              | `!buf.HasFlags(BufferFlags.DeltaUnit)` (first keyframe TU) |
| OPUS / MPEG4-GENERIC | waits on `_videoGateOpen` TCS set by the video probe |

Once the video probe lets a buffer pass, it captures the buffer's PTS into `_rebaseOffsetNs` (used by `InstallPtsRebaseProbe` to zero-anchor `matroskamux` cluster timecodes) and completes `_videoGateOpen` so audio probes release.

For H.264 this works: `h264parse` reliably marks IDR slices with `!DeltaUnit`. For AV1 with `av1parse alignment=tu`, the first emitted buffer is typically a TU containing the AV1 **sequence header OBU** ahead of the first true keyframe TU. `av1parse` does not mark that bootstrap TU as a delta unit (it is, semantically, an independent unit — random access can start from a sequence header), so the gate opens prematurely:

1. Audio gate releases; `cmafmux_audio` receives buffers, writes `a0/init.mp4`, and at the first fragment boundary writes `a0/1.m4s` with `tfdt ≈ 0`.
2. `cmafmux_video` (which has its own internal keyframe gate) drops the sequence-header TU plus any subsequent non-key TUs until the encoder actually emits the first keyframe — on the operator's test box with `rav1enc` software AV1, that is ~3–7 s after the sequence header arrives.
3. `cmafmux_video` then writes `v0/init.mp4` + `v0/1.m4s` with `tfdt = (keyframe.pts − sequence_header.pts) ≈ 3–7 s` after PTS rebase.
4. dash.js sees `audio.tfdt=0` and `video.tfdt=3000–7000ms`. At presentation_time=0 only audio is renderable; video starts later. To the user, audio plays content from an earlier wall-time than the video that is on screen at the same presentation_time → audio appears 3–7 s ahead of video.

Buffer-flag-based keyframe detection is fundamentally encoding-specific (and parser-implementation-specific). It works for the encodings we tested in Phase 1b (H.264 only) but does not generalise: any future encoding whose parser emits an independent-unit-flagged bootstrap buffer ahead of the actual keyframe will reopen this class of bug. The class of bug is "audio Representation's CMAF timeline starts before the video Representation's CMAF timeline" and the symptom is permanent A/V drift in playback.

## Decision

For DASH-enabled sessions, **block audio buffers at `parser.src` until `cmafmux_video` confirms its first non-init output (= a `styp` segment, which it only emits after seeing a true keyframe)**. The same signal captures the session-wide `_rebaseOffsetNs` and releases the audio gate. The audio Representation's `cmafmux` is built up-front (no change to the W2.3 build order) but receives no input until the gate opens — its `init.mp4` and first `1.m4s` are therefore both anchored to the same media time as the video Representation's.

Concretely:

- **Video path** has no probe-based startup gate at `parser.src`. Buffers flow into `cmafmux_video` from the moment `AttachStream` links them. `cmafmux_video` itself performs keyframe detection (it does the right thing internally — confirmed by W2.3 acceptance).
- **Audio path** retains a `Buffer` pad probe at `parser.src` whose predicate is now "drop until `Interlocked.Read(ref _rebaseOffsetNs) >= 0`" (a single shared latch). The probe stays one-shot — once it lets the first buffer through it removes itself.
- **PTS sidecar tracker** on the video stream's `identity.src` records each buffer's PTS into a per-stream `_lastVideoPts` field on `BranchManager`.
- **Confirmation signal**: `DashBranch.OnNewSample` calls `IBranchManager.NotifyVideoKeyframeConfirmed()` the first time it routes a `styp`-prefixed sample for the video Representation. `BranchManager.NotifyVideoKeyframeConfirmed` `Interlocked.CompareExchange`-writes `_lastVideoPts` into `_rebaseOffsetNs` (sentinel `-1L` → captured value), which both opens the audio gate and anchors `InstallPtsRebaseProbe`'s subtraction for subsequent buffers on both streams.
- **Audio-only fallback**: when `NotifyAllPadsAttachedAsync` reports no video pad attached, the audio probe's predicate widens to also accept "no video coming"; the first audio buffer captures its own PTS as the rebase offset and passes (same logic as W2.2 audio-only path).
- **DASH-disabled mode** (recording-only): no `DashBranch` exists to emit the confirmation signal. `BranchManager` falls back to the legacy parser.src buffer-flag gate (W2.2 behaviour) so recording-only H.264 sessions remain unchanged. AV1+recording-only carries forward the same class of bug as before; deferred until an operator request, because the symptom is only visible in DASH playback today.

## Why cmafmux's first sample is the correct trigger

`cmafmux` is the highest-confidence keyframe detector available to us without writing an OBU parser: it must internally decide when to emit a `styp+moof+mdat` fragment header, and the spec (DASH CMAF + ISO/IEC 23000-19) requires every CMAF segment to start with a sync sample. By the time `cmafmux` emits a `styp`-prefixed sample, a true keyframe has reached and been accepted by the muxer. Using its output as the gate moves the keyframe-detection responsibility out of our code entirely and lets us rely on a Rust-side implementation that already has to be correct for the CMAF output to be valid.

The alternative — adding an AV1 OBU parser to `BranchManager` to detect `obu_type=OBU_FRAME` with `frame_type=KEY_FRAME` — was considered (option 2 in the implementation discussion). It is more targeted (touches one method) but does not address the underlying fragility: every future codec whose parser handles bootstrap data differently will need its own predicate. The architectural fix has a one-time integration cost (a new `IBranchManager` method + a callback into `BranchManager` from `DashBranch`) but is codec-agnostic forever.

## Consequences

### Positive

- AV1 + Opus DASH end-to-end becomes audio/video-synchronous to within one CMAF chunk (~200 ms), regardless of encoder startup latency.
- Closes the Phase 2 gate criterion 6 hazard (AV1+Opus end-to-end in Chrome) that emerged on 2026-05-21.
- Removes a class of bug that would reopen for any future codec with non-trivial parser bootstrap.
- `_rebaseOffsetNs` is now anchored to a meaningful event ("first complete fragment leaving the video muxer") instead of "first buffer the upstream parser was willing to flag as independent" — easier to reason about for future maintainers.

### Negative / costs

- End-to-end latency for AV1 inherits the encoder's first-keyframe latency as a lower bound. On the operator's test machine with `rav1enc` software AV1 this is ~3–7 s; once the first keyframe lands, subsequent ones come at the configured GOP cadence so steady-state latency converges back to the Phase 2 2–4 s target. This is a property of the encoder, not the architecture — the same delay was always present, just hidden by the audio-leads-video drift. With hardware AV1 (`nvav1enc` / `qsvav1enc`) the latency is well under 1 s and indistinguishable from the H.264 path.
- One additional cross-component callback (`DashBranch` → `BranchManager.NotifyVideoKeyframeConfirmed`) at session start. Cost: one `Interlocked.CompareExchange`. Steady-state cost zero — the callback fires exactly once per session.
- Recording-only mode (DASH disabled with video) costs one extra `cmafmux` muxer + `appsink` in the pipeline, purely for the keyframe-confirmation signal. Per-buffer overhead: cmafmux CMAF wrap work for video stream (~1% CPU per Rep on typical hardware per DashBranch's own comment). Negligible.
- Recording branch (matroska/mp4) anchors its file's `start_time=0` via the muxer's own offset mechanism (matroskamux `offset-to-zero=true`, mp4mux `edts`). The PTS rebase probe is retired entirely — combined with the asynchronous cmafmux-confirmation latch it created a race-window discontinuity that would break cmafmux's `start-time-selection=first` anchor.

### Neutral / unchanged

- `MpdWriter` keeps its existing "wait for all reps to have `init.mp4` before publishing the MPD" rule. The video init lands when `cmafmux_video` emits its first sample (ftyp); the audio init lands when `cmafmux_audio` receives its first buffer after the gate opens. The MPD publishes once both have landed — strictly after the gate has opened, so the MPD never advertises a Representation whose first segment will lie about its content time.
- `start-time-selection=first` on each `cmafmux` instance (W2.3 C4) is unchanged. With the gate enforcing that both Representations' first buffers correspond to the same wall-time moment, `start-time-selection=first` anchors both tfdt to 0 with content alignment preserved.
- Source-side ADR-0023 producer audio valve is unchanged. ADR-0023 ensures audio packets *exist* in the RTSP stream only after video has started encoding; ADR-0033 ensures that on the Receiver, audio is not *published to DASH or recording* until video has produced a true keyframe. The two operate at different layers.

## Implementation notes

**Status — partial rollback (2026-05-21 second iteration → third iteration Plan H).** The original W2.2-based design with parser.src buffer-flag gate failed for AV1 (sequence-header-TU detection problem); the first-iteration cmafmux-trigger replacement (Plan G, 2026-05-21 morning) introduced a reproducible regression where cmafmux internally accumulated 25+ seconds of buffers without pushing to appsink (operator session 2026-05-21 12:51, see master-tracker blocker log). Root cause of the regression: removing the parser.src gate meant cmafmux received pre-keyframe data with raw PTS before the keyframe arrived; cmafmux's start-time-selection=first anchored on that pre-keyframe PTS, and "something" in the cmafmux→appsink push pipeline broke under this condition (specific mechanism not isolated; likely interaction between segment events and aggregator output thread).

**Plan H (rollback architecture, 2026-05-21 third iteration):**

- Restore the W2.3 parser.src buffer-flag gate for video. Drops pre-keyframe video, atomically captures `_rebaseOffsetNs`, removes itself. cmafmux's first input is always the (rebased) keyframe.
- For H.264 the gate uses `!HasFlags(BufferFlags.DeltaUnit)` — h264parse reliably marks IDR slices. Works.
- For AV1 the same buffer-flag check is used as a placeholder. av1parse with default alignment may flag a sequence-header-only TU as non-delta-unit, opening the gate before the actual encoder keyframe — the original ADR-0033 bug remains uncovered. TODO: replace with content-based OBU parsing (`obu_type=OBU_FRAME` with `frame_type=KEY_FRAME`).
- Restore the identity.src PTS rebase probe — atomic with parser.src gate (no race), so cmafmux sees zero-anchored input from its very first buffer.
- Retire the cmafmux-trigger callback. `IBranchManager.NotifyVideoKeyframeConfirmed` stays on the interface but is a no-op now; `DashBranch` still wires the callback delegate but its invocation lands on the no-op.
- Retire the sidecar keyframe detector chain (was only built in DASH-disabled mode). parser.src gate covers DASH + recording paths uniformly.
- Surviving Plan G features: keyframe-confirmation timeout (`KeyframeConfirmationTimeout=30s`, fires `IBranchManager.Faulted` with `BranchStartupTimeout` if parser.src gate doesn't open within budget), auto-disconnect on any media-plane fault (`MediaPlaneBridgeHostedService.TriggerAutoDisconnect` fires `_ingest.StopAsync` after publishing fault), matroskamux `offset-to-zero=true` (defensive — redundant with rebase probe but harmless).

**Original-vision residual: the AV1+Opus drift symptom (the bug this ADR was originally written for) is NOT fixed by Plan H.** Plan H accepts the symptom as a known limitation pending the AV1 OBU content-based keyframe detector. The previous-iteration Plan G that *would* have fixed AV1 broke H.264, which is worse. The TODO for AV1 OBU parsing remains.

The retired alternatives that were considered and discarded during this ADR's iteration history (sections below describe Plan G which was rolled back; preserved for archaeology):

- `cmafmux start-time-selection=first` — first accepted input buffer's PTS is the fragment timeline anchor (W2.3 C4, already in place).
- `matroskamux offset-to-zero=true` — matroska subtracts the first accepted buffer's PTS from every cluster timecode (added in matroskamux 1.18; set in `RecordingBranch.BuildMatroskaMux` per ADR-0033 second iteration).
- `mp4mux` — writes `edts`/`elst` internally; `start_time` is always 0 (W2.3 verified).

Concretely:

- New `IBranchManager.NotifyVideoKeyframeConfirmed()` method — **no arguments**. Pure boolean signal. Sets `BranchManager._keyframeConfirmed` from 0 to 1 via CAS.
- `BranchManager._keyframeConfirmed` (int boolean latch) replaces both the W2.2 `_videoGateOpen` TCS and the first-iteration `_rebaseOffsetNs` (long PTS value).
- `BranchManager.InstallStartupGate` — video stream gets **no probe** at parser.src in any configuration. Audio stream gets a one-shot drop probe that passes when `_keyframeConfirmed >= 1` OR `(_allPadsKnown && !_videoStreamAttached)` (audio-only fallback).
- Identity.src PTS rebase probe **retired**. `InstallPtsRebaseProbe` method deleted. Buffers traverse identity → tee → branches with raw PTS; each muxer self-anchors.
- DashBranch.OnNewSample fires `_onVideoKeyframeConfirmed()` (no-arg `Action`) on the first `styp`-prefixed sample for the video Representation. `DashBranch.Build` accepts an `Action onVideoKeyframeConfirmed` constructor parameter.
- **Recording-only mode (DASH disabled, video stream attached).** A sidecar detector chain (`queue leaky=2 → capsfilter → cmafmux → appsink`) is built off the tee in `BranchManager.BuildKeyframeDetectorBranch`. Its sole purpose is firing `NotifyVideoKeyframeConfirmed()` on first styp emission — the appsink discards bytes. cmafmux's internal pre-keyframe drop guarantees the styp boundary corresponds to a confirmed keyframe regardless of how `av1parse`/`h264parse` flagged buffer flags. Matroska recording's audio gate operates on the same `_keyframeConfirmed` latch, so AV1+recording-only inherits the codec-agnostic fix.
- **Audio-only sessions.** `NotifyAllPadsAttachedAsync` detects "no video pad attached" via `_videoStreamAttached==false` and force-sets `_keyframeConfirmed=1` (plus the broader `_allPadsKnown && !_videoStreamAttached` predicate widens the audio probe as a fast-path). Also cancels the keyframe-confirmation timeout (no video to wait for).
- **Keyframe-confirmation timeout (added 2026-05-21).** `BranchManager.KeyframeConfirmationTimeout` = 30 s — fires `IBranchManager.Faulted` with `ErrorCodes.BranchStartupTimeout` if the video pad attached but `NotifyVideoKeyframeConfirmed` never landed within budget. Armed in `AttachStreamAsync` for every video pad attach (DASH-enabled and recording-only with sidecar detector both arm), cancelled by `NotifyVideoKeyframeConfirmed` on success and by `StopBranchesAsync` on graceful stop and by `NotifyAllPadsAttachedAsync` on audio-only fallback. Closes the encoder-hang / only-non-key-frame / sub-realtime-cold-start-exceeds-budget edge cases that the existing `IRtspIngestPipeline.Faulted` path doesn't catch.
- **Auto-disconnect on fault (added 2026-05-21).** `MediaPlaneBridgeHostedService.TriggerAutoDisconnect` calls `_ingest.StopAsync` fire-and-forget after publishing any fault (both `OnIngestFaulted` and `OnBranchFaulted` paths). This tears down the RTSP connection and drains downstream branches without waiting for the operator. Runtime state stays `Failed` (LastError populated, breadcrumb intact); only the GStreamer pipeline closes. Idempotent — if the operator concurrently calls `/api/runtime/stop`, the orchestrator's Stop path also invokes `_ingest.StopAsync` and the second call is a no-op per the `IRtspIngestPipeline.StopAsync` idempotency contract. This differs from the W2.3-era pattern ("operator-triggered restart required") — explicit operator choice 2026-05-21 to reduce manual-recovery latency.
- Budget rationale (timeout): 30 s = ~7 s typical software AV1 first-keyframe (rav1enc on consumer CPU per `tcp-timeout` comment in `RtspIngestPipeline`) + ~5 s rtspsrc handshake margin + 2× safety. Operators with slower CPUs experiencing false positives can override; making it `DashConfig`-tunable is a Phase 3 hardening candidate.

CLAUDE.md §Architectural invariants updated in the same PR: the "Startup gates in the managed consumer pipeline" bullet gains an explicit reference to ADR-0033 for the cmafmux-confirmation handoff. Master tracker logs the AV1 sync fix as a W2.5 defect-fix entry.
