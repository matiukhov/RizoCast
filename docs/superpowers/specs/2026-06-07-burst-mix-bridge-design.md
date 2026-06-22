# Burst rework — `BurstMixBridge` (eliminate A/V skew)

**Date:** 2026-06-07
**Status:** Implemented 2026-06-07 (ADR-0056, on `main`) + host-smoke verified — see **Verification outcome** at end
**Supersedes:** the `audiomixer + burst appsrc` instrumentation-burst injection path

## Problem

The real-hardware diagnostic burst (`instrumentation.burst.enabled=true`, test mode off)
is summed into the live audio via an `audiomixer` (`audio_burst_mixer`) with
`latency=200_000_000` ns. That aggregator adds latency to the audio path that the video
path never experiences, so audio ends up **~150 ms behind video**, baked into RTSP,
recording, and DASH.

Confirmed 2026-06-07 by operator A/B + ffprobe/frame measurement: with burst on, the
8 kHz burst (anchored to producer running-time 10.000 s) plays at recording-PTS 9.874 s
while the video frame whose `timeoverlay` reads 10.000 is at recording-PTS 9.72 s →
~150 ms audio lag. Test mode (no mixer, synthetic appsrc burst) is aligned to ~6 ms,
proving the pipeline itself is in sync and the mixer is the delta.

The 200 ms was added because the burst appsrc is a live source pumped by a Windows
`PeriodicTimer` (~15.6 ms tick jitter); with `latency=0` the mixer dropped late burst
buffers. The fix removes the second live source and the aggregator entirely.

## Goal

Keep the diagnostic burst (integration tests depend on it) but emit it **without any
A/V skew and without added pipeline latency**. The burst must remain detectable by
`BurstDetector` (Goertzel @ 8 kHz on RTP audio) and `BurstCapture` (PTS-aligned BMP
dumps).

## Non-goals

- Test-mode burst is unchanged (it is generated natively inside the test-mode appsrc
  pump — no mixer involved, already synced to ~6 ms).
- No change to overlay instrumentation, video path, recording/DASH packaging, or the
  RTSP contract.
- No new operator-facing config; gating stays
  `!TestMode.Enabled && Instrumentation.Burst.Enabled && IntervalSec > 0`.

## Approach (chosen): in-band managed bridge

Replace `audiomixer + burst appsrc + burst queue` with a managed bridge
`appsink → sum → appsrc`, mirroring `VoiceAnonymizerBridge`/`FaceBlurBridge`
(ADR-0035/0036). The bridge reads each live audio buffer, adds the 8 kHz sine to the
samples whose running-time falls inside a burst window, and pushes a **fresh**
`Gst.Buffer` with **verbatim** PTS/DTS/Duration. Strictly 1-in-1-out → no timeline
change, no drift, no aggregator, no second live source, no added latency.

Rejected alternatives:
- **Fix mixer latency (latency=0 + non-live/pre-roll burst appsrc):** keeps the
  aggregator in the live audio path; residual jitter/drop risk is exactly what the
  200 ms window was papering over.
- **Symmetric video delay:** preserves sync but raises end-to-end latency (bad for
  LL-DASH) and leaves 200 ms in audio. A crutch.

## Architecture

Placement — exactly where the mixer was, between the post-caps audio source and the tee:

```
audio_caps → [voiceAnon?] → BurstMixBridge.Head ··· BurstMixBridge.Tail → audio_tee
                                                                              ├─ RTSP
                                                                              ├─ levels
                                                                              └─ recording / DASH
```

Ordering invariant preserved: burst is added **after** voice anonymization (the test
tone is not anonymized) and **before** the tee (so it reaches levels/RTSP/recording/
DASH in one pre-tee pass). When `audioPrivacy` is off, `audio_caps` feeds the bridge
head directly; when on, `voiceAnon.Tail` feeds it.

## Component: `BurstMixBridge`

Replaces `HardwareBurstInjector`; reuses its sine precompute and per-format byte-write
logic.

- **What it does:** sums a precomputed 8 kHz sine envelope onto the live audio for
  samples inside burst windows; passes everything else through verbatim.
