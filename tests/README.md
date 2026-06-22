# RizoCast Source integration tests

Automated tests for the Source RTSP media plane. Sit alongside `src/` per the convention noted in `docs/solution-layout.md`. Black-box against the production stack — depend only on `RizoCast.Contracts`, observe Source behaviour via HTTP API, RTSP wire traffic, and disk artifacts.

## What's covered

> **Phase 10 rework status (W10.9 I1):** the fixtures run the ADR-0057 split-pool config shape
> (`test-video`/`test-audio` pool sources composited by a 1-up virtual device mounted at
> `/devices/live`). The suite covers both the HTTP-API surface (`SourceApiTests` — config CRUD,
> `/api/sources`, `/api/devices` projection + runnability) and the RTSP wire (`SourceRtspTests`,
> re-enabled in W10.9 I1 with the DeviceLaunchBuilder rework — DESCRIBE, decode/FFT routing,
> burst capture against the per-device mount).

| Test | What it verifies | Duration |
| --- | --- | --- |
| `HttpApi_ConfigSourcesDevices_ProjectSplitPoolShape` | Host boots on a split-pool config; `GET/PUT /api/config` round-trips; `GET /api/sources` projects both pools; `GET /api/devices` derives `/devices/<name>` mount + computed layout + runnable verdict | ~4 s |
| `StateWs_OnConnect_SendsSnapshotWithAllSlices` | Single state WebSocket (ADR-0065): on connect `/api/state/ws` pushes a full `snapshot` carrying every read slice (config/sources/devices/catalog/monitors/detection/runtime/capture) | ~5 s |
| `Smoke_H264Aac_Stereo_Describes` | Source process starts, `/healthz` responds, RTSP server binds, `DESCRIBE` returns SDP with 1 video + 1 audio media line + H.264 rtpmap | ~7 s |
| `Smoke_TestMode_NoCaptureHardware_Describes` | Hardware-independent smoke: synthetic test-video + test-audio pool sources mount + `DESCRIBE` succeeds with no capture hardware present | ~7 s |
| `AudioOnly_TestAudio_Mounts_AudioOnlySdp` | Audio-only virtual device (0 video sources + 1 test-audio, ADR-0058): `GET /api/devices` projects it runnable with 0 video sources; `DESCRIBE` yields exactly **one `m=audio`, zero `m=video`** (audio occupies pay0); `PLAY` decodes AAC RTP caps (encoding/channels/rate), `VideoEncoding` stays null. Hardware-independent (synthetic test-audio) | ~13 s |
| `Routing_H264Aac_OneByTwo_Stereo_FftPeaksMatchPlan` | Test-mode multichannel appsrc emits routing tones (300/500/.../1700 Hz) per channel, cyclic-fill matrix lands the right frequency on the right output channel, AAC encode + RTSP transport + AAC decode preserves the routing | ~20 s |
| `BurstCapture_H264Aac_OneByTwo_Stereo_CapturesFramesAndJsonl` | Wall-clock-aligned 8 kHz bursts fire every N seconds, probe detects them via Goertzel filter, captures nearest video frame as 24-bit BGR BMP + appends drift metadata to `bursts.jsonl` | ~30 s |
| `Configurable_FromEnv` | Configurable run driven by `RIZOCAST_IT_*` env vars. Used by `run-source-tests.ps1` wrapper for ad-hoc and long-duration measurements | variable |

