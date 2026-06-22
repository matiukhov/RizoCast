# 0068. Per-device audio output sample rate (Opus pinned 48 kHz)

- Date: 2026-06-22
- Status: Accepted (operator request 2026-06-22) (Amends [0051](0051-opus-encoder-output-pinned-48khz.md), [0053](0053-source-native-audio-capture-working-rate.md), [0057](0057-split-source-pools-per-device-processing.md) (f))

## Context

The Phase 10 rework ([ADR-0057](0057-split-source-pools-per-device-processing.md) (f)) collapsed the
audio sample rate to a single constant 48 kHz: it is both the pipeline's **working rate** (the rate the
producer resamples capture to, and at which fan-out / voice-anon (ADR-0036) / burst (ADR-0056) /
interleave operate) AND the encoder's **output rate** — `AudioPathRates.WorkingRate = 48000`,
unconditionally, with no per-device knob.

The operator surfaced this through the SourceAdminClient (a "audio encodes at the fixed 48 kHz working
rate" hint): the audio output sample rate should be a **per-virtual-device** setting, chosen in the
device's audio-output modal, not a node-global constant. A device feeding a downstream consumer that
expects e.g. 44.1 kHz or a narrow-band 16 kHz AAC stream must be able to encode at that rate.

The one hard constraint is **Opus**: [ADR-0051](0051-opus-encoder-output-pinned-48khz.md) established
that Opus's RTP clock (RFC 7587 §4.1) and CMAF/ISOBMFF timescale (RFC 7845) are fixed at 48000; encoding
Opus at any other rate makes the Receiver's MPD audio timescale (always 48000 for Opus) disagree with the
CMAF track timescale → near-silent / artifact-ridden DASH audio. So Opus's output rate must stay 48000
regardless of operator input.

## Decision

**Split the working rate from the encoder output rate. The output rate is per-device; the working rate
stays a constant 48 kHz.**

- New field `DeviceAudioSettings.SampleRate` (Hz). The SourceAdminClient device audio-output modal
  surfaces it as a preset dropdown (8000 / 16000 / 22050 / 32000 / 44100 / 48000), default 48000.
- The working rate is **unchanged** (`AudioPathRates.WorkingRate = 48000`). The producer resample,
  RawFanout, voice-anonymizer, burst-mix and interleave all keep operating at 48 kHz — none of them
  depend on the device's chosen output rate. The single working rate remains structurally required
  because (a) one producer is shared byte-identically across many devices via zero-copy fan-out
  (ADR-0042/0043) and must emit one rate that suits every consumer (Opus mandates ≥48 kHz), and
  (b) `interleave` channel concatenation (ADR-0043) requires a uniform rate across a device's sources.
- The per-device output rate is realised at the **encoder feed only**: `DeviceLaunchBuilder.AppendEncoderFeed`
  appends a caps filter `audio/x-raw,rate=<rate>` after the already-present `audioresample`, turning that
  resampler into a real 48 kHz → output-rate stage. The cap is **omitted when the rate equals 48000**, so
  the common case incurs no extra resample and the launch string is byte-identical to the pre-feature one.
- **Opus is forced to 48000 in the launch builder** (`EffectiveAudioOutputRate`), ignoring the stored
  `SampleRate`. This is the authoritative enforcement — the UI also locks the control (disabled dropdown +
  info icon explaining the RTP/CMAF clock constraint), but trust-operator config edits / legacy files
  (ADR-0010) can carry any value, so the builder, not validation, guarantees the invariant. For AAC the
  RTP clock and MPD timescale follow the actual encode rate, so they always agree.

No save-time validation (ADR-0010): an unsupported rate faults the encoder at `runtime/start`, never
silently.

## Consequences

### What it gives
- **Per-device AAC output rate** chosen in the UI — operators can match downstream ingest expectations.
- **Opus DASH stays correct** — the 48 kHz invariant of ADR-0051 is now explicitly enforced in code
  (previously implicit in the global constant) and can never be broken by a per-device edit.
- **Zero overhead in the common case** — at 48000 no caps filter is emitted and the launch string is
  unchanged, so RTSP recycle-diffing and existing wire tests are unaffected.

### What it costs
- A device that picks a sub-48 kHz AAC rate pays one extra `audioresample` (48 kHz → output) on ≤4
  channels — negligible CPU (ADR-0051 already characterised the inverse upsample as negligible), and only
  for operators who deliberately ask for it.
- `DeviceAudioSettings.SampleRate` for Opus is a silent no-op (forced to 48000), documented in
  `contracts.md` — not rejected (ADR-0010 trust-operator), mirroring ADR-0051's `encoder.audio.sampleRate`
  treatment.

### Invariants
- **New/clarified invariant:** *The audio working rate is a constant 48 kHz (producer/fan-out/processing
  /interleave). The encoder output rate is per-device (`DeviceAudioSettings.SampleRate`); Opus is always
  forced to 48000 (ADR-0051).* Changing a device's `SampleRate` recycles only that device's mount
  (structural record equality, `RtspServerHost.DevicesEqual`).
- Sanctioned change to the fixed Source RTSP launch string (operator approval 2026-06-22 + this ADR),
  consistent with ADR-0051/0057.

## References
- `src/RizoCast.Contracts/Source/VirtualDevice.cs` — `DeviceAudioSettings.SampleRate`.
- `src/RizoCast.MediaCore.Source/Pipeline/DeviceLaunchBuilder.cs` — `AppendEncoderFeed` rate cap +
  `EffectiveAudioOutputRate` (Opus → 48000).
- `src/RizoCast.MediaCore.Source/Encoding/AudioPathRates.cs` — `WorkingRate` (unchanged constant 48 kHz).
- `clients/SourceAdminClient/src/pages/Devices/DeviceEditor.tsx` — device audio-output modal sample-rate
  dropdown (locked + info icon for Opus).
- [ADR-0051](0051-opus-encoder-output-pinned-48khz.md) — Opus RTP/CMAF clock fixed at 48 kHz.
- [ADR-0057](0057-split-source-pools-per-device-processing.md) (f) — the prior single-constant rate this amends.
- [ADR-0042](0042-multi-source-capture-pool.md)/[ADR-0043](0043-inprocess-raw-fanout-composition.md) — why a single shared working rate.
- [ADR-0010](0010-no-config-validation-trust-operator.md) — why force, not validate.
