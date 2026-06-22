# 0040. Windows screen-capture element choice + monitor/region addressing

- Date: 2026-06-09
- Status: Accepted (Phase 9 gate, 2026-06-09 — desktop / screen capture source closed)

## Context

Phase 9 adds **desktop / screen capture** as a video source (CLAUDE.md §Phasing; [docs/phases/phase-9.closed.md](../phases/phase-9.closed.md)). This is a new member of the `SourceType` taxonomy — the seam that [ADR-0038](0038-generalized-video-sourcetype-taxonomy.md) §Decision item 4 explicitly reserved for Phase 9: desktop, like an IP camera, is **not enumerable via `Gst.DeviceMonitor`** and is addressed not by a deviceId prefix but by its own typed field. Two decisions specific to the desktop source are fixed here: **which GStreamer element** captures the screen and **how the operator addresses** the monitor/region.

Technical findings (details + property reference — [docs/phases/phase-9-plan.md](../phases/phase-9-plan.md)):

- **The producer raw path requires system-memory `video/x-raw`.** The existing producer chain — MJPEG preview ([ADR-0021](0021-preview-mjpeg-stream.md)), the pre-tee face-blur appsink bridge ([ADR-0035](0035-source-confidentiality-face-blur.md)), overlay, per-kind `intervideosink` ([ADR-0031](0031-per-consumer-kind-inter-channels.md)) — works with ordinary `video/x-raw` in system memory. None of these elements map `video/x-raw(memory:D3D11Memory)`. Any GPU-memory screen-capture element must normalize to system memory **before** the ghost pad of the producer head, otherwise caps negotiation fails.
- **Desktop is not enumerable** (like the IP camera in [ADR-0038](0038-generalized-video-sourcetype-taxonomy.md)). `Gst.DeviceMonitor` does not enumerate monitors as capture devices; a monitor's "address" is an integer index that the operator enters/selects, not a catalog string.

### Alternatives considered

- **`dxgiscreencapsrc` (`gstwinscreencap.dll`).** Rejected: deprecated upstream in favour of `d3d11screencapturesrc`; system-memory-only via GDI/DXGI, no zero-copy capture path; not in the bundle whitelist. Landing a deprecated element in a greenfield project contradicts §No backward-compatibility code.
- **Window-specific capture** (`window-handle` / `window-capture-mode` of `d3d11screencapturesrc`). Out of Phase 9 scope — we capture a monitor/region, not an individual window (HWND tracking + per-window lifecycle = separate complexity without an operator request).
- **`monitor-handle` (HMONITOR) instead of `monitor-index`.** Rejected: HMONITOR is an opaque Win32 handle, unstable across sessions/monitor reconnects, and requires Win32 P/Invoke (`EnumDisplayMonitors`/`MonitorFromPoint`) in the managed layer just to obtain it. The index is a stable, human-readable discriminator with no P/Invoke (§No hard-coding: opaque identity is rejected in favour of a structured field).
- **Addressing via `Gst.DeviceMonitor`** (like `local-capture`). Impossible — desktop is not enumerated; the same reason [ADR-0038](0038-generalized-video-sourcetype-taxonomy.md) introduced non-enumerable typed addressing for the IP camera.

## Decision

1. **The element is `d3d11screencapturesrc`** (ships in `gstd3d11.dll`, already in the bundle whitelist — a comment in `build/publish-source.ps1` already records "d3d11 is needed for screen-capture sources"). It emits `video/x-raw(memory:D3D11Memory)` (zero-copy) **or** system-memory `video/x-raw` BGRA, 1..16384 px.

2. **Monitor addressing — the `monitor-index` property** (gint, zero-based; `-1` = primary). **NOT** via `Gst.DeviceMonitor` — desktop is not enumerable, exactly mirroring the non-enumerable IP-camera addressing [ADR-0038](0038-generalized-video-sourcetype-taxonomy.md) (a free-form/typed value the operator enters, not a catalog string). `monitor-handle` (HMONITOR) is **rejected** — the index is more stable and requires no Win32 P/Invoke in the managed layer (see alternatives).

3. ~~**Region — `crop-x` / `crop-y` / `crop-width` / `crop-height`**~~ **REMOVED 2026-06-09 (operator):** sub-region crop is removed from scope — the **whole monitor** is captured, the crop props stay at the element defaults (0 = maximum). `DesktopCaptureConfig` carries only `monitorIndex` + `showCursor`. The property table below keeps crop-* as an element reference (RizoCast does not set them).

