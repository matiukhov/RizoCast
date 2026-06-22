# 0053. Source audio capture — native capture + working-rate normalization

- Date: 2026-06-02
- Status: Accepted. Amended by 0057 (working rate narrowed to constant 48 kHz): with `EncoderPreset` and global `encoder.audio.sampleRate` deleted, the working-rate formula collapses to `workingRate = 48000` unconditionally; capture/normalization mechanics unchanged.
- Related: [ADR-0051](0051-opus-encoder-output-pinned-48khz.md) (Opus pinned 48 kHz — **extended**: the same working-rate formula is now applied in the producer too); [ADR-0010](0010-no-config-validation-trust-operator.md) (trust-operator — why UI-lock rather than reject); [ADR-0023](0023-producer-audio-gate-by-first-video-buffer.md) + [ADR-0036](0036-source-audio-privacy-voice-anonymization.md) (the "no `audioresample` in producer" assumption is removed; valve / voice-anon semantics unchanged); [ADR-0009](0009-audio-layout-enum-with-cyclic-fill.md) (`channelCount` remains load-bearing for the layout matrix); sanctioned change to the frozen Source RTSP/capture flow (CLAUDE.md §Architectural invariants, explicit operator approval 2026-06-02).

## Context

After the changes of 2026-06-01 the microphone sounded "metallic" at 16 kHz. The operator proved that the **same device** is captured **cleanly** by a manual pipeline without caps:

```
gst-launch-1.0 wasapi2src device="{2EEF81BE-33FA-4800-9670-1CD474972C3F}" ! wavenc ! filesink ...
```

**Root cause.** The producer chain forced the device into the config-derived frequency via `capsfilter("audio_caps", rate={capture.audio.format.sampleRate})` — but **without `audioresample`** (the chain had only `audioconvert`, which changes format/channels but NOT rate). The config was required to perfectly predict the device's actual runtime format; any discrepancy → artifacts or digital silence. Two "band-aids" from 2026-06-01 tried to keep that prediction accurate:

- `ResolveWasapi2Device` → targets `device.actual-id` (fix for a separate reopen-stall bug, 2026-05-30);
- `ReconcileDefaultDeviceFormat` → rewrote the stored `AudioFormat` to match the formats of the current default device at startup; its own XML-doc literally named the absence of `audioresample` as the cause of "fills the stream with digital silence".

These band-aids are what triggered the regression.

**Verified encoder requirements** (sink caps, official GStreamer documentation, 2026-06-02):

| Encoder | Formats (sink) | Frequencies (sink) |
| --- | --- | --- |
| `opusenc` | F32LE, S16LE | 8000 / 12000 / 16000 / 24000 / **48000** — no 44100, no 32000 |
| `avenc_aac` | F32LE | 7350…96000 (incl. 44100, 32000) |
| `fdkaacenc` | S16LE | 8000…96000 (incl. 44100, 32000) |

There is no single universal format → a per-encoder `audioconvert` before the encoder is **mandatory**. Opus does not accept 44100/32000 → its frequency must be 48000.

Alternatives considered:

1. **Just add `audioresample`, keeping the config-format forcing.** Fixes the artifact but keeps the "config = device reality" fragility + the `ReconcileDefaultDeviceFormat` band-aid. Rejected.
2. **Native capture + real `audioresample` + informative profile + working-rate as a single knob.** Removes the bug class at the root. **Chosen.**

## Decision

1. **Native capture + real `audioresample`.** The producer captures the device natively (no forced caps on the source) and normalizes via `audioconvert → audioresample(quality=10) → capsfilter(canonical)`. The device is no longer forced into the config frequency; the native format is absorbed by the resampler.

