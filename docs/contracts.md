# Contracts — Source slice

> Tier 2 reference. Parent TDD §RizoCast.Contracts + §API & Contracts. The C# types in `RizoCast.Contracts` are the primary source of truth; this document holds the JSON shape, invariants and examples.

Phase 2 W2.1 (2026-05-18) added the Receiver section below. The Source section — Phase 1a/1b.

## General rules

- **Full-document writes.** `PUT /api/config` accepts the whole document. The server atomically overwrites the file (`.tmp → File.Replace`). There is no revision/concurrency control — see [ADR-0010](adr/0010-no-config-validation-trust-operator.md).
- **Missing config** → the server generates a default. The default is deliberately **not-runnable**: empty `deviceId`s, `null` capture formats, empty encoder elements — see [ADR-0018](adr/0018-capture-format-nullable-and-auto-seed.md). A hardcoded placeholder format is forbidden.
- **First-run auto-seed.** On the first start, as soon as `HardwareDetectionService` finishes the `startup-full` probe, `SourceStartupHostedService.OnCatalogUpdated` seeds into the config the first sorted device + the first (largest) format + the first available **software** encoder from the preset codec list. See [ADR-0018](adr/0018-capture-format-nullable-and-auto-seed.md) §Seeder flow. An existing runnable config is not touched by the seeder.
- **ConfigChanged event.** Every successful `WriteAsync` (including the first-run seed + auto-seed + operator-driven `PUT /api/config`) fires `ISourceConfigStore.ConfigChanged`. `RtspServerHost` — the only subscriber — orchestrates a full recycle (RTSP factory + producer pipeline) per [ADR-0019](adr/0019-config-change-orchestrator-and-tcp-only.md).
- **No schema validation.** A broken/out-of-range document is saved; the pipeline will fail at `runtime/start` if resources are unavailable.
- **Load-time structural integrity.** At process start the config must deserialize into the `SourceConfig` type. If the JSON is malformed or the types do not match — the process fails. This is structural integrity, not semantic validation.
- **JSON Source Generator** for serialization (`System.Text.Json.Serialization.JsonSerializable`); reflection mode is forbidden. Closed enums stay in the types — deserializing an unknown enum value → structural error → load fail / save 500.

## `source.config.json`

```json
{
  "listener": {
    "bindAddress": "127.0.0.1",
    "port": 5444
  },
  "auth": {
    "mode": "disabled"
  },
  "tls": null,
  "sources": [
    {
      "id": "cam1",
      "name": "Logitech BRIO",
      "kind": "local-capture",
      "deviceId": "mf:video:0",
      "videoFormat": {
        "width": 1920,
        "height": 1080,
        "frameRate": "30/1",
        "pixelFormat": "NV12",
        "bitDepth": 8
      }
    },
    {
      "id": "mic1",
      "name": "Microphone (Realtek)",
      "kind": "mic",
      "deviceId": "wasapi2:audio:in:0",
      "audioFormat": {
        "sampleRate": 48000,
        "channelCount": 2,
        "sampleFormat": "S16LE"
      }
    }
  ],
  "devices": [
    {
      "name": "studio",
      "videoSourceIds": ["cam1"],
      "audioSourceIds": ["mic1"],
      "video": {
        "codec": "av1",
        "bitrateKbps": 6000,
        "frameRateFps": 30,
        "gopSeconds": 1.6
      },
      "audio": {
        "codec": "opus",
        "bitrateKbps": 128,
        "sampleRate": 48000
      },
      "output": {
        "width": 1920,
        "height": 1080
      },
      "processing": null
    }
  ],
  "audio": {
    "layout": "1x2"
  },
  "encoder": {
    "preset": "av1-opus",
    "video": {
      "element": "nvav1enc",
      "bitrateKbps": 6000
    },
    "audio": {
      "element": "opusenc",
      "bitrateKbps": 128
    }
  },
  "rtsp": {
    "bindAddress": "127.0.0.1",
    "port": 8554,
    "mountPoint": "/live",
    "credentials": {
      "mode": "anonymous"
    }
  },
  "testMode": {
    "enabled": false,
    "burstIntervalSec": 0
  },
  "instrumentation": {
    "overlay": { "enabled": false },
    "burst": { "enabled": false, "intervalSec": 10 }
  },
  "confidentiality": {
    "enabled": false,
    "detector": "yunet",
    "detectEveryNFrames": 4,
    "downscaleWidth": 320,
    "marginPercent": 0.4,
    "method": "gaussian",
    "kernelSize": 64,
    "confidenceThreshold": 0.6
  },
  "audioPrivacy": {
    "enabled": false,
    "method": "mcadams",
    "mcAdamsAlphaMin": 1.15,
    "mcAdamsAlphaMax": 1.2,
    "frameMs": 12,
    "hopMs": 4,
    "lpcOrder": 20,
    "pitchSemitones": 0
  }
}
```

### Field rules

The fields below describe the **expected** shape. The server does not validate values. The listed ranges / regex / closed enums are **UI hints** and a **runtime preflight contract**, not save-time validation. An out-of-range save succeeds; runtime/start will fail with `config_not_runnable` / `encoder_unavailable` / a GStreamer error when it tries to use the unsuitable value.