4. **`capture-api` — default `dxgi`** (DXGI Desktop Duplication) for full-monitor capture; **`wgc`** (Windows Graphics Capture) is documented as a fallback for HDR / secure-desktop edges. Closed enum `{dxgi(0), wgc(1)}`.

5. **System-memory normalization + scale/rate — the bin `d3d11screencapturesrc ! d3d11download ! videoconvert ! videoscale ! videorate`.** `d3d11download` is **explicit** (not auto-plug): in a manually assembled `Bin` the elements are linked directly, GStreamer does not auto-insert a D3D11→system download, so without it you get `not-negotiated (-4)` (host-smoke 2026-06-09). `videoscale`+`videorate` are mandatory — the monitor emits native resolution/refresh, the downstream `video_caps` pins the target format; `videoconvert` does not scale.

6. **Output resolution — always the NATIVE monitor resolution; the operator sets only the frame rate (amendment 2026-06-09, operator).** Previously desktop reused `capture.video.format` (manual width/height) like any source. Changed: `DesktopCaptureConfig` carries `monitorIndex` + `frameRate` + `showCursor` (no width/height/format). The native resolution is **resolved at runtime** from the `Source/Monitor` device caps (`d3d11screencapturedeviceprovider` publishes each display under this class with `video/x-raw,width=W,height=H` — an ordinary `GstDeviceEnumerator` does not see it because it filters `Video/Source`). `DesktopMonitorResolver` (media plane) resolves WxH by `monitorIndex` (`-1` → the first enumerated = primary). Both the producer (`CaptureSourceFactory.BuildDesktopSource`) and the RTSP consumer (`RtspLaunchBuilder`) resolve through the **same** helper by the same index → caps match (the "one effective format" invariant); if the monitor configuration is unstable between the two resolutions — fail-fast `not-negotiated`, not silent corruption. An out-of-range index / no monitor → `desktop_capture_unavailable`.

## Consequences

- **The new `SourceType` member `desktop`** is added by the same pattern as `ipcamera` ([ADR-0038](0038-generalized-video-sourcetype-taxonomy.md) §Decision item 4): a new enum case + a new switch arm in `CaptureSourceFactory.CreateVideo` + a new config branch, **without touching** `local-capture`/`ipcamera`. `ParseDeviceId` is not called for `desktop` (the enumerable-provider + trailing-index assumptions are false by construction, as for the IP camera). The closed enum keeps compile-time exhaustiveness.
- **The producer raw path is reused** (after `d3d11download`+`videoconvert` normalization to system-memory `video/x-raw`): overlay, MJPEG preview ([ADR-0021](0021-preview-mjpeg-stream.md)), per-kind inter-channels ([ADR-0031](0031-per-consumer-kind-inter-channels.md)), re-encode, recording, DASH work as usual. **Exception — face-blur ([ADR-0035](0035-source-confidentiality-face-blur.md)) is not available for desktop** (amendment 2026-06-09): desktop runs at native resolution (1440p/4K), CPU-only blur on the full frame is not realtime; the toggle is disabled in the UI and gated in the producer (`CapturePipelineHost`). Desktop = a raw source for preview/overlay/recording/DASH (unlike a passthrough IP camera [ADR-0039](0039-ip-camera-ingest-dual-mode.md), where the raw path is bypassed entirely).
- **The demand-driven lifecycle is preserved.** The desktop source, like local hardware, opens when there is ≥1 active consumer and closes via the 15-second grace timer ([ADR-0011](0011-shared-source-capture-refcount.md) / [ADR-0031](0031-per-consumer-kind-inter-channels.md)) — `d3d11screencapturesrc` does not open a duplication session on process start.
- **Runnability branches on `SourceType`** ([ADR-0026](0026-optional-substream-chains-and-per-substream-runnability.md), already generalized in [ADR-0038](0038-generalized-video-sourcetype-taxonomy.md)): `desktop` video is runnable iff there is a valid `monitor-index` + format + encoder (the capture deviceId is not read — desktop is not deviceId-addressable).
- **Known limitation — secure desktop.** DXGI Desktop Duplication returns black/error frames on the secure desktop (UAC prompt, lock screen) — documented, **not** a Phase 9 blocker. The `wgc` fallback covers some of these edges + HDR; the `capture-api` choice is the operator's.
- **Bundle — unchanged.** `gstd3d11.dll` is already whitelisted; the Phase 9 video path requires no new DLLs (whitelist mechanics — [ADR-0013](0013-portable-distribution-windows-x64.md)). `videoconvert` (`gstvideoconvertscale`) is already in the bundle as part of the base raw path.
- **Docs sync (in implementation PRs, not in this ADR):** [docs/contracts.md](../contracts.md) (`SourceType` += `desktop` + `DesktopCaptureConfig` shape — monitor-index/crop/capture-api — + `contracts.ts` mirror), [docs/hardware-detection.md](../hardware-detection.md) (a note "desktop is not enumerable — the catalog does not list it, the monitor is addressed by index"), [docs/api.md](../api.md) (the catalog contains no desktop source), [docs/ux/source-admin.md](../ux/source-admin.md) (source-type selector += desktop + monitor-index/region/capture-api fields), [docs/error-catalog.md](../error-catalog.md) if the implementation introduces desktop-specific code. The DTO in `RizoCast.Contracts` + `docs/contracts.md` are synchronized in one PR (§Doc maintenance protocol). The CLAUDE.md §capture-pipeline invariant note (sanctioned change — desktop SourceType) is made **at phase close** together with the change `Status: Proposed → Accepted` (the ADR-0035/0036/0038 precedent).

