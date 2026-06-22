# Source pool split + per-device processing — design spec

**Date:** 2026-06-10
**Status:** Draft — awaiting operator ratification
**Context:** Post-W10.6 rework of the Phase 10 source-pool model (before F2 gate ratification). Operator-requested restructuring of `sources[]`, test mode, and processing placement.

## Goals

1. Split the single `sources[]` pool into separate **video** and **audio** pools.
2. Replace the global `testMode` with **test sources as first-class pool kinds** (`test-video`, `test-audio`), each with its own profile; multiple test sources allowed; freely mixable with real sources inside one virtual device.
3. Move **all processing** (face blur, voice anonymization, instrumentation overlay/burst) from global producer settings into **per-virtual-device parameters**, applied at the device output (post-composition, pre-encode).
4. Simplify the `admin/sources` page: remove the "Capture mode", "Video processing", "Audio processing", and "Test-Mode Profile" blocks.
5. Sources are identified by hardware, not by hand: auto-generated internal ids, names from the hardware map, no duplicate hardware in the pool, first-run pool seeding from the first hardware-detection pass.
6. Simplify `VirtualDevice`: computed layout (no `layout` field), ordered `videoSourceIds[]` instead of `cells[]`, independent per-device video/audio codec settings (codec + bitrate + fps + GOP for video; codec + bitrate for audio).
7. Preview/levels become **device-scoped**: they show the composited, processed result.

Greenfield rules apply: the old contract shapes are deleted outright — no migration, no compat aliases (per CLAUDE.md "Никакого backward-compatibility кода").

## 1. Contract: `SourceConfig`

**Removed from `SourceConfig`:** `sources[]` (`PoolSource`), `testMode` (`TestModeConfig`), `confidentiality` (global), `audioPrivacy` (global), `instrumentation` (global).

**Added:**

```jsonc
{
  "videoSources": [
    { "id": "vs-3f2a", "name": "Logitech C920",  "kind": "local-capture", "deviceId": "mf:video:0", "videoFormat": { /* as today */ } },
    { "id": "vs-9c1d", "name": "Monitor 1 (2560x1440, primary)", "kind": "desktop", "desktop": { "monitorIndex": 0, "frameRate": "30/1", "showCursor": true } },
    { "id": "vs-77ab", "name": "cam.example.com/stream1", "kind": "ipcamera", "ipCamera": { /* as today */ } },
    { "id": "vs-t001", "name": "Test video 1", "kind": "test-video", "testVideo": { "video": { "width": 1280, "height": 720, "frameRate": "30/1" } } }
  ],
  "audioSources": [
    { "id": "as-51e0", "name": "Headset Microphone", "kind": "mic", "deviceId": "wasapi2:audio:in:2", "audioFormat": { /* as today */ } },
    { "id": "as-t001", "name": "Test audio 1", "kind": "test-audio", "testAudio": { "channelCount": 2 } }
  ]
}
```

- Two distinct record types replace `PoolSource`: `VideoPoolSource` (kind ∈ `local-capture | ipcamera | desktop | test-video`) and `AudioPoolSource` (kind ∈ `mic | test-audio`). `SourceKind` is split into `VideoSourceKind` / `AudioSourceKind` (closed enums).
- **`id`** — internal stable reference (devices point at sources by id; test sources have no deviceId, ipcamera is keyed by a long URL). Auto-generated short slug on add; **never shown in or editable from the UI**. Unique within its own pool.
- **`name`** — never typed by the operator. Resolved from the hardware map at add time:
  - `local-capture` / `mic` → display name from device enumeration (`/api/capture/catalog`);
  - `desktop` → monitor name from `/api/capture/monitors` (visual picker, as in Phase 9);
  - `ipcamera` → derived from the URL (`host[:port]/path`) — the only kind where the operator types an address, but not a name;
  - `test-video` / `test-audio` → auto `Test video N` / `Test audio N`.
- **Duplicate hardware forbidden** (UI-enforced, per ADR-0010 the server does not validate): the same `deviceId` / `monitorIndex` / normalized RTSP URL cannot be added twice. The add-picker only offers hardware not already in the pool. Test sources are exempt — any number may exist.
- **Test sources:**
  - `test-video` carries its own profile (`testVideo.video`: width/height/frameRate). UI: the existing presets-only test-profile dropdown (`testProfiles.ts`), video part only.
  - `test-audio` carries `testAudio.channelCount`; synthesized at the working rate, exactly like today's test-mode audio.
  - Both are always runnable (no hardware required). Pipelines: `videotestsrc` / `audiotestsrc` producers, **clean pattern** — no native overlay/burst (diagnostics now come from device-level instrumentation; the old test-mode-native overlay/burst behavior is deleted).
