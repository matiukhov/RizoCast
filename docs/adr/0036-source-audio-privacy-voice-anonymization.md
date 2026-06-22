# 0036. Source audio privacy — producer-level voice anonymization (appsink → DSP → appsrc)

- Date: 2026-05-28
- Status: Accepted (2026-06-01 — Phase 5 gate ratified by operator). Amended by 0057 (application point): bridge moves from producer pre-tee to the device composition pipeline (per-track); DSP mechanics unchanged.

## Context

The operator requested a toggleable "voice privacy" mode on Source — the audio analogue of the Phase 4 face blur ([ADR-0035](0035-source-confidentiality-face-blur.md)). When enabled, the captured audio is transformed **before encoding**, so the effect reaches all consumers (admin levels/preview, RTSP, downstream Receiver recording + LL-DASH).

Decisions fixed in the 2026-05-28 brainstorm (design doc: [docs/superpowers/specs/2026-05-28-phase-5-audio-privacy-design.md](../superpowers/specs/2026-05-28-phase-5-audio-privacy-design.md)):

- **Goal — voice anonymization:** speech stays intelligible (words understandable), but the speaker's identity/voiceprint is removed (one cannot tell *who* is speaking).
- **Irreversibility — "no trivial inverse":** there is no fixed parameter/key that restores the original voice. A motivated adversary with DSP expertise may partially approximate — that is acceptable. Forensic-grade / robustness against speaker-recognition models (neural anonymization, GPU-leaning) is **out of scope** (contradicts CPU-first).
- **CPU-first**, heterogeneous/unknown hardware. No reliance on GPU/NPU.
- **Applied to the whole stream unconditionally** — there is no detection step (unlike face blur). This is a *guarantee of application* of the transform; the *strength* of the anonymization is an honest caveat (not forensic-grade).
- **Between sessions** (hot-toggle not required).

This changes the **Source capture/RTSP flow that was frozen after VLC validation** (CLAUDE.md §"Source RTSP/capture flow frozen as a contract"). This ADR is the explicit approval of that change, like ADR-0035 for video.

### Alternatives considered

- **Native `pitch` element (gst-plugins-bad soundtouch), fixed parameters.** Trivially reversible (shift back), a cosmetic "chipmunk/deep" disguise, weak anonymization; it pulls `soundtouch` + transitive natives into the curated bundle. Does not meet the "no trivial inverse" goal. Rejected (kept as a conceptual fallback).
- **Phase-vocoder (STFT) with independent pitch/formant warping.** Higher fidelity and intelligibility control, but substantially more DSP to verify (overlap-add, phase coherence), higher CPU, additional latency. More than the goal requires. Reserved as a *future* alternate method behind the `IVoiceAnonymizer` seam.
- **Pad-probe with in-place buffer mutation.** Rejected for the same technical reason as in ADR-0035 §Decision 2 — it failed three times in the gstreamer-sharp fork (`HardwareBurstInjector.cs:22-38`: Map(WRITE) refusal, `REFCOUNT>0` asserts).

## Decision

1. **Implement the anonymization as a managed `appsink → DSP → appsrc` bridge** (`VoiceAnonymizerBridge`), inserted into the producer audio chain between `audio_caps` and `audio_tee` (and, when instrumentation-burst is enabled, between `audio_caps` and `audiomixer`, i.e. the live voice is anonymized *before* the diagnostic burst mix). This is the only point where raw PCM exists once and feeds all consumers. The bridge is placed **before the tee** → the anonymized audio is also visible in the Source level meters (the original is monitored nowhere). The audio analogue of the pre-`video_tee` placement in ADR-0035; it preserves the pre-matrix raw-PCM invariant (the signal here is still raw PCM, just anonymized).

2. **In-place buffer mutation via pad-probe is forbidden** (see §Context). The proven write path is to read via `appsink` (`Map(MapFlags.Read)` + `Marshal.Copy`, as in `PreviewBranchBuilder.cs`), create a **fresh** `new Gst.Buffer(byte[])` and push it via `appsrc` (as `HardwareBurstInjector` does after moving to `audiomixer`+`appsrc`).

3. **Timing preservation is mandatory.** The output timeline is anchored to the first input PTS and advanced by the number of output samples (manual monotonic PTS, as in `HardwareBurstInjector`): the pushed buffer `Pts = firstInputPts + outputSampleIndex × 1e9 / rate`, `Duration` per the number of samples. Block-based LPC adds a **constant audio-only latency** (~16–32 ms at a 20 ms frame / 10 ms OLA hop) — the output naturally lags by the algorithmic delay, but with no accumulating drift. ~30 ms audio-behind-video is below the lip-sync perception threshold (ITU: audio may lag up to ~125 ms). appsrc — `is-live=true, format=time, do-timestamp=false`. The ADR-0023 audio valve (opens on the first video buffer, downstream of the bridge at the producer) remains valid.