## Property reference

`d3d11screencapturesrc` (verbatim, <https://gstreamer.freedesktop.org/documentation/d3d11/d3d11screencapturesrc.html>, fetched 2026-05-30):

| Property | Type | Default | Purpose |
| --- | --- | --- | --- |
| `monitor-index` | gint | `-1` | Zero-based monitor index; `-1` = primary. |
| `monitor-handle` | guint64 | `0` | HMONITOR (rejected in favour of `monitor-index`, see Decision 2). |
| `show-cursor` | gboolean | `false` | Draw the cursor in the frame. |
| `crop-x` / `crop-y` / `crop-width` / `crop-height` | guint | `0` (= max) | Region; `0`-width/height ⇒ full monitor. |
| `capture-api` | enum `{dxgi(0), wgc(1)}` | `dxgi` | DXGI Desktop Duplication (default) vs Windows Graphics Capture (fallback). |
| `adapter` | gint | `-1` | DXGI adapter index (WGC-relevant). |
| `show-border` | gboolean | — | WGC capture border. |

Output caps: `video/x-raw(memory:D3D11Memory)` or `video/x-raw` BGRA, 1..16384 px.

## References

- [docs/phases/phase-9.md](../phases/phase-9.md) + [docs/phases/phase-9-plan.md](../phases/phase-9-plan.md) — phase log (scope/gate) and detailed plan (how-to + `d3d11screencapturesrc` research references).
- [ADR-0038](0038-generalized-video-sourcetype-taxonomy.md) — generalized video `SourceType` taxonomy; holds the non-enumerable typed-addressing seam into which `desktop` slots as a new member (§Decision item 4 reserved Phase 9 for this pattern).
- [ADR-0041](0041-desktop-audio-loopback-source-type.md) — desktop-audio loopback (the proposed companion screen-share case), **Rejected 2026-06-09**: desktop screen-share takes audio from an ordinary capture device, there is no separate desktop-audio `SourceType`. ADR-0040 (desktop video) is unaffected by this.
- [ADR-0035](0035-source-confidentiality-face-blur.md) — pre-tee face-blur bridge; requires system-memory `video/x-raw` (the basis for `videoconvert` normalization). Also the precedent `Status: Proposed → Accepted` at the gate + deferred CLAUDE.md flip at close.
- [ADR-0031](0031-per-consumer-kind-inter-channels.md) — per-consumer-kind inter-channels; desktop feeds them like any raw source.
- [ADR-0021](0021-preview-mjpeg-stream.md) — MJPEG preview; works with normalized `video/x-raw`.
- [ADR-0013](0013-portable-distribution-windows-x64.md) — bundle whitelist; `gstd3d11.dll` is already included.
- `build/publish-source.ps1` — `gstd3d11.dll` whitelist entry ("d3d11 is needed for screen-capture sources").
