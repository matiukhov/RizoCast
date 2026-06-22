# Phase 5 — Audio Privacy (voice deidentification) — Design

> Brainstorming design artifact. Created 2026-05-28.
> Establishes scope/approach for Phase 5. Will be superseded by the formal phase artifacts:
> ADR-0036 (decision), `docs/phases/phase-5.md` (log: scope/tasks/gate), `docs/phases/phase-5-plan.md` (detailed wave plan).
> Phase 5 is the **audio analog of Phase 4** (Source confidentiality / face blur) — see [ADR-0035](../../adr/0035-source-confidentiality-face-blur.md) and [phase-4.closed.md](../../phases/phase-4.closed.md).

## Sequencing note

Phase 4 (face blur) is in-progress (only W4.1 landed at time of writing). The documented priority (CLAUDE.md §Phasing) is "plan + build Phase 5 after Phase 4 closes." This design + the resulting plan are produced **ahead of time** so they are ready to execute; the Phase 5 build remains queued behind Phase 4 close.

## Goal (resolved in brainstorm 2026-05-28)

An operator-toggled **voice anonymization** mode on Source. When enabled, captured audio is transformed so that:

- **Speech stays fully intelligible** — listeners still understand the words.
- **Speaker identity / voiceprint is removed** — you cannot tell *who* is speaking.
- **No trivial inverse** — there is no fixed parameter or key that reconstructs the original voice. A determined adversary with signal-processing expertise might partially approximate it; that is acceptable. Forensic-grade / speaker-recognition-model-proof anonymization (neural, GPU-leaning) is **out of scope** (clashes with CPU-first).

This is the audio counterpart to Phase 4's faces-only best-effort face blur: a producer-level, per-session, honest-semantics privacy transform applied once and propagated to all consumers.

## Approach (chosen: Approach 1)

Managed `appsink → DSP → appsrc` bridge running a **randomized McAdams-coefficient formant/pitch anonymization**. This is the audio twin of Phase 4's `appsink → OpenCvSharp → appsrc` face-blur bridge.

Rejected alternatives:
- **Native `pitch` element (soundtouch), fixed params** — trivially reversible, cosmetic-disguise only (fails "no trivial inverse"); adds soundtouch + transitive natives to the curated bundle. Kept only as a conceptual fallback.
- **Phase-vocoder (STFT) independent pitch/formant warping** — higher fidelity/intelligibility control, but materially more DSP to verify (overlap-add, phase coherence), higher CPU, added latency. More than the stated goal needs. Reserved as a *future* alternate method behind the `IVoiceAnonymizer` seam.

## Architecture & placement

A new optional managed stage **`VoiceAnonymizerBridge`** splices into the **producer audio chain**, between the capture caps filter and the audio `tee`:

```
audioSrc → audioconvert → audio_caps → [VoiceAnonymizerBridge] → tee → level + [optional valve] → interaudiosink
```

- **Before the tee:** every downstream consumer hears the anonymized voice — Source admin levels/preview, RTSP, and downstream Receiver recording + LL-DASH. The original signal never leaks anywhere, including the Source's own level meters. This is the audio analog of Phase 4's "before `video_tee`" placement, and keeps the pre-matrix raw-PCM invariant (the signal at this point is still raw PCM, just anonymized).
- **Bridge internals:** `appsink` pulls raw PCM (forced to **F32LE** via a convert so the DSP works in float); the C# DSP stage processes it; a **fresh `Gst.Buffer`** is pushed via `appsrc` with **verbatim PTS/DTS/Duration passthrough**. No in-place buffer mutation — the gstreamer-sharp fork rejects it (documented three-time failure in `HardwareBurstInjector.cs:22-38`; same lesson encoded in ADR-0035 §Decision 2).
- **Channels:** channel count and sample rate are unchanged. Each channel is anonymized with the **same per-session coefficients** so stereo imaging stays coherent.

### Timing risk (the main technical risk)