4. **Downstream-contract preservation.** The bridge internally works in F32LE (DSP in float), but **returns audio in the configured `AudioFormat`** (`audioconvert` on input configured→F32, on output F32→configured + capsfilter): the published inter-caps are byte-identical to the non-anonymized mode, the RTSP consumer / encoder notice nothing.

5. **DSP behind the `IVoiceAnonymizer` abstraction:** default `McAdamsVoiceAnonymizer` — per-frame LPC analysis → raising the phase of the complex poles to a power α (McAdams coefficient) → resynthesis. α is randomized per session from a range `[αmin, αmax]` (excluding ~1.0) → no trivial inverse. An optional pitch shift on top. The `VoiceAnonymizationMethod` enum (currently the single value `McAdams`) leaves a seam for a future phase-vocoder method (Alternatives). The DSP library is **NWaves** (MIT, pure-managed C#, no native deps; LPC/windowing/filtering/polynomial roots + phase vocoder for the future method).

6. **Config — read once when the producer opens**, like `InstrumentationConfig`/`ConfidentialityConfig`. **No new runtime-state gate is introduced**: config writes already have no write-lock, each save recycles the producer via the ConfigChanged orchestrator ([ADR-0019](0019-config-change-orchestrator-and-tcp-only.md)).

7. **Honest semantics in the UI:** "Voice anonymization (best-effort, no trivial inverse)", not "privacy guarantee".

## Consequences

- **What it gives.** A single DSP pass feeds levels/preview + RTSP + downstream recording/DASH (privacy is uniform everywhere; the original is monitored nowhere). CPU real-time is easily achievable — audio (48 kHz mono/stereo) is orders of magnitude lighter than 1080p30 video, so the managed floor that was the main risk in Phase 4 is not a problem here. It reuses proven patterns: appsink read (`PreviewBranchBuilder`), appsrc push + manual PTS (`HardwareBurstInjector`), pre-tee splice (ADR-0035).
- **What it costs.** A constant audio-only latency (~16–32 ms) → a one-sided A/V offset; it stays below the lip-sync threshold and is verified at the gate. The producer gains a managed stage at capture-rate (per-buffer F32 convert + clone + marshal + DSP) — cheap for audio. A managed dependency on NWaves is added.
- **Bundle.** Minimal impact (in contrast to Phase 4): NWaves is pure-managed, **no model asset and no new native DLL** in the `publish-source.ps1` whitelist. Only NWaves is added to `LICENSES/` (MIT).
- **Invariants.** The Source capture flow gains a second optional managed pre-tee stage (after the face-blur bridge of ADR-0035) — now on the audio chain. The timing invariant (manual monotonic PTS, anchored to the first input PTS) is a mandatory correctness condition; a violation breaks A/V and the ADR-0023 gate.
- **Best-effort strength, guaranteed application.** The transform is applied to the whole stream (no misses, unlike face blur), but the *strength* of the anonymization is not forensic-grade — a contractual property of the mode.
- **Docs sync (same PR at implementation).** `docs/contracts.md` (the `audioPrivacy` field + read-once/ADR-0019 recycle), `docs/api.md` (a note on `PUT /api/config` + `GET /api/capture/levels`), CLAUDE.md §Architectural invariants (the line about the optional pre-tee voice-anonymizer stage + a link here; update to the frozen-capture-flow note).

## References

- `docs/superpowers/specs/2026-05-28-phase-5-audio-privacy-design.md` — brainstorm design.
- `docs/phases/phase-5.md` + `docs/phases/phase-5-plan.md` — phase log + detailed plan.
- `src/RizoCast.MediaCore.Source/Pipeline/VoiceAnonymizerBridge.cs` (new), `CapturePipelineHost.cs` (wiring, splice between `audio_caps` and `audio_tee`/`audiomixer`).
- `src/RizoCast.MediaCore.Source/Pipeline/HardwareBurstInjector.cs:22-38` — documented failures of in-place pad-probe mutation; appsrc push + manual monotonic PTS pattern. `PreviewBranchBuilder.cs:181-244` — appsink read (`Map(Read)` + `Marshal.Copy`) pattern.
- McAdams algorithm: M. Maouche et al., "Speaker anonymisation using the McAdams coefficient", arXiv:2011.01130; VoicePrivacy 2022 baseline (`anonymise_dir_mcadams.py`).
- NWaves — <https://github.com/ar1st0crat/NWaves> (MIT, pure-managed C# DSP: LPC, windowing, filtering, phase vocoder).
- [ADR-0023](0023-producer-audio-gate-by-first-video-buffer.md), [ADR-0026](0026-optional-substream-chains-and-per-substream-runnability.md), [ADR-0031](0031-per-consumer-kind-inter-channels.md) — producer pipeline invariants the bridge must preserve.
- [ADR-0035](0035-source-confidentiality-face-blur.md) — the video analogue (face blur); the same appsink/appsrc pre-tee bridge pattern.
- [ADR-0013](0013-portable-distribution-windows-x64.md), [ADR-0034](0034-remove-post-publish-gst-inspect-self-check.md) — bundle/whitelist mechanics (here — managed NuGet only, no natives).