2. **Canonical / working format.** The producer publishes to the inter-channel `audio/x-raw,format=F32LE,rate={workingRate},channels={C},layout=interleaved`, where `workingRate = preset==Av1Opus ? 48000 : encoder.audio.sampleRate`. The formula is extracted into the helper `AudioPathRates.WorkingRate(EncoderConfig)` — the single source of truth, read by both the producer and `RtspLaunchBuilder` (the consumer's `interaudiosrc` ingress caps), so both halves of the inter-element contract match. This is the same formula as ADR-0051 `encoderOutputRate`. **F32LE**: lossless from any integer capture, accepted by `opusenc` and `avenc_aac` directly (0 conversions), matches the float-DSP voice-anon (ADR-0036) and the resampler's internal float.

3. **`capture.audio.format` → informative.** `sampleRate` and `sampleFormat` no longer drive capture (the producer resamples to `workingRate`/F32LE); the only load-bearing field is `channelCount` (drives the layout matrix, ADR-0009; `audioconvert` remaps native→C). The "Audio profile" UI becomes **read-only** (auto-detected with the `formats[0]` device auto-anchor effect).

4. **Opus rate locked in the UI.** For the AV1+Opus preset the "Audio sample rate" is forced to 48000 and `disabled` (opusenc does not accept 44100/32000; ADR-0051). For AAC — no restriction (both AAC encoders accept the full set). The ADR-0051 pipeline override (`RtspLaunchBuilder`) remains as defense-in-depth for hand-edited configs.

5. **Encoder input format — per-element.** In `RtspLaunchBuilder` `encoderSampleFormat = element == "fdkaacenc" ? "S16LE" : "F32LE"` (was `preset == Av1Opus ? "S16LE" : "F32LE"`). Opus now gets F32LE directly (removing an extra F32→S16 quantization; opusenc works internally in float); avenc_aac→F32LE; only fdkaacenc→S16LE.

6. **The `ReconcileDefaultDeviceFormat` band-aid is removed.** With a real resampler there is no frequency forcing; the only relevant field is `channelCount`, which `audioconvert` always satisfies, so changing the default device can no longer produce "digital silence".

7. **§device-open parity (follow-up 2026-06-02).** After testing the refactor on MCHOSE HFP the metallic sound persisted — the producer opened the hardware **differently** from the operator's proven-clean manual baseline. The root cause turned out to be a single thing: **`low-latency=true`** on a high-latency BT device shrinks the WASAPI buffer to the minimum → capture underruns → exactly the metallic/robotic artifact. **Removed — that is the fix** (the sub-ms latency win is negligible against LL-DASH 2–4 s). The endpoint (`device.id` sentinel `{2EEF81BE…}` vs concrete `device.actual-id` `{0.0.1.00000000}.{49d0581c…}`) was a **red herring**: the operator confirmed that **both** GUIDs are captured cleanly manually without low-latency. A brief revert of the resolution to the sentinel (during diagnosis) was unnecessary and was **rolled back** — `ResolveWasapi2Device` keeps the concrete `device.actual-id` for reopen-stall safety (zero buffers on in-process recycle with the sentinel, root-caused 2026-05-30).

Sanctioned change to the frozen Source RTSP/capture flow (operator approval 2026-06-02 + this ADR), like [ADR-0035](0035-source-confidentiality-face-blur.md) / [ADR-0036](0036-source-audio-privacy-voice-anonymization.md) / [ADR-0051](0051-opus-encoder-output-pinned-48khz.md).

## Consequences

### What it gives
- **Metallic artifact eliminated at the root:** the device is captured natively (provably clean), resampling happens once with a correct `audioresample(q10)`.
- **The "config must predict the device" bug class is removed:** changing the OS-default endpoint, mismatching rate/channels between config and reality no longer produce silence/artifacts.
- **Simplification:** `ReconcileDefaultDeviceFormat` removed; "Audio sample rate" is a single knob for the audio path's working frequency; the Opus rate is locked where it is already fixed by the standard.
- **Quality:** an F32LE path up to opusenc/avenc_aac with no conversions; Opus with no extra S16 quantization.

### What it costs
- The producer reads the encoder config (for `workingRate`) — a light coupling of the capture↔encoder stages (justified: the working frequency is a property of the whole audio path, not just the encoder).
- F32LE on the inter-channel — more bytes than S16LE (in-process, negligible).
- `capture.audio.format.sampleRate`/`sampleFormat` are silently informative (not rejected, ADR-0010); a non-top `channelCount` requires editing the config file (the UI does not edit it).

### Invariants
- **New/clarified invariant:** *The producer captures the device natively and normalizes to `F32LE`/`workingRate` with a real `audioresample`. `capture.audio.format` is informative, except `channelCount`. `workingRate = preset==Av1Opus ? 48000 : encoder.audio.sampleRate` (helper `AudioPathRates.WorkingRate`).*
- **Removes the "no `audioresample` in the producer chain" assumption** that ADR-0023 and ADR-0036 referenced (comments/docs updated; valve + voice-anon semantics unchanged — the voice-anon DSP now runs at `workingRate`).
- Source preview/levels — still raw PCM, now after normalization (F32LE/`workingRate`), upstream of the level tap.
- [ADR-0051](0051-opus-encoder-output-pinned-48khz.md) remains in force (encoder-output rate / MPD timescale); ADR-0053 extends the same formula to the producer.

## References
- `src/RizoCast.MediaCore.Source/Encoding/AudioPathRates.cs` — `WorkingRate(EncoderConfig)` (single source of truth).
- `src/RizoCast.MediaCore.Source/Pipeline/CapturePipelineHost.cs` — `audioresample(quality=10)` in the producer audio chain + `canonicalAudioFormat` → voice-anon/burst.
- `src/RizoCast.MediaCore.Source/Pipeline/CaptureSourceFactory.cs` — `BuildCanonicalAudioCaps(channelCount, workingSampleRate)` (F32LE/workingRate/C).
- `src/RizoCast.MediaCore.Source/Rtsp/RtspLaunchBuilder.cs` — `interaudiosrc` F32LE/workingRate; `encoderSampleFormat = element=="fdkaacenc"?S16LE:F32LE`; `encoderOutputRate = AudioPathRates.WorkingRate`.
- `src/RizoCast.Source/Hosting/SourceStartupHostedService.cs` — `ReconcileDefaultDeviceFormat` removed.
- `clients/SourceAdminClient/src/pages/Settings/SettingsForm.tsx` — Audio profile read-only; "Audio sample rate" locked 48000 for `av1-opus`.
- GStreamer sink caps (verified 2026-06-02): `opusenc` {F32LE,S16LE}/{8000,12000,16000,24000,48000}; `avenc_aac` F32LE; `fdkaacenc` S16LE.
- [ADR-0051](0051-opus-encoder-output-pinned-48khz.md), [ADR-0010](0010-no-config-validation-trust-operator.md), [ADR-0023](0023-producer-audio-gate-by-first-video-buffer.md), [ADR-0036](0036-source-audio-privacy-voice-anonymization.md), [ADR-0009](0009-audio-layout-enum-with-cyclic-fill.md).