| Field | Type | Description |
| --- | --- | --- |
| `listener.bindAddress` | string | IPv4/IPv6 literal. Default `127.0.0.1`. Public bind is not supported in Phase 1. |
| `listener.port` | int | 1..65535. Default `5444`. |
| `auth.mode` | enum | Only `"disabled"` valid (TDD invariant). |
| `tls` | object \| null | `null` (default) = plaintext HTTP/WS/RTSP. Non-null = `TlsConfig` ⇒ HTTPS-only + WSS + RTSPS with an operator-provisioned cert ([ADR-0037](adr/0037-tls-for-http-ws-rtsp-surfaces.md); TLS decoupled from auth). Shape: `{ "certKind": "pfx" \| "pem", "certificatePath": string, "keyPath": string \| null, "password": string \| null }`. `keyPath` required iff `pem`; `password` is the PFX password (redacted to `***` in logs). Not validated at save (ADR-0010) — bad paths/passwords fail loudly at boot. |
| `sources` | array | **Phase 10 capture pool** ([ADR-0042](adr/0042-multi-source-capture-pool.md)). Flat list of addressable inputs (`PoolSource[]`), each keyed by `id` and referenced from `devices[]`. **Replaces the singular `capture.video`/`capture.audio` pins** (greenfield — no `capture` block anymore). Default `[]` (fresh first-run config carries no sources). Each entry discriminated by `kind`; see §`sources[]` (PoolSource) below. One hardware open per source regardless of how many devices/cells reference it (refcount per `id`, ADR-0011). |
| `devices` | array | **Phase 10 virtual devices** ([ADR-0044](adr/0044-multi-mount-rtsp-virtual-devices.md)). Each (`VirtualDevice`) composes 0..4 pool video sources into a computed grid + concatenates pool audio sources into audio tracks, re-encodes at per-device settings, and is published at its own RTSP mount `/devices/<name>`. Floor ≥1 of {video, audio} — 0 video iff ≥1 audio → audio-only mount ([ADR-0058](adr/0058-audio-only-virtual-device.md)). Default `[]`. Configured full-document via `PUT /api/config`; not validated at save (ADR-0010 — runnability is a runtime check). See §`devices[]` (VirtualDevice) below. |
| `audio.layout` | enum | Closed set: `"1x1" \| "1x2" \| "1x3" \| "1x4" \| "1x5" \| "1x6" \| "1x8" \| "2x4" \| "2x5" \| "2x6" \| "2x8" \| "3x4" \| "3x5" \| "4x4" \| "4x5" \| "4x8" \| "8x8"`. Format `NxC` where `N` is the number of audio tracks and `C` is the channels in each. Total = `N*C`. Missing channels are filled cyclically: `target[i] = source[i mod channelCount]`. See [ADR-0009](adr/0009-audio-layout-enum-with-cyclic-fill.md). |
| `encoder.preset` | enum | `"av1-opus" \| "h264-aac"`. Determines the expected RTP payload set. |
| `encoder.video.element` | string | Must be present in the current codec map and compatible with `preset`. Otherwise `encoder_unavailable`. |
| `encoder.video.bitrateKbps` | int | 500..50000. |
| `encoder.audio.element` | string | Same as video. |
| `encoder.audio.bitrateKbps` | int | 32..512. |
| `encoder.audio.sampleRate` | int | Encoder output sample rate. Allowed: `8000 \| 16000 \| 24000 \| 32000 \| 48000`. The `audioresample` in the pipeline adapts the capture rate to this value, so the capture device need not match. Default `48000` (LL-DASH target). Not validated at save; an unsupported value surfaces as a caps negotiation failure at `runtime/start`. **Applies to AAC only.** For **Opus** (`av1-opus`) the value is **ignored and forced to 48000** ([ADR-0051](adr/0051-opus-encoder-output-pinned-48khz.md)): the Opus container/RTP clock is fixed at 48 kHz, encoding at a different rate desynchronizes the CMAF track-timescale from the DASH MPD audio-timescale → artifact-ridden DASH audio. **As of [ADR-0053](adr/0053-source-native-audio-capture-working-rate.md)** this is the working rate of the **entire** audio path: the producer normalizes the native capture to exactly this (`AudioPathRates.WorkingRate = preset==Opus?48000:sampleRate`), so the encoder `audioresample` is a no-op in steady state; the UI locks the control to 48000 for the `av1-opus` preset. |
| `rtsp.bindAddress` | string \| null | IPv4 literal (or a DNS-resolvable hostname with the risk that resolution fails at runtime). **Optional** — the field's absence in a legacy config's JSON is treated as `"127.0.0.1"`. The fresh-config default is `"127.0.0.1"` (loopback — Receiver same-host + local VLC). `"0.0.0.0"` — bind on all interfaces (LAN/WAN external clients); the operator explicitly opts in, because auth/TLS remain placeholders (CLAUDE.md §Auth/TLS) — an anonymous unencrypted RTSP listener is opened to the network. A specific IP (e.g. `"192.168.1.50"`) — bind on a single NIC of a multi-network host. Not validated at save; an invalid bind surfaces at attach as `rtsp_server_start_failed`. See [ADR-0027](adr/0027-rtsp-bindaddress-configurable.md). |
| `rtsp.port` | int | 1..65535. Default `8554` (IANA-registered RTSP port). Must differ from `listener.port`; a collision surfaces at `runtime/start` as `rtsp_server_start_failed`. Privileged ports (<1024) may require an admin-elevated process on locked-down Windows installs — the operator is responsible for enabling the bind. |
| `rtsp.mountPoint` | string | Pattern `^/[a-zA-Z0-9_-]{1,32}$`. **Phase 10: passthrough-only.** The single local-capture `/live` mount is **gone** — virtual-device video is served per device at `/devices/<name>` ([ADR-0044](adr/0044-multi-mount-rtsp-virtual-devices.md)). `rtsp.mountPoint` now addresses **only** the IP-camera passthrough factory (a `sources[]` entry whose `kind=="ipcamera"` + `ipCamera.mode=="passthrough"` re-payloads the camera verbatim past the producer; ADR-0039). |
| `rtsp.credentials.mode` | enum | `"anonymous" \| "basic"`. **`"basic"` is functional** ([ADR-0071](adr/0071-rtsp-basic-auth.md)): when set, `username`/`password` are required and the Source builds a single per-server `GstRTSPAuth` basic token (role `rizocast-user`, no anonymous default token → unauthenticated clients get RTSP **401**). One pair for the whole Source (not per-mount/per-device); password stored **plaintext** (parity with `tls.password`, ADR-0010; redacted to `***` in logs). Orthogonal to TLS — works over plaintext RTSP or RTSPS. Empty `username`/`password` with `mode == "basic"` → fail-fast `auth_credentials_missing` at attach (not at save, ADR-0010). |
| `testMode.enabled` | bool | If `true` — capture is not opened, synthetic sources are used. Video — `videotestsrc pattern=18 (ball) → timeoverlay → clockoverlay` with the shape (resolution/fps/pixelFormat/bitDepth) from `testMode.video` (or the host-default 720p30 NV12 when `null`). Audio — `audiotestsrc 440 Hz` when `audioChannelCount≤1 && burstIntervalSec==0`; otherwise `appsrc` per-channel routing tones (300/500/.../1700 Hz) + optional bursts; generated at the working rate (independent of the mic source `audioFormat.sampleRate`). The shape comes from `testMode.*`, **not** from `sources[]` — test mode is independent of the physical hardware and **works even without a camera/microphone**: in test mode the runnability gate requires only `encoder.*.element`, and `sources[].deviceId`/`videoFormat`/`audioFormat` may be empty/`null`. The producer and the RTSP consumer read one effective format (`SourceConfigEffectiveFormat`) → the inter-pipe caps always match. |
| `testMode.video` | object \| null | The synthetic video format of the test source (`width`/`height`/`frameRate`/`pixelFormat`/`bitDepth` — the same shape as `sources[].videoFormat`). `null` → host-default 720p30 NV12. Sets the videotestsrc resolution/fps, the RTSP consumer ingress caps and the encoder GOP in test mode. **Independent** of `sources[].videoFormat` (which may be `null` without a camera). UI: a dropdown of test profiles (presets-only — 480p30·Mono / 720p30·Mono / 720p30·Stereo / 1080p30·Stereo / 1080p60·Stereo / 1080p30·8-channel). Meaningful only when `testMode.enabled==true`. |
| `testMode.audioChannelCount` | int | Default `0` (treated as 1 — mono). The channel count of the synthetic audio source in test mode. `0`/`1` → `audiotestsrc` 440 Hz (mono, 1 bar in preview levels). `2+` → multichannel `appsrc` with routing tones — for integration tests that verify cyclic-fill channel routing via FFT (ADR-0009). **Independent** of the mic source `audioFormat.channelCount` and does not affect it. Meaningful only when `testMode.enabled==true`; ignored otherwise. |
| `testMode.burstIntervalSec` | int | Default `0`. When > 0 (and `testMode.enabled==true`), the audio appsrc adds a 100 ms 8 kHz tone-burst (auto-clamped to `sampleRate/4` Hz when `sampleRate ≤ 32 kHz` to stay under Nyquist) when `sampleRunningTimeSec >= burstIntervalSec && (sampleRunningTimeSec % burstIntervalSec) < 0.1` — i.e. on producer-running-time boundaries. Visual: at `interval=10` the bursts are heard exactly when `timeoverlay` shows `00:00:10.000`, `00:00:20.000`, ..., `00:01:00.000`, ... k=0 (session-start, `firstPushRunningTimeNs ≈ 40 ms < BurstDurationMs=100 ms`) is skipped — operator-requested 2026-05-22. Used by integration tests (`tests/RizoCast.Source.IntegrationTests/`) for drift measurement via RTP PTS deltas (`BurstDetector` looks for 8 kHz energy; `BurstCapture` correlates frames via PTS, not wall-clock). Production: always `0`. |
| `instrumentation` | object \| null | **Optional**. Diagnostic instrumentation for the real-hardware path. Orthogonal to `testMode` — when `testMode.enabled==true` the instrumentation flags are ignored (the testmode source already emits overlay+burst natively). `null` (or the field absent) = "both off"; the consumer (`CapturePipelineHost.OpenAsync`) treats null as fully disabled. Not validated at save (ADR-0010). Read-once at producer open — flipping the flags requires a producer recycle, which happens automatically via the ConfigChanged orchestrator ([ADR-0019](adr/0019-config-change-orchestrator-and-tcp-only.md)). |
| `instrumentation.overlay.enabled` | bool | Default `false`. When `true` (and `testMode.enabled==false`), the producer pipeline inserts `timeoverlay → clockoverlay` between `video_caps` and `video_tee` — the same elements + properties as the testmode bin (top-left running-time `HH:MM:SS.fff`, bottom-right wall-clock). Pre-tee placement → the overlay is rasterized into the pixel data, visible on preview, RTSP (post-encode), and downstream Receiver-side recording + DASH. The Pango cache cost is bounded, the same load testmode runs successfully. |
| `instrumentation.burst.enabled` | bool | Default `false`. When `true` (and `testMode.enabled==false` and `intervalSec > 0`), the producer inserts `audiomixer` between `audio_caps` and `audio_tee`; the mixer's second sink-pad receives a burst from a dedicated `appsrc` that pushes silence outside burst windows and an 8 kHz sine (clamped to `sampleRate/4` if sampleRate ≤ 32 kHz, the same Nyquist guard as in testmode) inside the windows `[k·intervalSec, k·intervalSec + 100ms)` for k≥1. The burst frequency / duration / amplitude are identical to testmode → `BurstDetector` Goertzel triggers without changes (when the capture rate ≥ 32 kHz). **Format coverage:** all four members of the `SampleFormat` closed enum (`S16LE` / `S24LE` / `S32LE` / `F32LE`) — the appsrc emits in the same format as the live mic, the mixer need not convert. Pump cost: ~50 byte[] allocations/sec (like the testmode appsrc pump). Audio latency: +5–10ms (mixer aggregator). Three failed prior iterations of the pad-probe + buffer-replace approach (Map(WRITE) refused / MakeWritable refused / copy-then-replace caused `gst_mini_object_unref REFCOUNT > 0` asserts + inaudible burst) drove the move to mixer + appsrc 2026-05-27. |
| `instrumentation.burst.intervalSec` | int | Running-time burst period in seconds. Default `10` (matches `tests/run-source-tests.ps1 -BurstIntervalSec` default). Must be `> 0` when `burst.enabled==true`; `0` with `enabled==true` surfaces as the pad probe degenerating to a no-op (defensive — the operator should use `enabled==false`). |
| `confidentiality` | object \| null | **Optional** ([ADR-0035](adr/0035-source-confidentiality-face-blur.md)). Producer-level best-effort face blur. `null`/absent = off; the consumer (`CapturePipelineHost.OpenAsync`) treats null as disabled. Orthogonal to `testMode` — when `testMode.enabled==true` the bridge is skipped. Read-once at producer open; flipping requires a producer recycle (automatic via the ConfigChanged orchestrator, [ADR-0019](adr/0019-config-change-orchestrator-and-tcp-only.md)). Not validated at save (ADR-0010). |
| `confidentiality.enabled` | bool | Default `false`. When `true` (and `testMode.enabled==false` and the video substream is runnable), the producer splices an `appsink → OpenCvSharp face detector → appsrc` bridge between `video_caps` and the (optional) overlay/`video_tee` head: faces are detected + blurred before encode → reaches preview, RTSP, downstream recording + DASH in one pre-tee pass. Best-effort, **not** a privacy guarantee (profile/occlusion/poor light may slip through — a contractual property, not a defect). |
| `confidentiality.detector` | enum | `"yunet" \| "haar"`. Default `"yunet"` (compact DNN, OpenCV Zoo, MIT). `"haar"` — frontal-only `CascadeClassifier` fallback (no per-face score). Both CPU-only; the model asset is loaded from `{AppContext.BaseDirectory}/models/` (bundled — a missing file → `pipeline_build_failed` fail-fast). |
| `confidentiality.detectEveryNFrames` | int | Default `4`. Detect on every N-th frame; boxes are held + re-applied between detect frames (presenter mode → no fast motion). `>= 1`. Lowers only the detector cost — the per-frame BGR-convert + blur floor does not depend on N. |
| `confidentiality.downscaleWidth` | int | Default `320`. The width (px) to which the frame is downscaled before detection; boxes are scaled back. Smaller = cheaper + less accurate. Height is derived from the aspect ratio. |
| `confidentiality.marginPercent` | float | Default `0.4` (raised from 0.25, operator 2026-05-29). The fraction the box is expanded by on each side before blur (0.4 = +40%). Makes the blurred square noticeably larger than the bare face; covers a tight detector crop + head drift + hair/chin. |
| `confidentiality.method` | enum | `"gaussian" \| "pixelate"`. Default `"gaussian"`. The obfuscation method for each margin-expanded box. |
| `confidentiality.kernelSize` | int | Default `64` (raised from 31, operator 2026-05-29 — the fixed Gaussian kernel barely softened large faces). Blur granularity in px: the ROI is downscaled to ~`ROI/kernelSize` cells and upscaled back (`gaussian` = LINEAR smooth, `pixelate` = NEAREST mosaic), so **larger = bigger cell = stronger**. No odd requirement (this is a downscale factor, not a Gaussian kernel); floored at 2. **SourceAdminClient surfaces `kernelSize` + `marginPercent` via a UI-only strength preset (`low`/`normal`/`max`); off-preset values → "Custom". The contract does not change — the preset is sugar in the UI, see `privacyPresets.ts`.** |
| `confidentiality.confidenceThreshold` | float | Default `0.6`. YuNet score threshold `[0,1]` below which detections are discarded. Ignored by Haar (no score). Higher = fewer false positives + more misses. |
| `audioPrivacy` | object \| null | **Optional** ([ADR-0036](adr/0036-source-audio-privacy-voice-anonymization.md)). Producer-level best-effort voice anonymization. `null`/absent = off; the consumer (`CapturePipelineHost.OpenAsync`) treats null as disabled. **Unlike `confidentiality`, it is applied in test mode too** (synthetic audio is anonymized as well). Read-once at producer open; flipping requires a producer recycle (automatic via the ConfigChanged orchestrator, [ADR-0019](adr/0019-config-change-orchestrator-and-tcp-only.md)). Not validated at save (ADR-0010). |
| `audioPrivacy.enabled` | bool | Default `false`. When `true` (and the audio substream is runnable), the producer splices an `appsink → DSP → appsrc` bridge between `audio_caps` and the (optional instrumentation `audiomixer` /) `audio_tee`: a randomized-α McAdams formant transform is applied before encode → reaches preview levels, RTSP, downstream recording + DASH in one pre-tee pass. Words stay intelligible; identity/voiceprint is removed. Best-effort, **not** forensic-grade (contractual property). |
| `audioPrivacy.method` | enum | `"mcadams"` (single value for now). Default `"mcadams"`. Closed enum — a seam for a future phase-vocoder method (ADR-0036 §Alternatives). |
| `audioPrivacy.mcAdamsAlphaMin` / `.mcAdamsAlphaMax` | float | Default `1.15` / `1.2` (operator-ratified bass-leaning range, Phase 5 gate 2026-05-29). The range from which the McAdams coefficient α is randomized per session (φ → φ^α on the phases of the complex poles); per session — "no trivial inverse". `1.0` = identity; α < 1 raises the low formants (brighter/"squeakier"), α > 1 lowers them (darker/bassier), the effect saturates above ~1.6. The clipping of word attacks grows with \|α−1\| (knee ~1.15–1.2): on [1.25,1.3] it is audible, so the default was lowered toward 1.15–1.2. **SourceAdminClient surfaces α via a UI-only SR-aware strength preset (`low`/`normal`/`max`): α is computed from the preset + the capture `sampleRate` (reference range @16 kHz: low [1.08,1.11], normal [1.15,1.20], max [1.25,1.32]), because the shift is Nyquist-relative. Off-preset/after an SR change → "Custom". The contract does not change, see `privacyPresets.ts`.** |
| `audioPrivacy.frameMs` / `.hopMs` | int | Default `12` / `4` (operator-ratified Phase 5 gate; shorter than the 20/10 McAdams reference — a smaller block localizes word attacks better, softening the transient artifact). LPC analysis frame + OLA hop (ms). `hopMs < frameMs`; ~ (frameMs − hopMs) gives a constant audio-only latency (~8 ms). |
| `audioPrivacy.lpcOrder` | int | Default `20`. The linear-prediction order (number of poles of the spectral envelope). `>= 1`. |
| `audioPrivacy.pitchSemitones` | float | Default `0`. **Reserved — must be `0` in this release** (McAdams implements only the formant transform). Non-zero → `pipeline_build_failed` fail-fast at producer open. |
| | | **Defaults note:** the values above are C# record initializers that the first-run seeder + UI normalize write verbatim. A hand-written minimal `{ "enabled": true }` leaves the tunables at `0` (System.Text.Json does not reproduce property initializers for absent fields) → the producer bridge floors them to these reference defaults on open. Genuinely contradictory *present* values (e.g. `frameMs ≤ hopMs`) → `pipeline_build_failed`. |