Block-based LPC adds a small **constant audio-only latency** (~16–32 ms for a 32 ms frame at 50 % overlap). Because the video branch is untouched, this is a one-directional A/V offset (audio behind video). ~30 ms of audio-behind-video is below the ITU / perceptibility lip-sync threshold (audio may lag video up to ~125 ms before it's objectionable).

**Mitigation:** keep the DSP hop small; **verify lip-sync at the gate** rather than engineering video pre-roll. PTS passthrough is exact (the buffer carries the PTS of the samples it contains), so there is no *accumulating* drift — only the fixed processing delay. The ADR-0023 audio-publication valve (opens on first video buffer reaching `intervideosink`) remains valid: the anonymized audio simply flows through whenever ready.

## Components

| Component | Role |
| --- | --- |
| `IVoiceAnonymizer` (abstraction) + `VoiceAnonymizationMethod` enum | Strategy seam. One method now (`McAdams`); leaves room for a future phase-vocoder method without committing to build it. Mirrors Phase 4's `IFaceDetector`. |
| `McAdamsVoiceAnonymizer` (default impl) | Per-frame LPC analysis → shift formant pole angles by exponent α → resynthesis. α randomized per session within a configured range + slow jitter. Optional stacked pitch shift. |
| `VoiceAnonymizerBridge` | `appsink`/`appsrc` lifecycle; F32 conversion; PTS passthrough; hooks into `CapturePipelineHost._sourceCleanups` / `_sourceReadyHandlers`. |
| `AudioPrivacyConfig` (Contracts) | Optional field on `SourceConfig`; `enabled`, `method`, tunables (frame size, α range, optional pitch-shift semitones). Disabled in first-run seed. Read **once** at producer open (like `InstrumentationConfig` / `ConfidentialityConfig`); config write recycles producer via ADR-0019; **no new runtime-state gate**. |
| SourceAdminClient "Voice privacy" section | Operator **enable/disable** toggle + tunables. Honest label: "Voice anonymization (best-effort, no trivial inverse)", not "guaranteed privacy". Mirrors Phase 4's face-blur fieldset. |

## DSP method & parameters

**McAdams-coefficient transform** per analysis frame: LPC analysis → for each formant pole, shift its angle by exponent **α** → resynthesize from the modified poles.

- α randomized **per session** within a configured range (e.g. 0.8–1.2, excluding ~1.0) and slowly jittered → no fixed inverse.
- Optional pitch shift stacks on top.
- Words stay intelligible: the method relocates formants, it does not scramble phonetic timing.
- **Applied unconditionally to the whole stream** — no detection step (unlike face blur). So it is a *guarantee that the transform is applied to all audio*; anonymization *strength* is the honest caveat (not forensic-grade), consistent with the "no trivial inverse" bar.
- Exact LPC order, frame/hop size, default α range, optional pitch amount, and the **C# DSP library decision** (hand-rolled LPC vs a vetted pure-C# DSP library; MathNet's FFT is already a repo dependency) are pinned with research in `phase-5-plan.md` and tuned at the gate.

## Lifecycle, fail-fast & bundle

- **Read-once** at `CapturePipelineHost.OpenAsync`; splice + cleanup via the existing handler lists.
- **Fail-fast** (`pipeline_build_failed`) on DSP init failure — no silent bypass (CLAUDE.md §Fail fast).
- **Bundle impact is minimal** — the key contrast with Phase 4. Managed C# DSP means **no model asset** and (if hand-rolled or MathNet-only) **no new native DLLs** to whitelist in `publish-source.ps1`. If a third-party managed DSP NuGet is adopted, add its license to `LICENSES/` and confirm it is managed-only (no native runtime to bundle).

## Testing & gate

**Automated (integration test):** the Source IT harness already has `RtspProbe` + `FftAnalyzer` (MathNet FFT). A test feeds a known synthetic voiced signal (formant-rich tone complex) through `enabled=true` and asserts the **output spectral envelope / formant peaks shifted** versus a reference `enabled=false` run — proving the transform is applied end-to-end over the RTSP wire.

**Gate (operator-ratified, Phase 4 style):**
1. **Smoke:** `audioPrivacy.enabled=true` → `runtime/start` → on a real mic, words remain intelligible and the speaker is not recognizable; `enabled=false` → original voice. Confirmed in RTSP output (VLC) **and** downstream DASH on Receiver.
2. **Irreversibility (qualitative):** the transform has no exposed inverse parameter; per-session α randomization documented.
3. **Lip-sync:** A/V offset acceptable on a representative run (the timing risk above).
4. **Perf:** producer CPU within bounds; no frame drops / `BranchStartupTimeout` in `logs/rtsp/runtime-*.log`; LL-DASH steady-state still within the 2–4 s gate.
5. **Bundle:** portable `publish/source` runs with the mode enabled; LICENSES updated if a NuGet is added.
6. **Docs synced:** ADR-0036 Accepted; `contracts.md` ↔ `contracts.ts` ↔ C# DTO aligned; CLAUDE.md invariant updated; `dotnet build RizoCast.slnx` 0/0 + `npm run build` green.

## Docs / ADR / invariant

- New **ADR-0036** (producer-level voice anonymization bridge) — explicitly approves the change to the frozen Source capture/RTSP flow, the same way ADR-0035 did for face blur.
- **CLAUDE.md §Архитектурные инварианты:** add an "optional managed pre-tee voice-anonymizer stage on the audio chain; PTS passthrough mandatory" line; update the frozen-capture-flow note.
- Sync `contracts.md` / `contracts.ts` / `api.md` (`PUT /api/config` + `GET /api/capture/levels` notes).

## Out of scope

- Forensic-grade / neural / speaker-recognition-model-proof anonymization (GPU-leaning; clashes with CPU-first).
- Reversible-with-key designs (fails the "no trivial inverse" goal).
- Receiver-side audio processing — Receiver is remux-only (CLAUDE.md §No transcoding на Receiver); all processing is on Source.
- Building a second anonymization method (phase vocoder) now — only the `IVoiceAnonymizer` seam is created for it.
- Hot (live) toggling — per-session, like Phase 4.

## Resolved open questions

| Question | Resolution |
| --- | --- |
| Privacy goal | Voice **anonymization** — intelligible words, identity removed. |
| Irreversibility strictness | **No trivial inverse** (randomized lossy CPU transform); not forensic-grade. |
| Method / architecture | Managed `appsink→DSP→appsrc` bridge + randomized McAdams formant/pitch (Approach 1). |
| Placement | **Before the tee** — anonymized everywhere, original never monitored. |
| A/V latency | Accept small bounded audio-only delay; verify lip-sync at gate; no video pre-roll. |
| Method extensibility | Single method (McAdams) now; `IVoiceAnonymizer` seam for future phase-vocoder. |
| Apply timing | Per-session read-once at producer open (ADR-0019 recycle); no new runtime-state gate. |
| UI | SourceAdminClient enable/disable toggle + tunables, honest "best-effort" label. |

## Open items deferred to the detailed plan (`phase-5-plan.md`)

- C# DSP library selection (hand-rolled LPC vs NWaves vs MathNet-only) + inline code references.
- Concrete default parameters (LPC order, frame/hop, α range, pitch amount).
- Wave decomposition (Contracts → MediaCore DSP/bridge → producer wiring → bundle → UI → docs), each with research references and acceptance.