- **Interface:**
  - `Head` — sink pad of the internal `appsink` (`audio_burst_sink`), caps pinned to
    the canonical audio format.
  - `Tail` — src pad of the internal `appsrc` (`audio_burst_src`).
  - `AddTo(Pipeline)` — adds both internal elements (mirrors `VoiceAnonymizerBridge`).
  - `OnPipelineClosing` — stop-pushing flag set before the producer transitions to NULL
    (same ordering the face-blur / voice-anon bridges rely on).
- **Depends on:** canonical `AudioFormat`, `intervalSec`, and the shared burst constants
  (`TestModeBurstFrequencyHz`, `TestModeBurstDurationMs`, `TestModeBurstAmplitude`).
- **Driven by upstream buffers** (pull/callback on the appsink), so there is **no pump
  task and no pipeline-ready gate** — both existed only to drive the old standalone live
  appsrc. This removes `PeriodicTimer` jitter as a class.

### appsink / appsrc properties
- `appsink`: `sync=false`, `emit-signals=true` (new-sample callback) or pull; **must not
  drop** (recording cannot tolerate audio loss) — bounded queue, process every buffer.
  Match `VoiceAnonymizerBridge`.
- `appsrc`: `is-live=true`, `format=time`, `do-timestamp=false` (PTS copied verbatim),
  `emit-signals=false` (pushed from the callback).
- No aggregator → reported pipeline latency unchanged.

## Burst-window timing

Derived from the input buffer's own PTS (the producer running-time domain), not a
separately-anchored appsrc:

```
nsPerSample = 1e9 / sampleRate
for sample i in buffer:
    tSec        = (buffer.Pts + i * nsPerSample) / 1e9
    burstActive = tSec >= intervalSec && (tSec % intervalSec) < burstDurationSec   // k >= 1; k=0 skipped
    sineIdx     = (int)((tSec % intervalSec) * sampleRate)   // index into precomputed _burstSine[]
    if sineIdx >= burstSamples: sineIdx = burstSamples - 1
```

Because `timeoverlay` and the audio are now both keyed off the same PTS, the burst
auto-aligns with the overlay (test-mode-equivalent ~one-frame accuracy). Each burst
window starts at sine index 0 (a zero crossing). No cross-buffer phase accumulator
needed — the computation is stateless per sample. The "first-burst skip" (k=0) rule is
preserved.

## Summing and clamping (differs from the old injector)

The old injector **wrote** the burst into a silence buffer and let the mixer sum. The
bridge sums directly: read existing sample → add burst → **clamp to the format range** →
write to the fresh buffer. Per-format dispatch (S16LE / S24LE / S32LE / F32LE):

- **F32LE now requires a clamp** to [-1.0, 1.0] (the old injector skipped it because it
  wrote into silence; summing mic + 0.7·burst can exceed range).
- **S24LE** is packed 24-bit: read 3 bytes, sign-extend, add, clamp to ±(2^23−1), write
  3 bytes.
- S16LE / S32LE: read, add, clamp to type range, write.
- Burst added to every channel (matches current shared-burst-across-channels semantics;
  `BurstDetector` triggers on any probed channel).

## Buffer ownership

Pull `Gst.Sample` from the appsink, Map(READ) the buffer, copy bytes into a fresh
`byte[]`, unmap, push `new Gst.Buffer(bytes)` (transfer-full to downstream). This is the
**fresh-buffer** pattern proven by face-blur / voice-anon (ADR-0035/0036, ADR-0022
refleak fix). It does **not** mutate buffers in place, so it sidesteps the
wrapper-to-native refcount failures that killed the three earlier pad-probe attempts
documented in `HardwareBurstInjector` (those mutated in-flight buffers; the bridge does
not).

## Removed

- `audiomixer` element `audio_burst_mixer` (and its `latency=200_000_000`).
- `queue` element `audio_burst_queue`.
- `HardwareBurstInjector` live appsrc pump (`PumpAsync`, `PeriodicTimer`, pump-start
  gate) — class becomes `BurstMixBridge`.
