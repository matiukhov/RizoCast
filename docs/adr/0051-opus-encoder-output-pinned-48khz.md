# 0051. Opus encoder always encodes at 48 kHz (decoupled from `encoder.audio.sampleRate`)

- Date: 2026-06-01
- Status: Accepted
- Related: [ADR-0025](0025-cmafmux-with-managed-mpd-writer.md) (cmafmux + managed `MpdWriter`); [ADR-0004](0004-codecs-av1-opus-primary-h264-aac-fallback.md) (AV1+Opus primary); [ADR-0010](0010-no-config-validation-trust-operator.md) (no config validation — why we force rather than validate); sanctioned change to the frozen Source RTSP flow (CLAUDE.md §Architectural invariants).

## Context

LL-DASH audio played back with artifacts / "almost no sound" in the browser (dash.js), while local recording (Matroska) sounded clean. Diagnosis (operator testmode → DASH, 2026-06-01; ffprobe):

- **Recording (`.mkv`):** Opus stereo, `sample_rate=48000`, 2466 packets of 20 ms with no gaps — encode is correct.
- **DASH (`a0/init.mp4`):** valid CMAF Opus (`dOps` present, sample entry 48000), but the **track media timescale = `1/16000`** (ffprobe).
- **MPD (`manifest.mpd`):** audio AdaptationSet `timescale="48000"`, `duration="76800"` (1.6 s).

**Root cause:** for Opus the container/RTP clock is **fixed at 48000** (RFC 7587 §4.1 RTP clock; RFC 7845 Opus-in-ISOBMFF). The Receiver `MpdWriter` takes the audio timescale from the channels' RTP clock (`DashBranch.cs` `sampleRate: a.ClockRate` → always 48000 for Opus). But `cmafmux` stamps the CMAF track's media timescale with the **actual encode rate**. When Opus is encoded at something other than 48000 (in the incident — `encoder.audio.sampleRate=16000`, because the operator has a 16 kHz microphone), you get **track-timescale (16000) ≠ MPD-timescale (48000)** → dash.js/MSE lays out and decodes the Opus samples against the wrong clock → near-silent / artifact-ridden audio. Matroska does not have this (no MPD↔track split), so the recording is clean.

`encoder.audio.sampleRate` flows into the Source launch string as the encoder caps rate (`RtspLaunchBuilder.AppendAudioMatrixForTrack`, `audioresample ! audio/x-raw,...,rate={encoderSampleRate} ! opusenc`). The first-run default is 48000 (so there is no problem then), but the value could be changed by the operator/config to match the device frequency. For AAC this is harmless (its MPD-timescale = its actual frequency, they always match). For Opus it breaks DASH, because its clock is fixed.

Alternatives considered:

1. **Validate/reject Opus when `sampleRate≠48000`.** Contradicts [ADR-0010](0010-no-config-validation-trust-operator.md) (config schema is not validated; the operator is responsible for values). Rejected.
2. **Make `MpdWriter` declare the audio timescale = the actual encode rate, not the RTP clock.** Violates the Opus-in-ISOBMFF convention (timescale 48000) and RTP clock semantics; risks compatibility with browser Opus decoders. Rejected.
3. **Pin Opus encode to 48000 in the Source launch string**, ignoring `encoder.audio.sampleRate`. Conforms to the standard (Opus always operates at 48 kHz internally), removes the mismatch at the root, minimal change. **Chosen.**

## Decision

**The Opus encoder always receives 48000 Hz as input, regardless of `encoder.audio.sampleRate`.** In `RtspLaunchBuilder.AppendAudioMatrixForTrack` the encoder output rate is computed as `preset == Av1Opus ? 48000 : encoderSampleRate` — `audioresample` (already in the chain) upsamples the capture frequency to 48 kHz, the device does not need to match. AAC keeps the operator-configured `encoder.audio.sampleRate` (its MPD-timescale = the actual frequency → always matches; no reason to change).

This changes the frozen Source RTSP launch string for the Opus branch (sanctioned change per CLAUDE.md §Architectural invariants — explicit operator approval 2026-06-01 + this ADR). `encoder.audio.sampleRate` for the `av1-opus` preset becomes a **no-op** (not rejected — ADR-0010 — but silently overridden to 48000).

## Consequences

### What it gives
- **DASH Opus audio plays back correctly** in the browser for any `encoder.audio.sampleRate` and any microphone frequency: the CMAF track-timescale (= encode-rate = 48000) always matches the MPD-timescale (48000). Confirmed by the operator (setting 48000 removed the artifacts; the code fix makes this the default behavior).
- **Footgun removed:** non-48k Opus is no longer possible — an operator with a 16/24/32 kHz microphone won't get silently broken DASH audio.
- **Standard conformance:** Opus always operates at 48 kHz (encoding at a lower frequency merely cuts bandwidth with no benefit at 128 kbps).

### What it costs
- `encoder.audio.sampleRate` for Opus is a silent no-op (overridden to 48000). Documented in `contracts.md`; not rejected (ADR-0010 trust-operator).
- An extra 16k→48k upsample in `audioresample` for low-rate microphones — negligible CPU cost.

### Invariants
- **New invariant:** *Opus is always encoded at 48 kHz; `encoder.audio.sampleRate` affects only AAC.* Keeps CMAF track-timescale == DASH MPD audio-timescale == Opus RTP/container clock (48000).
- The Source RTSP/capture flow remains a contract ([ADR-0025](0025-cmafmux-with-managed-mpd-writer.md) onward) — this change is sanctioned (operator + ADR), like [ADR-0035](0035-source-confidentiality-face-blur.md)/[ADR-0036](0036-source-audio-privacy-voice-anonymization.md).
- Not a Phase-6 regression: the bug existed in the AV1+Opus+DASH path; the Phase-6 E1 seeder made `av1-opus` the default on hardware-AV1 machines, which brought it to light.

## References
- `src/RizoCast.MediaCore.Source/Rtsp/RtspLaunchBuilder.cs` — `AppendAudioMatrixForTrack`: `encoderOutputRate = preset == Av1Opus ? 48000 : encoderSampleRate`.
- `src/RizoCast.MediaCore.Receiver/Dash/DashBranch.cs` — audio MPD timescale from RTP clock (`a.ClockRate`, 48000 for Opus).
- [ADR-0025](0025-cmafmux-with-managed-mpd-writer.md) — cmafmux per Representation + managed `MpdWriter` (where the timescale is declared).
- [ADR-0010](0010-no-config-validation-trust-operator.md) — why override rather than reject `encoder.audio.sampleRate`.
- ffprobe evidence 2026-06-01: recording Opus 48000 clean; DASH `a0/init.mp4` track time_base `1/16000` vs MPD `timescale=48000`.
- `docs/contracts.md` — `encoder.audio.sampleRate` semantics (Opus → forced 48000).
