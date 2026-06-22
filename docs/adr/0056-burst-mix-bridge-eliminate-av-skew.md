# 0056. Instrumentation burst — managed `appsink → sum → appsrc` bridge (eliminating A/V skew)

- Date: 2026-06-07
- Status: Accepted. Amended by 0057 (application point): bridge moves from producer pre-tee to the device composition pipeline (track 0 only); mix mechanics unchanged.

## Context

The diagnostic burst on the real-hardware path (`instrumentation.burst.enabled=true`, testmode off) was mixed into live audio via `audiomixer` (`audio_burst_mixer`) with `latency=200_000_000` ns. The aggregator added latency to the audio track only (video did not see it), causing the sound to lag the video by **~150 ms** — the bug landed in RTSP, recording, and DASH. Confirmed 2026-06-07 by the operator (A/B + ffprobe/frame): an 8 kHz burst keyed to producer running-time 10.000 s sounded at recording-PTS 9.874 s, while the video frame with `timeoverlay`=10.000 was at 9.72 s. Test-mode (synthetic appsrc, no mixer) is meanwhile synchronous to ~6 ms — so the delta is introduced precisely by the mixer.

200 ms were added because the burst-appsrc was a separate live source driven by a Windows `PeriodicTimer` (~15.6 ms tick jitter); with `latency=0` the mixer dropped late burst buffers. The design was approved by the operator (brainstorm spec [docs/superpowers/specs/2026-06-07-burst-mix-bridge-design.md](../superpowers/specs/2026-06-07-burst-mix-bridge-design.md)).

### Alternatives considered

- **Fix the mixer latency (`latency=0` + non-live/pre-roll burst appsrc).** Leaves the aggregator in the live audio track; the residual jitter/drop is exactly what the 200 ms window was catching. Rejected.
- **Symmetric video delay.** Preserves sync but raises end-to-end latency (bad for LL-DASH) and leaves 200 ms in the audio. A kludge. Rejected.

## Decision

1. **Implement the burst as a managed `appsink → sum → appsrc` bridge** (`BurstMixBridge`), inserted between `audio_caps` (or `voiceAnon.Tail`, if voice privacy is enabled) and `audio_tee`. The bridge reads each live buffer, sums an 8 kHz sine into the samples whose running-time falls within the burst window, and pushes a **fresh** `Gst.Buffer`. Strictly 1-in-1-out → no timeline change, no aggregator, no second live source, no added latency. The audio analog of the pre-tee bridges [ADR-0035](0035-source-confidentiality-face-blur.md) (face blur) / [ADR-0036](0036-source-audio-privacy-voice-anonymization.md) (voice anon).

2. **Timing — verbatim.** Summing does not change the sample count, so `Pts/Dts/Duration` are copied verbatim from the pulled buffer (the face-blur pattern, not the manual-PTS voice-anon pattern). The burst window is computed from the buffer's own PTS (producer running-time) — the same scale `timeoverlay` renders — so the burst auto-aligns with the video (accuracy ~one frame, as in test mode). Per-sample stateless: each window starts at sine index 0 (zero crossing), no phase accumulator needed. The "first-burst skip" rule (k=0) is preserved.

3. **Summing with clamp, per-format.** The old injector *wrote* the burst into silence and let the mixer do the summing. The bridge sums itself: read → add → **clamp to the format range** → write into a fresh buffer. F32LE now **requires** clamping to `[-1, 1]` (mic + 0.7·burst may exceed the range — the old injector skipped the clamp because it wrote into silence). S24LE — packed 24-bit: read 3 bytes, sign-extend, add, clamp ±(2^23−1), write 3 bytes. S16/S32 — read/add/clamp/write. The burst is added to all channels (shared-burst semantics; `BurstDetector` triggers on any probed channel).

4. **No in-place mutation.** A fresh `new Gst.Buffer(byte[])` (transfer-full downstream), like face-blur/voice-anon (ADR-0035/0036, [ADR-0022](0022-gstreamer-sharp-in-repo-fork.md) refleak fix). This sidesteps the wrapper-to-native refcount failures that killed three early pad-probe burst-injection attempts (they mutated the buffer in flight; the bridge does not).

5. **2-element bridge.** The canonical producer audio is already F32LE/working-rate ([ADR-0053](0053-source-native-audio-capture-working-rate.md)), and the bridge emits byte-identical caps, so the `audioconvert`/`capsfilter` wrappers are not needed (contrast with voice-anon, which pins F32LE for the DSP and restores the capture format). `appsink` (`audio_burst_sink`, caps pinned via `Prop("caps", ...)`, `MaxBuffers=4`, no-drop) → managed handler → `appsrc` (`audio_burst_src`, `is-live=true, do-timestamp=false, block=true`).

6. **Gating and config — unchanged.** `!TestMode.Enabled && Instrumentation.Burst.Enabled && IntervalSec > 0`. No new operator-facing config. The test-mode burst is untouched (generated natively inside the test-mode appsrc, no mixer, already synchronous).

## Consequences

