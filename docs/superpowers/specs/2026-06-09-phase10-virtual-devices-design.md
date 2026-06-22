# Phase 10 design — Virtual Devices (multi-source composition + per-device RTSP)

> Operator-ratified design spec (brainstorming gate, 2026-06-09). Supersedes the 2026-05-30 "Views" model in `docs/phases/phase-10.md`/`-plan.md`. Feeds `rizocast-phase-planning` → detailed plan. Status authority: `docs/master-tracker.md`.

## Problem / requirement

Introduce **virtual devices**: named, operator-defined composite sources, each exposed as an independent RTSP endpoint. A device has one composed video track (1–4 physical sources in a grid) and one-or-more audio tracks (channels concatenated from physical mics). Physical sources are a reusable pool — the same hardware feeds multiple devices with a single hardware open.

Operator-confirmed requirements:

- **Source pool** `sources[]` defined in config **before** devices; addressable by stable id; reused across devices (one hardware open). Video kinds: local-capture / ipcamera / desktop (reuse `SourceType`, ADR-0038/0040). Audio kind: physical mic.
- **≤8 virtual devices.** Each = independent RTSP endpoint `rtsp://<host>:8554/devices/<name>`.
- **Video track (one per device):** fixed grid preset (`1-up` / `2-up` / `2x2` / `4-up`) composing 1–4 sources; operator assigns which source → which quadrant; **per-device output preset** = width×height + fps + video codec + video bitrate; real sources are **resized** to their quadrant + output preset; mixed input fps allowed (device has its own output fps).
- **Audio tracks (one or more per device):** built by **adding real mics**; **each track is always `1×Channels`**; >8 channels achieved by **adding more tracks**; target **≤4 channels/track** (avoid the encoder's LFE-channel filtering); **NO layout selection, NO cyclic-fill/padding** (e.g. 4 stereo mics = 8 channels → 2 tracks × 4 channels); per-device audio codec + audio bitrate.
- **Hardware reuse:** same physical source in multiple devices → opened once (refcount).
- **Failure model:** if the hardware backing a source fails, **all devices using that source stop and their RTSP consumers are kicked** (devices not using it are unaffected). A device edit/delete recycles **only** that device.

## Architecture

Topology decision (operator-ratified): **in-process raw fan-out** — each physical source is brought to raw frames **once per source** (capture + decode **only where the source is compressed**: IP-camera H.264/AV1 → decode; desktop → GPU→CPU download, no codec decode; USB/local → decode only if the device emits MJPEG/H.264, else raw passthrough; mic → PCM, no decode). The raw frames are then shared in-process (zero-copy, by ref) to every device that uses the source. Chosen over per-source localhost-RTSP, which would re-decode the encoded stream **per device** (a source in 4 devices = 4× decode). **Encode stays per-device** — each device encodes its own composite once with its own output preset/codec/bitrate (unavoidable). So: **capture-to-raw once per source; encode once per device**.

### 1. Config model (greenfield — replaces singular `capture`)

- **`sources[]`** (top-level pool). Each entry: `{ id, name, kind, <addressing per kind>, captureFormat }`.
  - Video: `kind` ∈ video `SourceType`; addressing reuses existing `deviceId` (local-capture) / `IpCameraConfig` (ipcamera) / `DesktopCaptureConfig` (desktop).
  - Audio (mic): `kind=mic`; addressing = audio `deviceId`; `captureFormat` (rate/channels, ADR-0053 native + working-rate).
- **`devices[]`** (≤8). Each: `{ name (mount = `/devices/<name>`, validated `^[a-zA-Z0-9_-]{1,32}$`), video: { layout, cells: [{ sourceId, quadrant }] (1–4, distinct quadrants within the layout), output: { width, height, fps, codec, videoBitrateKbps } }, audio: { mics: [sourceId…], codec, audioBitrateKbps } }`.
- The current singular `capture.video`/`capture.audio` is **removed** (greenfield; no migration). `cfg.Rtsp.MountPoint` single-mount semantics removed — RTSP serves `/devices/*`.
- Not validated at save (ADR-0010); **per-device runnability** is the runtime gate: every referenced `sourceId` resolves in the pool **and** its substream is runnable, distinct quadrants, 1–4 video cells, ≥0 mics. Unresolved → `view_source_unresolved` (loud, not silent).

### 2. Capture layer — multi-source (ADR-0042)

Each pool source builds its own capture→raw chain (reuse `CaptureSourceFactory` per kind: local/ip/desktop video → raw `video/x-raw`; mic → raw PCM at working rate, ADR-0053). **One hardware open per source**, keyed by `sourceId` via the existing refcount (ADR-0011) + 15 s grace. A source used by M devices increments its consumer count; first acquire opens, last release → grace → close. *(Invariant flip: producer single-source → multi-source pool. The "one producer owns hardware" rule becomes "one producer per pool source".)*

### 3. In-process raw multi-reader fan-out (ADR-0043, extends ADR-0031)

ADR-0031 inter pairs are 1-writer-1-reader and stay as-is for `{preview, rtsp}`. The composition path needs **multi-reader** raw delivery, so a new mechanism:

- Per source, the raw chain terminates in an `appsink` feeding a **managed zero-copy fan-out**: each `Gst.Buffer` is **ref'd (not copied)** and pushed to N `appsrc`s — one per device consuming that source. PTS preserved verbatim; no in-place mutation (ADR-0035/0036 buffer discipline).
- **Per-device pipelines are independent** (isolation): a device edit/delete recycles only its pipeline; a device crash does not affect others.
- **Failure cascade:** when a source's hardware/producer faults, its `appsink` EOS/errors → every dependent device pipeline faults → those devices' RTSP clients are kicked. Sources/devices not in the dependency set are untouched.

### 4. Per-device composition pipeline (ADR-0043)

Per device (managed `Gst.Pipeline`, lifecycle-anchored like a consumer branch):

- **Video:** `appsrc` per cell (fed by fan-out) → `videorate` (to device output fps) → `videoscale`/`videoconvert` (to the cell's quadrant size) → `compositor` (cell geometry from the layout preset) → `video/x-raw,width=W,height=H,framerate=fps/1` → per-device encoder (`EncoderLaunchBuilder`, per-device codec + bitrate) → `pay0`.
- **Audio:** each device mic `appsrc` → `deinterleave` (split a stereo/multichannel mic into mono channels) → all mono channels in **add-order** into `interleave` (`sink_0..N`, channels=1 inputs) → multichannel stream → chunk into **1×C tracks (≤4 channels each)** → per-track encoder (per-device audio codec + bitrate) → `pay1..payN`. No `audiomixer` summing, no `audiomixmatrix` cyclic-fill — straight channel concatenation (deinterleave→interleave) then chunking. Channel order = mic add-order (mic1.L, mic1.R, mic2.L, …).
- **Compositor caps:** fixed device canvas (output W×H); `videoscale` per cell so the compositor never depends on source caps negotiation. Output framerate pinned to the device fps so encoder GOP derivation (1.6 s, ADR-0029) stays deterministic.

### 5. Multi-mount RTSP (ADR-0044)

One `gst_rtsp_server` + one `GstRTSPMountPoints`; **one media factory per device** at `/devices/<name>` (multi-factory P/Invoke `add_factory`/`remove_factory`/`get_mount_points` already bound, Phase 1b — B-wave is a managed refactor of `RtspServerHost` from single-factory to a `(mountPath→factory)` table). The device's composition pipeline (compositor + appsrc-from-fanout + encode + pay) lives **inside** the device's mount factory launch — `gst_parse_launch` builds it as the factory's shared media (no separate encode→mount inter; the managed fan-out feeds the launch's `appsrc`s on media-configure). **Per-device recycle:** `remove_factory(path)`+`add_factory(path)` for that device only; kick only that mount's clients; other device mounts untouched. *(Invariant flip: single-mount → multi-mount.)* Full-rebuild fallback documented (ADR-0044 §Consequences) if per-mount kick proves unreliable.

## Lifecycle

- Device mount → acquire one refcount handle per distinct `sourceId` it uses (ADR-0011, `AcquireAsync("compose", "device-<name>-src-<id>")`); held by the device's lifecycle-anchor. Device unmount/recycle → release all its handles. M devices on source S → M handles → one open + grace.
- Config write → ADR-0019 orchestrator: diff `sources[]` and `devices[]`; per-device add/remove/recycle; source-affecting change recycles only the affected source's producer + the devices depending on it.

## Invariant flips (CLAUDE.md, at gate)

1. **"ONE RTSP mount per Source" → multi-mount** (one server, set of `mountPath→factory`; one factory per device). ADR-0044.
2. **"One producer owns hardware" → one producer per pool source** (multi-source capture). ADR-0042.
3. **New `compose` consumer path** — multi-reader in-process raw fan-out alongside the 1-writer-1-reader `{preview,rtsp}` inter pairs (ADR-0031 unchanged for those). ADR-0043.

## Bundle

`compositor` (`gstcompositor.dll`) — gap, add to whitelist. `interleave` (`gstinterleave.dll`/audiomixer family — verify) for audio concat. `audiomixer`/`videoconvertscale`/`d3d11`/decoders already present (verify audio decoders for any encoded-source path; pool sources are raw in-process so decode happens once at capture).

## Out of scope

Free-form/PiP geometry, z-order, transitions (fixed grid presets only); >4 video sources per device; >8 devices; per-channel audio routing/matrix (straight concatenation only); live add/remove of a source from a running device without recycle; device-of-devices (recursion); Receiver-side composition (Receiver stays remux-only, may target a device mount).

## ADR scoping (provisional, gapless — no Phase 11 shift)

- **ADR-0042** — Multi-source capture pool: `sources[]` replaces singular `capture`; per-source producer; ADR-0011 refcount per source; source-failure cascades to dependent devices.
- **ADR-0043** — In-process raw multi-reader fan-out (`appsink`→N `appsrc`, zero-copy) + per-device composition (`compositor` grid + resize + per-device output preset/codec) + audio channel-concat (`interleave` → ≤4-ch 1×C tracks). The `compose` path; ADR-0031 extended.
- **ADR-0044** — Multi-mount RTSP (`/devices/<name>`, per-device factory + recycle granularity) + virtual-device config (`devices[]` ≤8) + per-device runnability + lifecycle.

Phase 11 ADRs remain 0045/0046.

## Gate criteria (map to phase-10.md, to be rewritten)

1. Operator defines a pool + a 2×2 device from 4 sources (local+IP+desktop mix); it plays in VLC at `rtsp(s)://…/devices/<name>`.
2. Same source in two devices → hardware opens **once** (verify `/api/capture/status` consumer counts + logs); deleting one device leaves the other live; last release → 15 s grace.
3. Audio: multiple mics → ≤4-ch 1×C tracks audible + correct channel order; reaches Receiver recording/DASH when targeted.
4. Device edit/delete recycles only that device's mount; other devices + their VLC clients untouched.
5. Source hardware failure stops all devices using it + kicks their consumers; unrelated devices unaffected; unresolved source → `view_source_unresolved` (loud).
6. Docs synced: 3 ADR Accepted; contracts.md ↔ contracts.ts ↔ C# DTO; CLAUDE.md invariant flips; `dotnet build` 0/0 + `npm run build` green.