### `sources[]` (PoolSource) — Phase 10 capture pool

`sources[]` is a flat pool of addressable inputs ([ADR-0042](adr/0042-multi-source-capture-pool.md); C# `RizoCast.Contracts.Source.PoolSource`, TS `PoolSource`). Each entry is discriminated by `kind` (closed enum `SourceKind`): a record is **either** a video kind (`local-capture` / `ipcamera` / `desktop` — mirroring the Phase 8/9 `SourceType`), **or** the audio `mic` — never both. Only the fields meaningful for `kind` are honoured; the rest are ignored. Not validated at save (ADR-0010).

```jsonc
{
  "id": "cam1",
  "name": "Logitech BRIO",
  "kind": "local-capture",       // "local-capture" | "ipcamera" | "desktop" | "mic"
  "deviceId": "mf:video:0",      // local-capture / mic addressing; ignored for ipcamera / desktop
  "ipCamera": null,              // honoured only when kind == "ipcamera" (shape = IpCameraConfig)
  "desktop": null,               // honoured only when kind == "desktop"   (shape = DesktopCaptureConfig)
  "videoFormat": { "width": 1920, "height": 1080, "frameRate": "30/1", "pixelFormat": "NV12", "bitDepth": 8 },
  "audioFormat": null            // honoured only when kind == "mic"       (shape = AudioFormat)
}
```

| Field | Type | Description |
| --- | --- | --- |
| `id` | string | Stable pool-local id, referenced by `devices[].videoSourceIds[]` + `devices[].audioSourceIds[]`. Expected pattern `^[a-zA-Z0-9_-]{1,32}$`; **not** validated at save (ADR-0010). An unresolved reference → `view_source_unresolved` on device runnability. |
| `name` | string | Operator-facing display name for the source picker UI. Free-form, informational. |
| `kind` | enum | Closed `SourceKind`: `"local-capture" \| "ipcamera" \| "desktop" \| "mic"`. Selects which addressing/format fields below are meaningful. The video kinds mirror `SourceType` (ADR-0038/0040) one-to-one; `mic` — the audio side of the pool. |
| `deviceId` | string \| null | Structured hardware ID for `local-capture` (`mf:`/`ds:`/`dlb:`) and `mic` (`wasapi2:`/`asio:`/`dlb:`). The form is `<driver>:<channel>:<handle>`, where **`<handle>` = the device's stable hardware handle**, NOT a positional index ([ADR-0070](adr/0070-stable-hardware-handle-device-id.md)): mediafoundation → `device.path` (`mf:video:\\?\usb#vid_07ca...#{guid}\global`), wasapi2 → the endpoint id, asio → `device.id`; directshow/decklink (no stable handle) → a numeric slot (`ds:video:0`/`dlb:video:0`). The same physical device keeps one id between Reprobe/rebuild — a source binds 100% to the hardware, resolution is self-contained (without the catalog). `null`/empty = "not yet configured" (runnability rejects). Ignored for `ipcamera` / `desktop`. |
| `videoFormat` | object \| null | Capture format for `local-capture`. `null` = not yet configured. Ignored for `desktop` (native resolution), `ipcamera` (camera-native shape flows through the fan-out, resize in per-device composition — ADR-0039 amend 2026-06-21) and `mic`. Shape = `VideoFormat` (`width`/`height`/`frameRate`/`pixelFormat`/`bitDepth` — the same rules `capture.video.format` had). |
| `audioFormat` | object \| null | Capture format for `mic`. `null` = not yet configured. Ignored for the video kinds. Shape = `AudioFormat` (`sampleRate`/`channelCount`/`sampleFormat`; `channelCount` is load-bearing, rate/format are informative per [ADR-0053](adr/0053-source-native-audio-capture-working-rate.md)). |
| `ipCamera` | object \| null | **Honoured only when `kind=="ipcamera"`** ([ADR-0038](adr/0038-generalized-video-sourcetype-taxonomy.md)/[ADR-0039](adr/0039-ip-camera-ingest-dual-mode.md)). Addressing of an external RTSP camera — **addressing only** (codec facts from the camera's `DESCRIBE`, CLAUDE.md §Control vs media plane). Shape = `IpCameraConfig` (`url` / `username?` / `password?` / `transport:"tcp"` / `mode:"passthrough"\|"decode"` — the same rules and codes `ip_camera_connect_failed`/`ip_camera_codec_unsupported` that `capture.video.ipCamera` had). IP cameras are **not enumerable** ([hardware-detection.md](hardware-detection.md)). |
| `desktop` | object \| null | **Honoured only when `kind=="desktop"`** ([ADR-0040](adr/0040-windows-screen-capture-element-and-addressing.md)). Addressing of a screen-capture source. Shape = `DesktopCaptureConfig` (`monitorIndex` / `frameRate` (default 30) / `showCursor` (default false)). **Capture is always at the monitor's NATIVE resolution** (resolved at runtime from `Source/Monitor` device-caps), the operator sets only `frameRate` — `videoFormat` is not used for desktop. The screen is **not enumerable**; an out-of-range index / missing `gstd3d11.dll` → `desktop_capture_unavailable` at producer-open. |

**Per-source runnability** (`PoolSource.CheckSourceRunnability`, ADR-0042 — capture side only, the encoder is NOT included because encode is per-device): `local-capture` → `deviceId` + `videoFormat`; `ipcamera` → `ipCamera.url` (both modes; decode no longer requires `videoFormat` — ADR-0039 amend 2026-06-21); `desktop` → `desktop` (native res, no format); `mic` → `deviceId` + `audioFormat`. Missing fields surface as dotted tokens (e.g. `["deviceId","videoFormat"]`).

### `devices[]` (VirtualDevice) — Phase 10 virtual devices

`devices[]` — named composite sources ([ADR-0044](adr/0044-multi-mount-rtsp-virtual-devices.md) + [ADR-0043](adr/0043-inprocess-raw-fanout-composition.md); shape reworked [ADR-0057](adr/0057-split-source-pools-per-device-processing.md), audio-only [ADR-0058](adr/0058-audio-only-virtual-device.md); C# `VirtualDevice`, TS `VirtualDevice`). Each = a composited video grid (**0..4** pool video sources, layout **computed** from count — `layout`/`cells[]`/`quadrant` removed, index = quadrant, ADR-0057 (e)) + concatenated audio (0..N pool audio sources, mics + test-audio), processed (optional `processing`) + re-encoded at per-device settings, published at its own RTSP mount `/devices/<name>`. **Major Phase 10 invariant flip:** one Source now exposes MANY mounts (one per device). **Floor = ≥1 of {video, audio}** ([ADR-0058](adr/0058-audio-only-virtual-device.md)): a device can be **audio-only** (0 video iff ≥1 audio → audio-only mount, audio occupies `pay0`, no compositor/video-encode) or **video-only** (≥1 video, 0 audio) — symmetrically. Not validated at save (ADR-0010); structural runnability is a runtime gate.

```jsonc
{
  "name": "studio",                          // middle mount segment /<prefix>/<name>/<suffix>; pattern ^[a-zA-Z0-9._-]{1,32}$ (dot allowed)
  "mountPrefix": "cams",                     // optional leading segment; null/absent → "devices", "" → no prefix (/<name>)
  "mountSuffix": "hd",                        // optional trailing mount segment; blank → omitted. → /cams/studio/hd
  "videoSourceIds": ["cam1"],                // ordered video pool ids, 0..4 (index = quadrant; 0 iff audioSourceIds non-empty → audio-only)
  "audioSourceIds": ["mic1"],                // ordered audio pool ids (mics + test-audio); channels concatenated in list order; 0..N
  "video": {                                 // per-device video output settings (REQUIRED on the wire; IGNORED when videoSourceIds empty)
    "codec": "h264",                         // DeviceVideoCodec token — any mix with audio.codec valid (ADR-0057 (f))
    "bitrateKbps": 6000,
    "frameRateFps": 30,                      // integer fps pinned on the device compositor; drives encoder GOP (ADR-0029)
    "gopSeconds": 1.6
  },
  "audio": {                                 // per-device audio output settings (REQUIRED on the wire; IGNORED when audioSourceIds empty)
    "codec": "opus",                         // DeviceAudioCodec token — independent of video.codec
    "bitrateKbps": 128,
    "sampleRate": 48000                      // output rate (ADR-0068): AAC = operator preset 8000..48000; Opus FORCED to 48000 (ignored)
  },
  "output": { "width": 1920, "height": 1080 }, // composited canvas W×H ONLY (fps/codec moved to `video`)
  "processing": null                         // optional DeviceProcessingConfig (blur/voice-anon/instrumentation); null = all off
}
```

| Field | Type | Description |
| --- | --- | --- |
| `id` | string \| null | **Stable internal device identifier** — `dev-` + 4 lowercase hex (e.g. `dev-a1b2`), unique within the config. Added in [ADR-0065](adr/0065-single-state-websocket.md) as an edit-target identity so editors in the SourceAdminClient can safely resolve Save/Delete targets by `id` even when a live cross-tab config push reorders the array. **NOT part of any mount path** — `name` stays the RTSP mount segment and display label; Receiver resolves by name ([ADR-0044](adr/0044-multi-mount-rtsp-virtual-devices.md) — unaffected). Minting is **server-authoritative** (`SourceConfigStore` mints missing ids on load and every write); every `snapshot`/`config` push the UI receives carries populated ids. Nullable on the wire (`string?` in C#) so legacy `source.config.json` files without the field still deserialize; `SourceConfigStore.Current` always has ids populated before any push or projection. The `newVirtualDevice` client helper mints one for a brand-new device built in the browser (the server normalizer is the backstop). |
| `name` | string | Device name = the middle RTSP mount segment `/<prefix>/<name>/<suffix>` (see `mountPrefix`/`mountSuffix`). Expected pattern `^[a-zA-Z0-9._-]{1,32}$` (dot allowed — dotted names like `media.amp` are valid); **not** validated at save (ADR-0010). Duplicate **full mount paths** across devices collide at mount → `device_mount_conflict`. |
| `mountPrefix` | string \| null | Optional leading mount-path segment, replacing the default `devices` ([ADR-0063](adr/0063-configurable-device-mount-prefix-suffix.md)). **`null` (not set) ⇒ `devices`** (the historical `/devices/<name>` is preserved); **explicit `""` (cleared) ⇒ no leading segment** (path `/<name>`). Surrounding slashes are trimmed; otherwise not validated (ADR-0010). |
| `mountSuffix` | string \| null | Optional trailing mount-path segment after the name (ADR-0063). null/blank ⇒ omitted. The full path is built by a single `VirtualDeviceMount.Build` (Source mount + DTO one builder), example `/cams/studio/hd`. |
| `videoSourceIds` | array | Ordered `VideoPoolSource.id` list, **0..4** entries (index = quadrant; layout computed from count via `VirtualDeviceLayout.ComputedLayout`, ADR-0057 (e)). **0 entries valid iff `audioSourceIds` non-empty → audio-only device** ([ADR-0058](adr/0058-audio-only-virtual-device.md): no compositor, audio occupies `pay0`). 1..4 when present → computed layout. Each id resolves into `videoSources[]` and is runnable, otherwise `view_source_unresolved`/`device_not_runnable`. |
| `audioSourceIds` | array | Ordered `AudioPoolSource.id` list (mics + test-audio); channels are concatenated into audio tracks (channel order = list order, chunked into `1×C` tracks ≤4 ch/track — ADR-0043). May be empty (video-only device); **≥1 when `videoSourceIds` is empty** (audio-only). **No layout selection / cyclic-fill** — straight concatenation. |
| `video` | object | `DeviceVideoSettings` — per-device video re-encode (`codec`/`bitrateKbps`/`frameRateFps`/`gopSeconds`). **Structurally required on every device, but IGNORED by the launch-builder when `videoSourceIds` is empty** — an audio-only device carries no video lane ([ADR-0058](adr/0058-audio-only-virtual-device.md)). |
| `video.codec` | enum | `DeviceVideoCodec` token (`"h264" \| "av1"`). Any mix with `audio.codec` is valid — the coupled `EncoderPreset` was removed (ADR-0057 (f)). Element-per-codec is node-global on `encoder` (`EncoderConfig`). |
| `video.frameRateFps` | int | Integer output fps, pinned on the device compositor (UI presets 15/24/25/30/50/60; the pipeline builds `N/1` caps). Drives the encoder GOP (1.6 s, [ADR-0029](adr/0029-ll-dash-setpoint-tuning.md)). Mixed input fps is allowed. |
| `audio` | object | `DeviceAudioSettings` — per-device audio re-encode (`codec`/`bitrateKbps`/`sampleRate`). **Structurally required, but IGNORED when `audioSourceIds` is empty** — a video-only device carries no audio lane (symmetrically, ADR-0058). `sampleRate` — the encoder output rate ([ADR-0068](adr/0068-per-device-audio-output-sample-rate.md)): for AAC operator-selectable (UI presets 8000..48000), for Opus FORCED to 48000 (ignored — RTP/CMAF clock fixed, ADR-0051). The internal working rate stays 48 kHz. |
| `audio.codec` | enum | `DeviceAudioCodec` token (`"opus" \| "aac"`). Independent of `video.codec` (ADR-0057 (f)). |
| `output` | object | `DeviceOutput` — composited canvas size **only** (`width`×`height`); codec/bitrate/fps moved to `video` (ADR-0057 (f)). |
| `output.width` / `.height` | int | Composited canvas pixel size; real sources are resized into their quadrant + this canvas. |
| `processing` | object \| null | Optional `DeviceProcessingConfig` (`confidentiality`/`audioPrivacy`/`instrumentation`), applied post-composition pre-encode (ADR-0057 (c)). `null` = all stages off. **INVARIANT scalar-only** (RTSP device-recycle diffing — see the `VirtualDevice.cs` docstring). |

**Per-device runnability** (`SourceConfig.CheckDeviceRunnability`, ADR-0044/0057/0058 — structural, ADR-0010 not save-time): floor **≥1 of {video, audio}**; video 1..4 when present (computed-layout floor), audio 0..N, 0 video iff ≥1 audio (audio-only); each `videoSourceIds[]`/`audioSourceIds[]` resolves into the corresponding pool **and** is runnable; the node-global encoder element of the **carried** lane is selected (per-lane conditional — audio-only does not require a video-encoder, ADR-0058). Missing-tokens: `device.no-sources` / `videoSources.count=<n>` / `video[<i>].sourceId=<id>` / `video[<i>].source-not-runnable=<id>` / `audio[<id>]` / `audio[<id>].not-runnable` / `encoder.<codec>.element`. Codes: `view_source_unresolved` (id does not resolve) vs `device_not_runnable` (resolves but not runnable / structural). See [error-catalog.md §Virtual devices](error-catalog.md#virtual-devices) + [runtime-states.md](runtime-states.md).

### `tls` (TlsConfig) — fields

`tls` — a sub-object of type `TlsConfig` ([ADR-0037](adr/0037-tls-for-http-ws-rtsp-surfaces.md); C# `RizoCast.Contracts.Source.TlsConfig`, populates `SourceConfig.Tls` and `ReceiverConfig.Tls`). `null` (default) ⇒ plaintext HTTP/WS/RTSP (Phase 1/2 behavior). Non-null ⇒ **HTTPS-only** (one listener, no HTTP fallback, no dual-listen) + WSS (auto) + — Source-only — RTSPS. Certs are **operator-provisioned**, **boot-only** (changing the cert = restarting the host), and **not validated at save** ([ADR-0010](adr/0010-no-config-validation-trust-operator.md)) — a broken/expired/unreadable cert or a missing secret-ref env-var fails loudly at boot (`tls_cert_load_failed`), **never** silent plaintext. TLS is decoupled from auth (`auth.mode` stays `disabled`; RTSP basic is still rejected — anonymous-over-TLS). RTSPS — TCP-only ([ADR-0019](adr/0019-config-change-orchestrator-and-tcp-only.md)).

```jsonc
"tls": null,            // plaintext HTTP/WS/RTSP (default)
// or:
"tls": {
  "certKind": "pfx",                                  // "pfx" | "pem"
  "certificatePath": "data/certs/source.pfx",
  "keyPath": null,                                    // required for "pem", null for "pfx"
  "password": "hunter2"                               // PFX password; redacted to *** in logs
}
```

| Field | Type | Description |
| --- | --- | --- |
| `tls.certKind` | enum | Closed token `"pfx" \| "pem"`. `pfx` = a single PKCS#12 file; `pem` = a PEM cert-chain + a separate PEM key. Silent kind-substitution is forbidden (CLAUDE.md §Fail fast). |
| `tls.certificatePath` | string | PFX path (when `certKind="pfx"`) OR PEM cert-chain path (when `"pem"`). Absolute or relative to the host content root. Existence is checked at boot, not at save. |
| `tls.keyPath` | string \| null | PEM private-key path. **Required iff `certKind="pem"`**; must be `null` for `pfx` (encrypted PEM keys are out of scope). |
| `tls.password` | string \| null | PFX password. Required iff the PFX is password-protected; `null` for PEM or a password-less PFX. **Redacted to `***` in logs.** |

**Auto-mode (app-generated cert).** Besides operator-provisioned certs, the operator can — instead of hand-provisioning a cert — press the **HTTPS toggle** in admin Settings, and the program generates a self-signed cert itself ([ADR-0054](adr/0054-https-toggle-admin-app-generated-self-signed-cert.md)). `POST /api/tls/provision` ([api.md §TLS](api.md#tls)) writes a password-less PEM cert+key under `data/certs/` and **returns exactly that `TlsConfig`** (`certKind: "pem"`, relative paths, `password: null`) — i.e. the shape of the provision response = the same `TlsConfig` documented above. The endpoint does **not** persist the config (ADR-0010): the UI merges the returned block into the full document and saves it via `PUT /api/config`. Auto-mode certs are always PEM and always password-less.

### Derived encoder values (not persisted)

Part of the encoder settings is computed by the pipeline at the moment of `runtime/start` and is **not** saved into `source.config.json` — an attempt to specify them in the PUT body is ignored (System.Text.Json `UnmappedMemberHandling = Skip`):

- **Keyframe interval (GOP size)** = `ceil(1.6 × frameRateNumerator / frameRateDenominator)`, in Phase 10 from the device output `devices[].output.frameRate` (encode is per-device on the pinned compositor output; ADR-0044/0029). The constant "1.6 s of frames" is aligned with the LL-DASH segment boundary policy (`cmafmux fragment-duration=1600 ms` per the Receiver `DashConfig.SegmentDurationMs` default, [ADR-0029](adr/0029-ll-dash-setpoint-tuning.md) sample-grid alignment revision; supersedes the original 2 s GOP and the intermediate 1 s H.264 / 2 s AV1 split from 2026-05-23). The operator does not control this knob: the correct choice is always derived from the framerate, not a separate slider. **Both presets share a 1.6 s GOP now** — the preset-switch manual coupling (AV1 → bump SegmentDurationMs=2000) is eliminated.

Logging is not configurable via the config; the policy and file naming are fixed (see [logging.md](logging.md)).

### Runnability gate

There is no save-time validation (see [ADR-0010](adr/0010-no-config-validation-trust-operator.md)). Runnability is a runtime gate, checked at two levels in Phase 10:

**1. Per-source** (`PoolSource.CheckSourceRunnability`, ADR-0042) — can a given pool source open and feed the raw fan-out. Capture side only (encoder NOT included — encode is per-device):

| `kind` | Required |
| --- | --- |
| `local-capture` | `deviceId` non-empty + `videoFormat` non-null |
| `ipcamera` | `ipCamera.url` non-empty (both modes; decode no longer requires `videoFormat` — ADR-0039 amend 2026-06-21) |
| `desktop` | `desktop` non-null (native resolution — no format) |
| `mic` | `deviceId` non-empty + `audioFormat` non-null |

**2. Per-device** (`SourceConfig.CheckDeviceRunnability`, ADR-0044/[ADR-0058](adr/0058-audio-only-virtual-device.md)) — can a virtual device mount and composite (structural). Floor: **≥1 of {video, audio}** — both pools empty → `device.no-sources`. `videoSourceIds[]` 0..4 (0 valid iff `audioSourceIds[]` non-empty → audio-only mount; >4 → `videoSources.count=<n>`); each `videoSourceIds[i]` resolves into a video-kind pool source **and** is runnable; each `audioSourceIds[]` resolves into an audio-kind source **and** is runnable; the encoder element is present for **each carried lane** (video iff ≥1 video, audio iff ≥1 audio). The layout is not stored — it is derived from `videoSourceIds.Count` (ADR-0057 (e)), so there are no quadrant checks. If **anything** is violated → the `/devices/<name>` factory is NOT mounted (`view_source_unresolved` / `device_not_runnable`), the server stays in `idle` (the port is bound, but `DESCRIBE` on that mount returns 404). On `ConfigChanged` runnability is re-evaluated per device.

**Interim singular-readers** (preview MJPEG / levels endpoints): while these surfaces resolve a "primary" source via `SourceConfigPoolResolver.FirstVideoSource` / `FirstMicSource` (the first video / mic pool source) — `CheckVideoRunnability` / `CheckAudioRunnability` therefore check `sources[video]` / `sources[mic]` + `encoder.*.element`, and missing fields surface as `sources[video].deviceId` / `sources[mic].audioFormat` etc. (instead of the old `capture.video.*`). Video-runnability still branches by `kind` + `ipCamera.mode`:
- `kind=="ipcamera"` — required only `sources[video].ipCamera.url` (both modes); `decode` additionally `encoder.video.element` (re-encode), but **not** `videoFormat` (camera-native shape flows, resize in per-device composition — ADR-0039 amend 2026-06-21); `passthrough` — neither format nor encoder.
- `kind=="desktop"` ([ADR-0040](adr/0040-windows-screen-capture-element-and-addressing.md)) — `sources[video].desktop` (non-null) + `encoder.video.element` (NOT format — native resolution).
- `testMode.enabled` — synthetic source, only `encoder.video.element` is required (source device/format are ignored).

`POST /api/runtime/start` (Phase 1b W1b4) will perform an additional runtime-preflight — `encoder.element` is present in the current codec map and compatible with `preset` (`encoder_unavailable` / `encoder_preset_mismatch`), `sources[].deviceId` resolves in the hardware map (`capture_device_missing`). This is not save-time validation, but a check of runtime resource availability.

The first-run default is not-runnable until the auto-seeder (after detection) fills the slots or the operator does it manually via the Settings UI.

## Source pool / device list DTOs (Phase 10)

`sources[]` and `devices[]` are written full-document via `PUT /api/config` (ADR-0010 — there is no per-entity write endpoint). Two read-only projection endpoints return them in a UI-friendly form ([api.md §Sources & Devices](api.md#sources--devices)):

### `GET /api/sources` → `SourceListResponse`

The node-local pool in declaration order (C# `SourceListResponse`, TS `SourceListResponse`). A thin wrapper (not a bare array) — the JSON source-generator has a named top-level type, the contract can grow without a breaking shape change.

```json
{
  "sources": [
    { "id": "cam1", "name": "Logitech BRIO", "kind": "local-capture", "deviceId": "mf:video:0",
      "videoFormat": { "width": 1920, "height": 1080, "frameRate": "30/1", "pixelFormat": "NV12", "bitDepth": 8 } },
    { "id": "mic1", "name": "Microphone (Realtek)", "kind": "mic", "deviceId": "wasapi2:audio:in:0",
      "audioFormat": { "sampleRate": 48000, "channelCount": 2, "sampleFormat": "S16LE" } }
  ]
}
```

`sources[]` — an array of `PoolSource` (shape — §`sources[]` (PoolSource) above).

### `GET /api/devices` → `DeviceListResponse`

Configured devices + per-device **derived** fields that are not in the config: the RTSP mount path and the runtime runnability verdict (C# `DeviceListResponse` / `DeviceListEntry`, TS mirrors). Runnability is a runtime gate (ADR-0010 — not validated at save), so the UI gets it here rather than re-deriving it.

> **Receiver-proxy surface.** This same DTO crosses the Receiver under `GET /api/source/devices` (typed forward via `SourceApiProxyClient`; see [api.md §Source proxy](api.md#source-proxy)) — feeds the WebClient playback-device selector (the operator picks a device by **name**, sent as `RuntimeStartRequest.deviceName` to `runtime/start`; the mount is resolved live, not stored). The WebClient TS mirror (`DeviceListEntry`/`DeviceListResponse`/`ViewLayoutToken`) — in `clients/WebClient/src/api/contracts.ts`. Control-plane selection metadata (not media facts).

```json
{
  "devices": [
    {
      "device": {
        "name": "studio",
        "videoSourceIds": ["cam1"],
        "audioSourceIds": ["mic1"],
        "video": { "codec": "av1", "bitrateKbps": 6000, "frameRateFps": 30, "gopSeconds": 1.6 },
        "audio": { "codec": "opus", "bitrateKbps": 128, "sampleRate": 48000 },
        "output": { "width": 1920, "height": 1080 },
        "processing": null
      },
      "mountPath": "/devices/studio",
      "computedLayout": "1-up",
      "runnable": true,
      "missingFields": []
    }
  ]
}
```

| Field (`DeviceListEntry`) | Type | Description |
| --- | --- | --- |
| `device` | object | The device as stored in `SourceConfig.Devices` (`VirtualDevice` shape — §`devices[]` above). |
| `mountPath` | string | Derived RTSP mount path `/<prefix>/<name>/<suffix>` (default prefix `devices`, suffix omitted; [ADR-0044](adr/0044-multi-mount-rtsp-virtual-devices.md)/[ADR-0063](adr/0063-configurable-device-mount-prefix-suffix.md)); built by `VirtualDeviceMount.Build`, **never persisted**. |
| `computedLayout` | enum | Derived `ViewLayout` (`"1-up" \| "2-up" \| "2x2"`) from `videoSourceIds.Count` ([ADR-0057](adr/0057-split-source-pools-per-device-processing.md) (e)); **never persisted**. An audio-only device (0 video) → `"1-up"` placeholder (the field is always present). |
| `runnable` | bool | `true` when all referenced pool sources resolve and the device is runnable. |
| `missingFields` | array | Dotted reasons why it is not runnable (empty when `runnable`), the same semantics as `SubstreamRunnability.MissingFields` — e.g. `["video[1].sourceId=cam2","audio[mic9]"]`. Stable for a given config. |

### `GET /api/devices/{name}/levels` → `DeviceLevelsResponse`

W10.9 I3 ([ADR-0057](adr/0057-split-source-pools-per-device-processing.md) (d); C# `RizoCast.Contracts.Source.DeviceLevelsResponse`, TS `DeviceLevelsResponse`). **Replaced the per-source `LevelsResponse`** (removed together with `GET /api/capture/levels`; there is no more `sourceChannelCount` field — the length = `channels.length`). A snapshot of a virtual device's concatenated audio levels, measured **POST-processing** (after voice-anon / burst, before the encoder feed) — the bars reflect what the RTSP clients hear.

```json
{
  "generatedAt": "2026-06-11T10:00:00Z",
  "channels": [
    { "label": "ch1", "peak": -8.4, "rms": -18.1 },
    { "label": "ch2", "peak": -9.1, "rms": -19.0 }
  ]
}
```

| Field | Type | Description |
| --- | --- | --- |
| `generatedAt` | string \| null | The UTC ISO-8601 of the newest underlying `level` bus message; `null` when the device is idle (no live device pipeline — neither preview nor an RTSP client — or the 300 ms snapshot TTL expired). |
| `channels[]` | array | Per-channel reading in the device's track-concatenation order (add-order audio sources, sliced into ≤4-channel tracks, ADR-0043). **Empty = idle** (the endpoint stays 200 — passive read; runnability problems are 409 `device_not_runnable`). |
| `channels[].label` | string | A neutral `"ch1".."chN"` in concatenation order — device audio is an unpositioned concatenation (no speaker geometry, `audio.layout` removed — ADR-0057 (i)). |
| `channels[].peak` | number | Peak dBFS in the window (typically [-90, 0]; clipping ~0). |
| `channels[].rms` | number | RMS dBFS; always ≤ `peak`. |

## State feed DTOs (ADR-0065)

Used by `GET /api/state/ws` (the single admin state feed, [ADR-0065](adr/0065-single-state-websocket.md)).
All three are registered in `RizoCastJsonContext` for source-gen serialization (C# `RizoCast.Contracts.Source`).

### `StateSnapshot`

The payload of the `snapshot` field — a full slice of all admin state, atomically delivered on every (re)connect.
Each slice is the same DTO that the corresponding REST GET endpoint returns, which precludes divergence
between the WS snapshot and the REST response.

```json
{
  "config": { /* SourceConfig — GET /api/config */ },
  "sources": { /* SourceListResponse — GET /api/sources */ },
  "devices": { /* DeviceListResponse — GET /api/devices */ },
  "catalog": { /* CaptureCatalog — GET /api/capture/catalog */ },
  "monitors": { /* CaptureCatalogMonitors — GET /api/capture/monitors */ },
  "detection": { /* HardwareDetectionStatus — GET /api/capture/hardware-detection/status */ },
  "runtime": { /* RuntimeStatus — GET /api/runtime/status */ },
  "capture": { /* CaptureStatus — GET /api/capture/status */ }
}
```

All fields are `required` (non-nullable). The client replaces the entire read-store atomically when it receives a `snapshot`.

### `ConfigUpdate`

The payload of the `config` field — the raw config + two derived projections, always together, because both are derived
from a single `ConfigChanged` event.

```json
{
  "config": { /* SourceConfig */ },
  "sources": { /* SourceListResponse */ },
  "devices": { /* DeviceListResponse */ }
}
```

### `DeviceLevelsMessage`

The payload of the `levels` field — the levels of one device, streamed ~10 Hz per connection only while
that connection has an active `subscribe-levels` for the device.

```json
{
  "deviceName": "studio",
  "levels": { /* DeviceLevelsResponse — the same shape as GET /api/devices/{name}/levels */ }
}
```

The `DeviceLevelsResponse` shape — §[`GET /api/devices/{name}/levels`](#get-apidevicesnamelevels--devicelevelsresponse) above.

### Client → server messages

All incoming messages from the client on `/api/state/ws` have the same envelope `{ "type", "data" }`:

| `type` | `data` shape | Effect |
| --- | --- | --- |
| `subscribe-levels` | `{ "deviceName": "<name>" }` | Start the `levels` stream for the device on this connection (ref-counted: several mounts of the same name on the same tab are summed). |
| `unsubscribe-levels` | `{ "deviceName": "<name>" }` | Stop the stream (dec refcount; at 0 — the stream actually stops and `levels` for that device is no longer sent). |

Unknown `type`s are silently ignored (forward-compatible).

## Capture catalog DTO

`GET /api/capture/catalog` response:

```json
{
  "revision": 7,
  "generatedAt": "2026-05-13T10:24:11Z",
  "video": {
    "devices": [
      {
        "id": "mf:video:0",
        "kind": "mediaFoundation",
        "displayName": "Logitech BRIO",
        "discoveryFields": {
          "symbolicLink": "\\\\?\\usb#vid_046d&pid_085e#...",
          "friendlyName": "Logitech BRIO"
        },
        "formats": [
          { "width": 1920, "height": 1080, "frameRate": "30000/1001", "pixelFormat": "NV12", "bitDepth": 8 },
          { "width": 3840, "height": 2160, "frameRate": "30000/1001", "pixelFormat": "NV12", "bitDepth": 10 }
        ]
      }
    ]
  },
  "audio": {
    "devices": [
      {
        "id": "wasapi2:audio:in:0",
        "kind": "wasapi2",
        "displayName": "Microphone (Realtek)",
        "discoveryFields": { "endpointId": "{0.0.1.00000000}.{...}" },
        "formats": [
          { "sampleRate": 48000, "channelCount": 2, "sampleFormat": "S16LE" },
          { "sampleRate": 48000, "channelCount": 2, "sampleFormat": "S24LE" }
        ]
      }
    ]
  },
  "codecMap": {
    "video": {
      "av1": [
        { "element": "nvav1enc", "kind": "hardware", "vendor": "nvidia", "available": true, "profile": "main" },
        { "element": "rav1enc", "kind": "software", "vendor": null, "available": true, "profile": "main" }
      ],
      "h264": [
        { "element": "nvh264enc", "kind": "hardware", "vendor": "nvidia", "available": true, "profile": "high" },
        { "element": "x264enc", "kind": "software", "vendor": null, "available": true, "profile": "high" }
      ]
    },
    "audio": {
      "opus": [{ "element": "opusenc", "kind": "software", "available": true }],
      "aac":  [{ "element": "avenc_aac", "kind": "software", "available": true }]
    },
    "rtpPay": {
      "av1":  { "element": "rtpav1pay",  "available": true },
      "h264": { "element": "rtph264pay", "available": true },
      "opus": { "element": "rtpopuspay", "available": true },
      "aac":  { "element": "rtpmp4apay", "available": true }
    }
  }
}
```

The catalog `revision` is independent of the config revision; it changes only on `reprobe`/`rebuild`. `available: false` means the plugin/device is present, but the probe did not pass — details in `unavailableReason` (an optional string).

**`EncoderEntry` fields** (`codecMap.video.*` / `codecMap.audio.*`):
- `element` — the GStreamer element name (`"nvav1enc"`, `"x264enc"`, …); the operator selects it in the config.
- `kind` — closed enum `"hardware" | "software"` (classification in `CodecMapBuilder.ClassifyEncoder` by the factory name).
- `vendor` — an optional UI hint, only for hardware: `"nvidia"` (`nv*`), `"intel"` (`qsv*`), `"microsoft"` (`mf*`). Software elements → `null`. Never used for codec selection.
- `available` — `true` if the probe passed successfully.
- `profile` — optional, the profile from the probe (`"main"`, `"high"`, …); informational.
- `unavailableReason` — an optional string, only when `available: false`. Values: `plugin_missing`, `state_change_failed`, `link_failed`, `factory_create_failed`, `probe_exception:<Type>`, `probe_timeout`, and `probe_crashed` (the out-of-process probe-child died on this element — see [ADR-0048](adr/0048-subprocess-isolated-codec-probe.md), [hardware-detection.md §Encoder probe](hardware-detection.md#encoder-probe)).

`RtpPayEntry` is simpler (`element` / `available` / `unavailableReason` — without `kind`/`vendor`/`profile`): the payloader-set is fixed per codec, vendor variants are not enumerated.

**Device `kind` values:**
- Video: `"mediaFoundation" \| "directShow" \| "decklink"`.
- Audio: `"wasapi2" \| "asio" \| "decklink"`.

Closed enums. The ID prefix corresponds to the kind (`mf:`, `ds:`, `dlb:` for video; `wasapi2:`, `asio:`, `dlb:` for audio).

### Sort order + filtering

- **Devices within a bucket** (video, audio) are sorted alphabetically by `displayName` (`InvariantCultureIgnoreCase` for mixed Cyrillic + Latin, ordinal fallback for tie-break). The index in the ID (`mf:video:N`) corresponds to the sorted position per kind.
- **Audio `Audio/Sink` are excluded.** Only `Audio/Source` (capture endpoints) make it into the catalog. wasapi2 emits Speakers / Default Audio Render Device as `Audio/Sink`, and also a shadow `Audio/Source` with `wasapi2.device.loopback=TRUE` for loopback recording — both are filtered out (`/Sink` exclusion + `wasapi2.device.loopback` guard). `Stereo Mix (Realtek)` stays, because it is a legitimate `Audio/Source` from the Realtek driver.
- **The formats list within a device** is sorted **descending**:
  - Video: `(width × height, framerate, pixelFormat)` — largest first. The auto-seeder takes `formats[0]` as the initial selection.
  - Audio: `(sampleRate, channelCount, sampleFormat enum ordinal)` — highest first.

Sort policies — see the `GstDeviceEnumerator.cs` XML-doc on `CompareVideoFormatsDescending` / `CompareAudioFormatsDescending` / `EmitSortedPerKind`. Changing the sort order is a change to the [hardware-map schema](adr/0017-hardware-map-schema-versioning.md), requiring a bump of `HardwareMapSnapshot.CurrentSchema`.

### Desktop monitors DTO

`GET /api/capture/monitors` response (LIVE — **not** part of the catalog / hardware-map; ADR-0040). Lists the connected `Source/Monitor` devices of `d3d11screencapturedeviceprovider` for the visual monitor picker in the SourceAdminClient:

```json
{
  "devices": [
    {
      "index": 0,
      "displayName": "\\\\.\\DISPLAY6",
      "width": 2560,
      "height": 1440,
      "x": 0,
      "y": 0,
      "primary": true,
      "adapterDescription": "NVIDIA GeForce RTX 4070 Laptop GPU"
    }
  ]
}
```

**`DesktopMonitor` fields:**
- `index` — zero-based enumeration index = the `d3d11screencapturesrc` monitor-index (the order of `Source/Monitor` devices); what `sources[desktop].desktop.monitorIndex` stores (a desktop-kind pool source).
- `displayName` — the OS display name (`\\.\DISPLAY6`); falls back to the `device.name` property → `Monitor N`.
- `width` / `height` — the native pixel size from device caps (NOT from coordinates — those may be DPI-scaled).
- `x` / `y` — the virtual-desktop position (`display.coordinates.left` / `top`, native px) for the spatial layout in the picker.
- `primary` — `true` for the primary monitor (`device.primary`).
- `adapterDescription` — the GPU adapter (`device.adapter.description`); an empty string if absent.

A live endpoint: it re-enumerates on every request (the connected-display set is volatile — hotplug, resolution change), so it is NOT cached in `HardwareMapSnapshot`. Best-effort: an error / missing provider → `500` with `{ "devices": [] }`.

## Hardware map persistence shape (`data/hardware-map.json`)

`HardwareMapSnapshot` (see [ADR-0017](adr/0017-hardware-map-schema-versioning.md)) — the persistence form of the catalog, without the runtime-only `revision`.

```json
{
  "schema": 2,
  "generatedAt": "2026-05-15T07:00:00.000+00:00",
  "video": { "devices": [...] },
  "audio": { "devices": [...] },
  "codecMap": { ... }
}
```

`schema` (a required int) — bumped when `GstDeviceEnumerator` changes the shape such that old files become misleading (a new ID prefix, a change in sort order, a new device filter). A mismatch with `HardwareMapSnapshot.CurrentSchema` on load → the file is deleted + a full detection rerun. See [hardware-detection.md](hardware-detection.md) §Persistence + invalidation policy.

Current version: `2` (post-Sink-filter, descending format sort).

## Runtime status DTO

`GET /api/runtime/status` response:

```json
{
  "state": "running",
  "since": "2026-05-13T10:30:45Z",
  "pipelineStep": "rtsp-output",
  "lastError": null,
  "encoder": {
    "preset": "av1-opus",
    "video": "nvav1enc",
    "audio": "opusenc"
  },
  "rtsp": {
    "url": "rtsp://127.0.0.1:8554/devices/studio",
    "clients": 1
  },
  "hardware": {
    "detection": "idle",
    "lastDetectionAt": "2026-05-13T10:00:00Z"
  }
}
```

States — see [runtime-states.md](runtime-states.md). `lastError`, when not `null`:

```json
{
  "code": "encoder_unavailable",
  "message": "encoder element 'nvav1enc' not in current codec map",
  "occurredAt": "2026-05-13T10:30:50Z",
  "pipelineStep": "validate-config"
}
```

## Output status DTO

> **Phase 1b.** The DTO below describes the response shape once the RTSP server lifecycle comes up. In Phase 1a `GET /api/outputs/status` is not wired (404), and the type in `RizoCast.Contracts` is not created yet — it appears in one pair with the RTSP-server part of Phase 1b.

`GET /api/outputs/status` response:

```json
{
  "rtsp": {
    "enabled": true,
    "url": "rtsp://127.0.0.1:8554/devices/studio",
    "clientCount": 1,
    "uptimeSeconds": 134
  }
}
```

# Contracts — Receiver slice (Phase 2 W2.1+)

Receiver-side DTOs live in `RizoCast.Contracts/Receiver/`. JSON serialization goes through `RizoCastJsonContext` (source-gen, camelCase, `UseStringEnumConverter`). The same rules as Source's: full-document writes on `PUT /api/config`, no save-time validation per [ADR-0010](adr/0010-no-config-validation-trust-operator.md), structural deserialization is the only load-time guard.

## `receiver.config.json`

The bootstrap shape, written first-run if there is no file. `dash.enabled=true` by default (one runnable branch out-of-box); `recording.enabled=false`. The operator changes it via the WebClient Settings page (W2.5).

```json
{
  "listener": {
    "bindAddress": "127.0.0.1",
    "port": 5080
  },
  "auth": {
    "mode": "disabled"
  },
  "tls": null,
  "source": {
    "host": "127.0.0.1",
    "apiPort": 5444,
    "rtspPort": 8554,
    "credentials": {
      "mode": "anonymous",
      "username": null,
      "password": null
    }
  },
  "recording": {
    "enabled": false,
    "root": "recordings",
    "container": "matroska"
  },
  "dash": {
    "enabled": true,
    "root": "dash",
    "segmentDurationMs": 1600,
    "liveDelayMs": 3200,
    "chunkMode": 1,
    "timeShiftBufferDepthSeconds": 86400
  }
}
```

### Field rules — Receiver

| Field | Type | Description |
| --- | --- | --- |
| `listener.bindAddress` | string | IPv4/IPv6 literal. Default `127.0.0.1`. Public bind is not supported in Phase 2. |
| `listener.port` | int | 1..65535. Default `5080` (Source occupies 5444). |
| `auth.mode` | enum | Only `"disabled"` valid in Phase 2 (mirrors the Source invariant). |
| `tls` | object \| null | `null` (default) = plaintext HTTP/WS. Non-null = `TlsConfig` ⇒ HTTPS-only + WSS with an operator-provisioned cert ([ADR-0037](adr/0037-tls-for-http-ws-rtsp-surfaces.md)). Same shape as Source's `tls` (the Receiver has no RTSP server, so the cert covers Kestrel only): `{ "certKind": "pfx" \| "pem", "certificatePath": string, "keyPath": string \| null, "password": string \| null }`. `password` is the PFX password, redacted to `***` in logs. Not validated at save (ADR-0010). |
| `source.host` | string | Source host / bind address (e.g. `127.0.0.1`). **Scheme NOT stored** — derived at runtime from the unified secure-mode flag (`tls != null` ⇒ `https`/`rtsps`; else `http`/`rtsp`), [ADR-0055](adr/0055-unified-secure-mode-receiver-toggle-and-sourcelink-redesign.md). The Receiver builds the effective API URL `{http\|https}://{host}:{apiPort}` and forwards via `SourceApiProxyClient` under `/api/source/*`. **Hot-reload:** the `HttpClient` factory re-resolves the BaseAddress from the current config on every request, so an operator PUT changing host/port takes effect on the next proxy call without a host restart. |
| `source.apiPort` | int | Source HTTP/HTTPS API port. Default `5444`. **Scheme NOT stored** — see `source.host` (secure-mode derived, ADR-0055). |
| `source.rtspPort` | int | Source RTSP/RTSPS port. Default `8554`. The Receiver builds the effective RTSP URL `{rtsp\|rtsps}://{host}:{rtspPort}/devices/<name>` for `RizoCast.MediaCore.Receiver.Ingest.RtspIngestPipeline`. **Scheme NOT stored** — secure-mode derived (ADR-0055). |
| _(no `source.credentials` field)_ | — | **RTSP credentials are NOT stored on the Receiver** ([ADR-0071](adr/0071-rtsp-basic-auth.md)). When the upstream Source has `rtsp.credentials.mode == "basic"`, the Receiver resolves the pair **live from Source `GET /api/config`** at connect (the same control-plane round trip that resolves the mount, [ADR-0044](adr/0044-multi-mount-rtsp-virtual-devices.md)) and forwards it by setting `rtspsrc` `user-id`/`user-pw` as **element properties** (never embedded in the ingest URL → never logged). The credentials are never persisted on the Receiver and never returned through the browser-facing device-list proxy. `SourceLinkConfig.Credentials` was **removed** (greenfield, no compatibility shim). |
| `recording.enabled` | bool | When `true`, the recording branch participates in `runtime/start`. Independent from `dash.enabled`; the runtime preflight rejects `no_usable_branch` if both are false. |
| `recording.root` | string | Relative path under `wwwroot/`. Files: `<root>/recording-<UTC>.<ext>`. Existence verified at preflight (`recording_root_missing`). |
| `recording.container` | enum | Closed set `"matroska" \| "mp4-fragmented"`. Default `matroska` per phase-2-plan §OQ4 (crash-resilience without finalize). |
| `dash.enabled` | bool | When `true`, the LL-DASH branch participates. Symmetric to `recording.enabled`. |
| `dash.root` | string | Relative path under `wwwroot/`. Per-session subfolders are created automatically: `<root>/<sessionId>/...` per [ADR-0030](adr/0030-dash-per-session-sharded-storage.md). MPD: `<root>/<sessionId>/manifest.mpd`. Init: `<root>/<sessionId>/<rep>/init.mp4`. Media segments sharded: `<root>/<sessionId>/<bucket:D4>/<rep>/<N>.m4s` (bucket = `floor(N/1000)`). Existence verified at preflight (`dash_root_missing`). |
| `dash.segmentDurationMs` | int | Target CMAF segment duration (ms). **`1600` default** per [ADR-0029](adr/0029-ll-dash-setpoint-tuning.md) sample-grid alignment revision (supersedes the prior `1000`/`2000` defaults). Chosen so that AAC LC @ 48 kHz fits in 75 whole 1024-sample frames per segment, and common video fps {15, 25, 30, 50, 60} give an integer number of video frames per segment. **GOP coupling unified across presets:** both families (H.264 + AV1) use a 1.6 s GOP — a manual operator action on preset change is no longer required. Non-aligning values (e.g. `8000 Hz` audio or `24 fps` video) are saved, but trigger the SourceAdminClient attention badge + the `MpdWriter` drift detector warning; recording stays synchronous. |
| `dash.liveDelayMs` | int | LL-DASH live-edge target latency (ms). **`3200` default** (3.2 s = 2× `segmentDurationMs`, two-segment live-edge margin). **Consumed CLIENT-SIDE only (2026-06-21):** the WebClient reads it via `GET /api/config` and pins dash.js `streaming.delay.liveDelay` directly (`PlaybackPage`/`AudioMixer` `buildDashSettings`). The MPD **no longer** emits `suggestedPresentationDelay`/`ServiceDescription/Latency` — our classic-live MPD (no `availabilityTimeOffset`, [ADR-0062](adr/0062-chunk-mode-1-default-and-classic-live-mpd.md)) means dash.js never enters low-latency mode and ignored those hints (DASH-IF LL docs require ATO; dash.js #3649; explicit `liveDelay` wins by spec). Optional field — pre-existing configs without it default to `3200`. **Raise** (e.g. `3500`–`4000`) for high-jitter passthrough needing more buffer margin. Not validated at save (ADR-0010). |
| `dash.chunkMode` | int | cmafmux chunk-mode (`0`=none / `1`=duration / `2`=keyframe), **default `1`** (flipped from `2` 2026-06-18, [ADR-0062](adr/0062-chunk-mode-1-default-and-classic-live-mpd.md) amends 0025/0029). Optional — field-less configs inherit `1`. `1` = true-LL sub-fragment chunks streamed live (fixes the H.264 per-segment video freeze that mode=2 caused out-of-box — LL-DASH rework FINDINGS); `2` = one monolithic video moof per segment (served whole after finalize; per-segment buffer starvation → visible H.264 stutter). Passthrough untested — set `2` for a passthrough Receiver if it regresses. Not validated at save (ADR-0010). |
| `dash.timeShiftBufferDepthSeconds` | int | How many seconds of segments are kept available in the MPD timeline. `86400` (24 h) default per operator request 2026-05-19. Also used in the MPD `minimumUpdatePeriod` per the 2026-05-20 revision (the MPD body is stable after the AST latch → a long MUP eliminates redundant manifest refetches). With 1.6 s segments + 86400 s retention ≈ 54,000 files per rep per session, scattered across ≈54 bucket folders (≤1000 each) per ADR-0030 — NTFS-comfortable. |

**No stored RTSP mount or credentials.** `SourceLinkConfig` (`source.*`) carries **only** host / apiPort / rtspPort — there is no `mountPoint` field and no `credentials` field. The Receiver no longer persists which mount to ingest nor any RTSP credentials; the device is chosen per start via `RuntimeStartRequest.deviceName` (below) and the `/devices/<name>` mount **and** the RTSP credentials are resolved live from Source at connect (`GET /api/devices` for the mount, `GET /api/config` for `rtsp.credentials`) — control plane, server-side; [ADR-0044](adr/0044-multi-mount-rtsp-virtual-devices.md) / [ADR-0071](adr/0071-rtsp-basic-auth.md).

## `RuntimeStartRequest` (wire)

The request body of `POST /api/runtime/start` (and `/restart`). Lives in `RizoCast.Contracts/Receiver/`.

```json
{ "deviceName": "<virtual device name>" }
```

| Field | Type | Description |
| --- | --- | --- |
| `deviceName` | string | Required, non-blank. The configured Source virtual-device name to play. The orchestrator fetches `GET /api/devices` from Source, maps the name → its `/devices/<name>` RTSP mount ([ADR-0044](adr/0044-multi-mount-rtsp-virtual-devices.md)), and ingests it — never stored. Missing/blank → **400 `device_name_required`**; no match → **404 `device_not_found`**; matched-but-not-runnable → **409 `device_not_runnable`** (see [error-catalog.md §Receiver](error-catalog.md)). |

## `ReceiverRuntimeStatus` (wire)

Returned via `GET /api/runtime/status` and broadcast via `/api/runtime/status/ws` (envelope `{type:"receiver-runtime-status", data:<ReceiverRuntimeStatus>}`). Example at `idle`:

```json
{
  "state": "idle",
  "since": "2026-05-18T07:44:28.5408682+00:00",
  "pipelineStep": null,
  "lastError": null,
  "mediaFacts": null,
  "recording": {
    "enabled": false,
    "state": "idle",
    "activePath": null,
    "since": null
  },
  "dash": {
    "enabled": true,
    "state": "idle",
    "manifestPath": null,
    "lastSegmentAt": null
  },
  "sourceLink": {
    "reachable": false,
    "lastReachableAt": null,
    "apiBaseUrl": "http://127.0.0.1:5444"
  }
}
```

`state` — closed enum `"idle" | "starting" | "running" | "stopping" | "failed"` (mirrors Source's). `pipelineStep` — closed enum, ordered: `"validate-config" → "connect-source" → "start-source-runtime" → "rtsp-discover" → "derive-media-facts" → "start-branches" → "verify-branches" → "running" → "stop-branches" → "teardown-rtsp"` (see runtime-states.md §Receiver). `mediaFacts` is populated from the `derive-media-facts` step onwards (RTSP `DESCRIBE` derived per ADR-0003 + CLAUDE.md §Control vs media plane). `recording.state` / `dash.state` — closed enum `"idle" | "running" | "failed"`. `sourceLink.reachable` flips true after the first successful proxy call.

## `RecordingFileInfo` (wire)

The per-row payload of `GET /api/recordings` (the full response — `RecordingFileInfo[]`). The endpoint landed in W2.4. Built by enumerating `wwwroot/<recording.root>/`; the filesystem is the source of truth.

```json
{
  "name": "recording-2026-05-18T10-00-00Z.mkv",
  "relativePath": "recordings/recording-2026-05-18T10-00-00Z.mkv",
  "sizeBytes": 12345678,
  "createdAt": "2026-05-18T10:00:00Z",
  "finalizedAt": null
}
```

`finalizedAt: null` = an active recording (still open by the branch); the UI renders it distinctly.

## `DashStatusResponse` (wire)

Returned via `GET /api/dash/status`. A flat projection of `ReceiverRuntimeStatus.Dash` for the browser playback page — a separate endpoint, so the WebClient can poll at a higher frequency without a bundle of the full runtime status. Landed in W2.4 D4.

```json
{
  "enabled": true,
  "state": "running",
  "manifestPath": "dash/runtime-2026-05-23-18-47-00/manifest.mpd",
  "lastSegmentAt": "2026-05-23T18:48:01.000Z"
}
```

`state` — closed enum `"idle" | "running" | "failed"` mirroring `ReceiverBranchStateValue`. `manifestPath` — wwwroot-relative (no leading slash) and includes the session ID per [ADR-0030](adr/0030-dash-per-session-sharded-storage.md); `null` when state ≠ `running`. `lastSegmentAt` is `null` until the first CMAF fragment lands.

## `LiveSnapshot` (wire)

A single-shot bootstrap snapshot for the WebClient (`GET /api/live`). Combines DASH availability + recording status — avoids parallel calls on page load. Landed in W2.4 D4. The audio shape is deliberately absent: the WebClient derives tracks/channels from the DASH MPD AdaptationSets via dash.js (`getTracksFor('audio')` + `AudioChannelConfiguration` Table 68 index), per ADR-0057 (i) / ADR-0043 — media facts only from the media plane.

```json
{
  "dash":      { "mpd": "/dash/runtime-2026-05-23-18-47-00/manifest.mpd", "available": true },
  "recording": { "enabled": true, "currentFile": "recordings/recording-2026-05-18T16-34-13Z.mkv" }
}
```

`dash.mpd` — a leading-slash URL path for `dash.js` (or `null` when the DASH branch is not running). `recording.currentFile` — a wwwroot-relative path or `null`.

## See also

- [api.md](api.md) — which endpoints return these DTOs (Receiver section).
- [error-catalog.md](error-catalog.md) — the full list of error codes (Receiver slice).
- [hardware-detection.md](hardware-detection.md) — how the catalog and codec map are formed.
- [runtime-states.md](runtime-states.md) — the allowed values of `state` and `pipelineStep`.