- **What it gives.** The burst is mixed in-band without an aggregator → the A/V skew is eliminated (~150 ms → ~one frame), end-to-end audio latency does not grow (important for LL-DASH). Removes a whole class of `PeriodicTimer` jitter bugs (no live pump). Reuses proven patterns: appsink read + appsrc push + fresh-buffer + pre-tee splice.
- **What it costs.** The producer gets a managed stage at capture-rate (per-buffer copy + per-sample sum in burst windows) — cheap for audio. A loud mic + burst clips (clamps) after summing — expected, the same audible semantics as the mixer sum.
- **Invariants.** The Source capture flow gets a third optional managed pre-tee stage (after face-blur ADR-0035 and voice-anon ADR-0036), on the audio chain, **after** voice-anon and **before** the tee. Verbatim-PTS 1-in-1-out is a mandatory correctness condition; violating it breaks A/V and the [ADR-0023](0023-producer-audio-gate-by-first-video-buffer.md) gate.
- **Removed.** `audiomixer` `audio_burst_mixer` (+ `latency=200_000_000`), `queue` `audio_burst_queue`, `HardwareBurstInjector` (the live appsrc pump, `PeriodicTimer`, pump-start gate), and both link arms mixer.sink_0/sink_1 in `CapturePipelineHost`.
- **Note on ADR-0036.** §Decision 1 of ADR-0036 describes the burst placement as "between `audio_caps` and `audiomixer`". ADRs are append-only — the 0036 text is not edited; the current truth is this ADR (bridge instead of mixer; the voiceAnon → burst order is preserved).
- **Tests.** `BurstDetector` (Goertzel @ 8 kHz) and `BurstCapture` (PTS-aligned BMP) trigger on power and do not assert a specific A/V PTS delta → they detect identically. Drift is verified by host-smoke (real hardware); an optional numeric lock — a configurable IT with `RIZOCAST_IT_MAX_DRIFT_MS`. No unit tests (project policy).
- **Docs sync (same PR).** CLAUDE.md §Architectural invariants (the line about the optional pre-tee burst-mix stage + a link here). The config contract does not change → `docs/contracts.md`/`docs/api.md` need no edits.

## Amendment 2026-06-18 — 3 kHz frequency + producer-time keying

Decision 2 (burst window from buffer PTS) and the 8 kHz constant are overridden:

- **Frequency 8 → 3 kHz.** `BurstMixBridge.BurstFrequencyHz = 3000`. 8 kHz sat at the Nyquist of a 16 kHz narrowband path (a BT/HFP headset on monitoring, Nyquist 8 kHz) and was cut almost to zero → "muddy / practically inaudible" (operator report). 3 kHz: above the route tones (≤1.7 kHz, `CaptureSourceFactory`) with >1 kHz margin for Goertzel discrimination, but within the telephone band (<3.4 kHz) → confidently audible everywhere, with a sharper attack. The integration `BurstDetector` target-freq (`RtspProbe`) must match (also 3 kHz).
- **Burst window keyed off SHARED producer-time, not raw buffer PTS.** When the overlay moved to producer-time ([ADR-0061](0061-unified-producer-time-overlay.md)), a burst keyed off the raw device-rebased PTS diverged from the overlay by the per-device offset. Now the bridge takes `DeviceRebaseState` and computes the window from `rebased PTS + OffsetNs` (= producer running-time, the same scale the overlay renders) → the burst again lands on whole `IntervalSec` marks of the overlay clock. Until the offset is latched (a short startup window) — fallback to the raw rebased PTS. The output's verbatim-PTS (1-in-1-out) is unchanged — only WHICH timestamp is used to decide "does the sample fall in the burst window" changes. Details of the offset latch — [ADR-0060 §Amendment 2026-06-18](0060-per-device-timeline-rebase.md).
- **A/V measurement.** Burst-vs-overlay is again on the same scale for the "lands on the grid" check, but remains a poor metric for A/V *skew* (it folds in capture+player latency) — measure real skew with a clap in frame (memory `burst-injector-audiomixer-200ms-av-lag`).

## References

- `docs/superpowers/specs/2026-06-07-burst-mix-bridge-design.md` — brainstorm design (operator-approved).
- `src/RizoCast.MediaCore.Source/Pipeline/BurstMixBridge.cs` (new), `CapturePipelineHost.cs` (wiring, splice between `audio_caps`/`voiceAnon.Tail` and `audio_tee`).
- Removed `src/RizoCast.MediaCore.Source/Pipeline/HardwareBurstInjector.cs` — the documented failures of in-place pad-probe mutation lived in its class-doc (the motivation for fresh-buffer).
- [ADR-0035](0035-source-confidentiality-face-blur.md), [ADR-0036](0036-source-audio-privacy-voice-anonymization.md) — the pre-tee bridge pattern (verbatim-PTS / manual-PTS variants).
- [ADR-0022](0022-gstreamer-sharp-in-repo-fork.md) — `new Gst.Buffer(byte[])` refleak fix. [ADR-0023](0023-producer-audio-gate-by-first-video-buffer.md) — the audio gate that verbatim-PTS preserves. [ADR-0053](0053-source-native-audio-capture-working-rate.md) — the bridge's canonical F32LE/working-rate input.
- `tests/RizoCast.Source.IntegrationTests/BurstDetector.cs`, `BurstCapture.cs`, `SourceRtspTests.cs` — burst test harness (timing-agnostic; optional `RIZOCAST_IT_MAX_DRIFT_MS`).