- **Editable capture profiles:** `local-capture` keeps its editable Video profile (format chosen from device capabilities); `mic` gets an editable **Audio profile** (sampleRate/channelCount/format chosen from the device's capability list). Seeding picks the device default; the operator may change it later.
- **Runnability per source:** unchanged rules for real kinds (`deviceId`+format for local/mic; `ipCamera.url` for ipcamera; `desktop` for desktop); test kinds always runnable.

### First-run pool seeding

When the config file does not exist (current `SourceConfigDefaults.FirstRun` path), the pool is seeded **once**, after the **first hardware-map build** completes: every enumerated camera → `videoSources` entry (`local-capture`, default/best format from capabilities), every enumerated microphone → `audioSources` entry (`mic`, device default format). Desktop / ipcamera / test sources are never seeded. On subsequent starts the pool is **not** re-synced with hardware; missing hardware simply renders the source not-runnable (visible in the UI).

## 2. Contract: `VirtualDevice`

```jsonc
{
  "name": "main",                                   // RTSP mount segment /devices/<name>, as today
  "videoSourceIds": [ "vs-3f2a", "vs-t001", "vs-9c1d" ],  // ordered; replaces cells[] + layout
  "audioSourceIds":  [ "as-51e0", "as-t001" ],            // renamed from audioMicSourceIds (now includes test-audio)
  "video": {
    "codec": "h264",            // closed enum: av1 | h264
    "bitrateKbps": 4000,
    "frameRateFps": 30,         // integer; UI presets 15/24/25/30/50/60; pipeline builds the num/1 fraction internally
    "gopSeconds": 1.6           // device encoder keyframe interval; default 1.6 per ADR-0029 DASH alignment
  },
  "audio": {
    "codec": "aac",             // closed enum: opus | aac
    "bitrateKbps": 128
  },
  "output": { "width": 1920, "height": 1080 },      // canvas size only; codec/bitrate/fps moved out
  "processing": {                                   // all optional; null/absent = off
    "confidentiality":  { /* shape of today's ConfidentialityConfig */ },
    "audioPrivacy":     { /* shape of today's AudioPrivacyConfig */ },
    "instrumentation":  { "overlay": { "enabled": false }, "burst": { "enabled": false, "intervalSec": 10 } }
  }
}
```

- **`layout` removed** — computed from `videoSourceIds.Count`: 1 → 1-up, 2 → 2-up, 3–4 → 2x2 (with 3, the fourth quadrant stays empty/black). Quadrant = position in the list. The computed layout is surfaced read-only in the UI and in `GET /api/devices`.
- **`cells[]` → `videoSourceIds[]`** — the device's video sources, plain ordered list; the `DeviceCell`/`quadrant` structure is deleted.
- **Independent codecs** — `video.codec` ∈ {av1, h264}, `audio.codec` ∈ {opus, aac}, any combination valid (h264+opus, av1+aac allowed; RTSP carries them fine). The per-device `EncoderPreset` coupling is deleted. The node-global `encoder.*.element` selection (which GStreamer element implements each codec, from the codec map) stays global.
- **`video.frameRateFps`** — integer fps pinned on the device compositor. Fractional NTSC rates are not supported (closed preset list in UI; contract accepts any positive int per ADR-0010).
- **`video.gopSeconds`** — per-device encoder GOP. Default 1.6 (ADR-0029 segment-cadence alignment); the UI hints that deviating from 1.6 s affects LL-DASH latency on the Receiver if this mount feeds it.

### Per-device runnability

Structural checks updated: `videoSourceIds` must be 1..4, each id must resolve in `videoSources` (else `view_source_unresolved`) and be runnable; each `audioSourceIds` entry must resolve in `audioSources` and be runnable. Duplicate-quadrant checks disappear (order defines quadrants). Missing-field tokens updated accordingly.

## 3. Processing at the device output

The three existing managed bridges are reused as-is (same DSP/CV mechanics, same configs — ADR-0035 face blur, ADR-0036 voice anonymizer, ADR-0056 burst mix); only the **insertion point** changes: from the producer's pre-tee head to the **device composition pipeline**.

- **Video order:** `compositor → face-blur bridge → overlay (timeoverlay/clockoverlay) → device encoder`. Blur runs once per device on the composited canvas; overlay is applied after blur so timestamps are never blurred.
- **Audio order:** `concatenated device audio → voice-anonymizer bridge → burst-mix bridge → device encoder`.
- **Consequences (explicit invariant changes):**
  - The "face blur unavailable for desktop sources" restriction is **lifted** — blur cost is bounded by the device output canvas, not native monitor resolution.
  - The "burst/overlay only when not test mode" gating is **deleted** — instrumentation applies per device regardless of source kinds; test sources emit clean patterns.
  - The "blur skipped in test mode" / "voice-anon applies even in test mode" special cases are **deleted** — processing is source-kind-agnostic.
  - One source can simultaneously feed a blurred device and an unblurred device. **Privacy is a property of the device output, not of the source.**
  - ADR-0035/0036 statements "levels/preview reflect the anonymized signal" are re-anchored to the device: device preview/levels reflect the processed device output (see §5).

## 4. API

- `GET /api/sources` → `{ "videoSources": [...], "audioSources": [...] }` (single endpoint, two collections; `SourceListResponse` reshaped).
- `GET /api/devices` → same envelope as today (`DeviceListEntry`: device + mountPath + runnable + missingFields), plus the **computed layout** for display; runnability tokens follow the new rules.
- **New device-scoped endpoints (replace per-source/global preview & levels):**
  - `GET /api/devices/<name>/preview` — MJPEG of the composited, processed device output (post-blur/overlay, pre-encode). Gate: device runnable, else 409 `device_not_runnable`.
  - `GET /api/devices/<name>/levels` — levels of the device's concatenated audio (bar count = sum of channel counts of its audio sources), measured **after** voice-anon/burst. Same gate.
  - The old global `/capture/preview` and `/capture/levels` are deleted.
- Config writes remain full-document `PUT /api/config` (ADR-0010, no validation, runtime-state gate unchanged).

## 5. Admin UI

**`admin/sources`:**
- Two blocks: **Video sources** and **Audio sources**, each a list + Add.
- Add flow: picker offering only hardware not yet in the pool (cameras / monitors via the visual monitor picker / mics), plus "IP camera…" (URL input) and "Test video/audio source" entries. Names auto-filled from the hardware map; no name/id inputs.
- Per-source editor: kind-aware. `local-capture` → Video profile picker; `mic` → Audio profile picker (from device capabilities); `ipcamera` → URL + mode (passthrough/decode) as today; `desktop` → monitor picker + fps + cursor; `test-video` → test-profile preset dropdown (video presets from `testProfiles.ts`); `test-audio` → channel count.
- **Removed blocks:** Capture mode (global test-mode toggle), Video processing, Audio processing, Test-Mode Profile — the entire `SourceProcessingSection` leaves this page.
- No per-source preview anywhere; identification is by hardware-map names.

**`admin/devices`:**
- DeviceEditor gains a **Processing** section: blur preset (off/low/normal/max), voice preset (off/low/normal/max), overlay toggle, burst toggle + interval — reusing `privacyPresets.ts` (voice α scaling now resolved against the working rate of the device audio path).
- Video source picker offers `videoSources` only (ordered list, order = quadrant); audio multi-select offers `audioSources` (mics + test-audio), order = channel order.
- Computed layout shown read-only; fps preset dropdown (15/24/25/30/50/60); GOP field with the 1.6 s LL-DASH hint; separate video/audio codec dropdowns.
- Device preview (composited MJPEG) and device levels live here.

## 6. Backend impact (summary)

- `RizoCast.Contracts`: `PoolSource` → `VideoPoolSource`/`AudioPoolSource`; `VirtualDevice` reshape; `TestModeConfig` deleted; runnability extensions rewritten; `SourcePoolApi` DTOs reshaped.
- `SourcePoolRegistry`: resolves against two pools (`ResolveVideo`/`ResolveAudio`).
- Producer layer: per-source producers gain `test-video`/`test-audio` producer kinds (testsrc bins, clean pattern); global test-mode branching deleted; pre-tee blur/voice-anon/burst insertion removed from producers.
- Device composition pipeline: gains post-compositor blur+overlay and pre-encode voice-anon+burst bridge insertion; per-device encoder built from `video`/`audio` codec settings (element from the global codec map); compositor pins `frameRateFps` and canvas size; quadrant geometry derived from list order.
- First-run seeding: hook after the first hardware-detection pass when config was just created with defaults.
- `DeviceEndpoints`: new preview/levels endpoints; updated DTOs.

## 7. Docs / ADR

One PR-set, per the doc-maintenance protocol:
- **New ADR** (next gapless number): "Split source pools, test sources as pool kinds, per-device processing" — records the application-point change for ADR-0035/0036/0056, deletion of global test mode, lifting of the desktop-blur restriction, computed layout, independent per-device codecs.
- `docs/contracts.md`, `docs/api.md` — reshaped `videoSources[]`/`audioSources[]`/`VirtualDevice` + endpoint changes.
- `CLAUDE.md` invariants — test-mode paragraph rewritten; face-blur/voice-anon/burst invariants re-anchored to device output; desktop-blur restriction removed.
- `docs/master-tracker.md` + `docs/phases/phase-10.md` — new Phase 10 wave (rework happens before F2 gate ratification).
- `docs/ux/source-admin.md` — sources/devices page changes.

## Out of scope

- Receiver-side changes (it consumes device RTSP mounts as before).
- Auth, TLS, recording/DASH mechanics.
- Re-sync of the pool with hardware after first run (manual add/remove only).
- Fractional (NTSC) frame rates.