- The two link arms in `CapturePipelineHost` that built mixer.sink_0 / sink_1 and
  `burstMixer.Link(audioTee)`; replaced by `bridge.Head` link from the post-caps source
  and `bridge.Tail.Link(audioTee)`.

## Test compatibility

- `BurstDetector` (Goertzel @ 8 kHz, 50 ms window): burst frequency/duration/amplitude
  and sample-precise window unchanged → detected identically. **Action:** verify the
  detector does not assert a specific non-zero audio-vs-video PTS delta — the old path
  had a ~150 ms skew that will now be ~0; if a delta tolerance is encoded, widen/recenter
  it.
- `BurstCapture` (PTS-aligned BMP dumps): video path untouched → unaffected.
- No unit tests in this project ([[no-unit-tests-source-feature-work]]); verification is
  build + host-smoke + a burst-on recording re-measured for burst-vs-overlay alignment
  (expect ~one frame, down from ~150 ms).

## Documentation / ADR

- New ADR (next free number, e.g. **0056**) documenting the bridge-based burst,
  superseding the audiomixer approach; follows the ADR-0035/0036 pre-tee managed-bridge
  precedent.
- Update the CLAUDE.md "pre-tee bridge" invariant list and any `docs/` references in the
  same PR (doc-as-contract rule).

## Verification

1. `dotnet build` clean.
2. Host-smoke: real-mode capture with `instrumentation.burst.enabled=true` +
   `instrumentation.overlay.enabled=true`, record on Receiver.
3. ffprobe + frame: 8 kHz burst onset PTS vs the video frame whose `timeoverlay` reads
   the burst-anchor second — expect alignment within ~one frame (was ~150 ms).
4. Run the burst integration tests (`BurstDetector` / `BurstCapture`) — green.

## Risks

- Loud mic + burst clips after summing — expected (clamp), same audible behavior as the
  mixer sum.
- 24-bit packed read-modify-write sign handling — cover in manual verification.
- `BurstDetector` PTS-delta assumption (see Test compatibility) — must be checked, not
  assumed.

## Verification outcome (2026-06-07, host-smoke on real hardware)

**Bridge: confirmed correct.** Producer inter-boundary measured synced — audio vs video
≤ 10 ms (path-latency probe, event 5510), with burst on AND off. The bridge adds only
~3–7 ms at the producer and is strictly 1-in-1-out, so clean-clap A/V lag is identical
burst-on vs burst-off (the bridge has no effect on timing). The `audiomixer`'s 200 ms
aggregator latency — the real defect this design targeted — is removed. Burst now sums
in sync with `timeoverlay` at the producer, exactly as intended.

**The §Verification step-3 expectation ("~one frame") was wrong — `burst-vs-overlay` is
not a reliable perceived-sync metric.** It compares audio against a *producer-PTS label*
burned into the video (`timeoverlay`), which sits ahead of the actual photons by the
USB-webcam capture latency, and additionally folds in the session-dependent Receiver
rebase (ADR-0033, anchor from the first video keyframe) + `rtspsrc` jitter-buffer startup.
Measured `burst-vs-overlay` ranged **50 / 60 / 110 ms across sessions** — unstable.

**Real perceived A/V skew ≈ 50 ms.** Measured with clean hands-in-frame claps
(clap-sound PTS minus hands-meet-frame PTS): **+45–55 ms audio-lag, stable** across
sessions and burst on/off. This is a *pre-existing real-hardware offset* (Receiver
pipeline + capture latency), unrelated to the burst feature, well within the ITU
lip-sync tolerance (~125 ms). An earlier "+114 ms" clap reading was a measurement
artifact — an extraneous sound was mistaken for the clap onset.

**Operator decision:** accept the ~50 ms as-is (no fix); it is a low-priority Receiver
fine-tune at most. The original "110–150 ms crisis" was a measurement artifact
(`burst-vs-overlay` + a contaminated clap), not a product-level desync.

**Methodology note for future A/V-sync checks:** use a real visual+audio event — a hand
clap with the hands clearly in frame, in silence — and compare the clap-sound PTS to the
frame where the palms first touch. Never use `burst-vs-overlay`. Detail recorded in the
auto-memory note `burst-injector-audiomixer-200ms-av-lag`.