The targeted `Configurable_FromEnv` run takes a **layout token** from a fixed closed set (the operator's wall-clock test plan §A): `1x2`, `1x4`, `1x8`, `2x4`, `2x8`, `4x4`, `4x8`. **Since ADR-0057 (i) retired `audio.layout` on the Source side, this token no longer shapes the audio** — it is only the required run-selector marker that triggers `Configurable_FromEnv` (the test no-ops when `RIZOCAST_IT_LAYOUT` is unset). The actual audio channel shape is driven by `-SourceChannelCount` (the device concatenates source channels into ≤4-ch tracks). The set is kept closed for call-site stability with `run-source-tests.ps1`.

## Quick start

```powershell
# Default suite (smoke + routing + burst-capture cases — ~60 s total)
pwsh tests\run-source-tests.ps1 -Suite default

# Targeted run — drift measurement, 60 minutes of stereo with bursts every 10 s
pwsh tests\run-source-tests.ps1 `
  -Layout 1x2 -Preset h264-aac -DurationMinutes 60 -BurstIntervalSec 10 `
  -OutputDir D:\drift-runs\stereo-60min

# CI gate — fail if any A/V drift sample exceeds 100 ms
pwsh tests\run-source-tests.ps1 `
  -Layout 1x2 -DurationSeconds 30 -BurstIntervalSec 5 -MaxAvDriftMs 100
```

Run directly via `dotnet test` for IDE integration or when env vars are set externally:

```powershell
dotnet test tests\RizoCast.Source.IntegrationTests\
```

## Pre-requirements

1. `dotnet build RizoCast.slnx -c Debug` — must succeed before the test fixture can spawn `Source.Host.exe`.
2. GStreamer 1.29+ MSVC x64 runtime accessible. Two acquisition modes (auto-detected by the fixture):
   - **Dev**: operator-provisioned via `GSTREAMER_1_0_ROOT_MSVC_X86_64` + PATH (the standard dev setup; what `build/check-prereqs.cmd` validates).
   - **Portable**: `publish/source/Source.Host.exe` from a `pwsh build/publish-source.ps1` run.

Binary discovery order (`SourceHostFixture.ResolveHostBinary`): `RIZOCAST_IT_BINARY` env var → portable **test bundle** (`<bundle>\source\Source.Host.exe`, detected by `FindBundleRoot` which requires BOTH `source\` and `runner\` siblings — so a stale repo-level `publish\source\` alone never matches) → dev build at `src/Source.Host/bin/Debug/net10.0/Source.Host.exe` → repo-level `publish/source/Source.Host.exe` as a last-resort legacy fallback. The test bundle wins when running from one because it carries the freshly-built host whose `runtime\` the runner also consumes; for in-repo `dotnet test` runs the dev build wins over the repo-level publish so a stale portable bundle can't silently shadow freshly-recompiled code (the trap that bit Wave 4 implementation 2026-05-19).

## Output artifacts

Each test writes to a per-run temp tree under `%TEMP%\rizocast-it\<yyyyMMdd-HHmmss>\<testName>\`:

```
source.config.json     # exact config used (full SourceConfig JSON)
host-stdout.log        # Source.Host's stdout
host-stderr.log        # Source.Host's stderr
logs/                  # Source.Host's own JSON-Lines logs (logs-*.log + rtsp/runtime-*.log)
hardware-map.json      # written by Source.Host's hardware-detection bootstrap
bursts.jsonl           # one record per burst (only when BurstIntervalSec > 0)
burst-NNNN.bmp         # video frame closest to each burst (24-bit BGR, ~2.65 MB each at 720p)
```

`Configurable_FromEnv` writes the same shape under `RIZOCAST_IT_OUTPUT` (or the temp tree if unset).

### bursts.jsonl format

One self-contained JSON object per line. Trailing newline. Fields:

```json
{
  "burstIndex": 1,
  "audio": {
    "rtpPtsNs": 3524808800,
    "detectedAtUtc": "2026-05-19T13:18:20.122+00:00"
  },
  "video": {
    "rtpPtsNs": 3512231021,
    "arrivedAtUtc": "2026-05-19T13:18:20.119+00:00",
    "frameFile": "burst-0001.bmp"
  },
  "drift": {
    "ptsDeltaMs": 12.578
  }
}
```

`drift.ptsDeltaMs` = `(audio.rtpPtsNs - video.rtpPtsNs) / 1_000_000`. Positive = audio PTS leads video PTS.

## How the routing-tone verification works

The Source's test-mode audio source (since Wave 1 of the test infrastructure) is no longer a single `audiotestsrc` at 440 Hz on every channel — it's an `appsrc` synthesising distinct per-channel sine tones from the plan `[300, 500, 700, 900, 1100, 1300, 1500, 1700]` Hz. Source channel `i` carries frequency `plan[i % len(plan)]`.

The cyclic-fill matrix (ADR-0009) routes those source channels through to layout output channels. For source-channel-count=2 and layout `1x2`, the routing is identity passthrough (ch0=300 Hz, ch1=500 Hz). For larger layouts the source channels are re-replicated cyclically — e.g. layout `1x4` with source=2 yields output `[300, 500, 300, 500]`.

The probe RTSP-decodes the audio track into per-channel F32LE PCM, collects 4096 samples, applies a Hann window + forward-real FFT (MathNet.Numerics), and picks the highest-magnitude bin. Asserting that bin's frequency matches the cyclic-fill plan ± 20 Hz (FFT bin width ≈ 12 Hz) proves the matrix is correct end-to-end.

## How the burst-capture verification works

When `BurstIntervalSec > 0`, the test-mode appsrc adds a 100 ms 8 kHz tone burst (auto-clamped to `sampleRate/4` Hz when `sampleRate ≤ 32 kHz` to stay below Nyquist) at +6 dB above the routing tones, fired on **producer-running-time** boundaries: `sampleRunningTimeSec = firstPushRunningTimeNs/1e9 + sampleIndex/sampleRate`, burst active when `sampleRunningTimeSec >= burstIntervalSec && (sampleRunningTimeSec % burstIntervalSec) < 0.1`. Visual coupling: bursts coincide with the producer's `timeoverlay` reading `00:00:10.000`, `00:00:20.000`, ..., `00:01:00.000`, ... — operator can manually verify A/V sync in VLC against the burned-in elapsed-time display. **k=0 (session-start) is skipped** because `firstPushRunningTimeNs ≈ 40 ms` falls inside the `[0, 0.1)` window. (Anchor changed from wall-clock to running-time on 2026-05-22 after the wall-clock anchor produced a constant `firstPushWallSec mod burstIntervalSec` offset against the timeoverlay display.)

The probe runs a Goertzel filter tuned to 8 kHz with a 50 ms integration window (2400 samples @ 48 kHz). When the filter's power output exceeds `1e5`, a burst is recorded:

1. The audio sample's RTP PTS at trigger time is captured.
2. The probe queries its 60-frame video ring buffer for the frame whose RTP PTS is closest to the burst PTS.
3. That frame's RGB bytes are written as a 24-bit BGR BMP (no compression — `BmpWriter.Write`).
4. A JSON-Lines record with all four timestamps (audio PTS, video PTS, audio detected wall-clock, video arrived wall-clock) is appended.

Operators inspect the BMPs visually — the testMode video chain (`videotestsrc pattern=18 → timeoverlay → clockoverlay`) burns two timestamps into every frame: `timeoverlay` paints producer running-time `HH:MM:SS.fff` in the top-left (same domain as burst trigger → bursts visually align here), `clockoverlay` paints system local wall-clock `HH:MM:SS` in the bottom-right (situational real-world context — e.g. correlate session with external log timestamps). The BMP labelled `burst-0003.bmp` should display `timeoverlay = 00:00:30.000 ± frame-interval` because the 3rd burst (after the k=0 skip) fires at exactly 30 s of producer running-time. For programmatic A/V drift analysis the `drift.ptsDeltaMs` field is the load-bearing column.

**timeoverlay vs the previous managed `textoverlay.Text` approach.** Earlier iterations drove a managed `System.Threading.Timer` updating `textoverlay.Text` to get 3-digit ms precision — that path explodes Pango's per-unique-string layout cache (39 GB / 20 min, see project memory `pango-textoverlay-leak`) and is **forbidden**. The GStreamer-native `timeoverlay` element renders `HH:MM:SS.fff` with the same ms precision using a built-in format that does not touch the layout cache the same way (~30 unique strings/sec, well below the explosion threshold). `clockoverlay` is added with its default `%H:%M:%S` (1 unique string/sec, negligible cache pressure) to surface the wall-clock anchor independently.

## Known limitations

- **Admin port is dynamic per test** since the W10.8 H3 fixture migration — `ConfigBuilder.Build(adminPort: …)` writes `listener.port` and Source.Host binds Kestrel from that config slice, so the suite no longer requires the default 5444 to be free (an operator bundle may hold it). Tests stay serial via `xunit.runner.json` (`maxParallelThreads=1`) because each case boots a full host + GStreamer runtime.
- **Burst trigger is sample-precise on producer running-time** (anchored at first push, derived from `sampleIndex × 1/sampleRate`). PeriodicTimer tick jitter does **not** smear burst onset — content is generated from `sampleIndex`, not the wall clock. Receive-side `detectedAtUtc` / `arrivedAtUtc` fields in `bursts.jsonl` are still wall-clock stamps taken when buffers cross the probe, so end-to-end latency measurement (encode + payload + RTSP + decode) remains valid against those columns; the ±20 ms noise floor that affected the previous wall-clock-anchored burst trigger no longer applies.
- **AAC at < 96 kbps may smear the 8 kHz burst** via psychoacoustic masking. The test config pins AAC at 128 kbps; do not lower below that for burst-capture tests.
- **AV1 + Opus** support is present in the probe but unverified — Wave 4 default suite uses h264-aac only. Operator-driven `-Preset av1-opus` runs are expected to work but may surface decoder availability gaps (`avdec_av1` not in MUST bundle whitelist).

## Where to read more

- `plans/keen-puzzling-hollerith.md` — full test infrastructure plan with rationale per section.
- `src/RizoCast.MediaCore.Source/Pipeline/CaptureSourceFactory.cs` — production-side test-mode appsrc (multichannel routing + bursts) + `videotestsrc → timeoverlay → clockoverlay` dual-anchor video source.
- `docs/adr/0009-audio-layout-enum-with-cyclic-fill.md` — the cyclic-fill semantics the routing test verifies.
- `docs/adr/0023-producer-audio-gate-by-first-video-buffer.md` — startup-gate timing the burst test inherits.
