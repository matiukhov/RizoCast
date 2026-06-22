# Phase 11 — Virtual USB video device (Windows, video-only)

> Phase log: *what* and *why* + scope + gate. Detailed how-to → [phase-11-plan.md](phase-11-plan.md).
> Status/progress — in this phase log (closed phases — `CHANGELOG.md`). Created 2026-05-30.
> Architectural decisions: **2 ADRs are created during implementation** — W11.1 Windows virtual camera via Media Foundation frame-server, **video-only** (virtual mic out of scope; provisional **ADR-0045**); W11.1 virtual-device frame source = localhost RTSP client of the View/source mount (no double hardware open; provisional **ADR-0046**). Research: agent-fetched Win11 Media Foundation `MFCreateVirtualCamera` + CsWin32/COM interop docs — see [phase-11-plan.md §Reference](phase-11-plan.md).
>
> Phase 11 — **the fifth of five new feature phases** (operator request 2026-05-30) and **the riskiest in terms of platform feasibility**. **Sequencing:** last (roadmap … 9 → 10 → **11**) — naturally consumes the View (Phase 10). **No unit tests are written** (operator directive): verification = `dotnet build` 0/0 + `npm run build` + operator host-smoke on Win11 (Slack/Teams/Camera app see the «RizoCast» camera).

## Context / why

The operator requested a **virtual USB video device on Windows** so that external messengers (Slack, Skype, Teams, etc.) see RizoCast as a webcam. **Operator scope decision 2026-05-30: video only** — a virtual microphone is **out of scope** (see below).

Key observations from the exploration + feasibility analysis 2026-05-30:

- **Virtual camera (video)** via the **Windows 11 Media Foundation Virtual Camera API** (`MFCreateVirtualCamera`, frame-server): **no kernel driver**, OS-blessed on Win11; modern Teams / Camera app / most Electron apps see it through MF. **Feasibility correction (research 2026-05-30, sources: Microsoft Learn + `microsoft/Windows-Camera`, `smourier/VCamSample`):** `MFCreateVirtualCamera`'s `sourceId` is a **CLSID of a custom COM media source that must be registered in HKLM (`regsvr32`, admin — not HKCU)** and is loaded **out-of-process** by the Frame Server service. So "no kernel driver" holds exactly, but "no COM registration" is **optimistic**: a one-time elevated COM registration + cross-process frame push (shared-memory ring + sync object) is likely. **The W11.1 feasibility spike finally confirms this** — if confirmed, the gate includes a one-time elevated install (operator-ratified, not silent). Caveat: Win11-only (build 22000+); legacy DirectShow-only apps won't see it (documented).
- **Frame source = localhost RTSP client** of the chosen View/source mount — reuses the Phase 10 shared-RTSP + refcount machinery; the device = one more `rtsp`-kind consumer → **no double hardware open**; works uniformly for both a single source and a View. Alternatives (pull from the preview MJPEG — lossy, not a feed; pull from producer inter-channels — a new kind + 1-reader constraint + coupling to a specific source) are **rejected** in favour of RTSP-client uniformity.
- **Virtual microphone (audio) — NOT shippable by us** and **out of scope (operator decision):** a real virtual audio *input* device on Windows requires a **signed kernel-mode audio driver** (APO/AVStream), which RizoCast realistically cannot ship (signing/WHQL/footprint/breaks portability). The MF frame-server is **video-only**; there is no OS-blessed virtual-mic equivalent. "Route audio through an operator-installed virtual audio cable (e.g. VB-CABLE)" is documented only as a **non-deliverable interop note**, not as a feature.
- **Legacy DirectShow virtual-camera filter** (COM registration, broad compatibility) and a **dependency on OBS VirtualCam** — both **out of scope** (against the portable-bundle ethos / external dependency).
- **Net-new Win11 COM/MF interop from .NET 10** (CsWin32 / COM) — the highest-uncertainty item → the feasibility spike is front-loaded into W11.1.

## Scope

**In scope:**
- A Windows **virtual camera** exposing the chosen View (or a single source) via the Win11 MF frame-server (`MFCreateVirtualCamera`) — Slack/Teams/Skype/OBS see «RizoCast» as a webcam. Includes (if the W11.1 spike confirms it) a **one-time elevated COM registration** of the custom media source in HKLM (operator-ratified install step, not silent).
- A new Windows-only project `RizoCast.MediaCore.VirtualDevice` (`net10.0-windows10.0.22000.0`) for MF interop (the rest of the solution stays on `net10.0`).
- Frame source = localhost RTSP client of the chosen View/source mount → decode → push frames into the MF media source (the device = an `rtsp`-kind consumer → no double hardware open). Cross-process frame push (the registered source loads out-of-process) — details resolved by the W11.1 spike.
- `RizoCast.Contracts`: a `virtualDevice` block (enabled, sourceRef = viewId|sourceId, video-only flag). `contracts.ts` mirror.
- UI: enable toggle + View/source picker in Settings.
- W11.1 **feasibility spike**: `MFCreateVirtualCamera` from .NET 10 (CsWin32/COM) + app-compat sanity.
- Docs: a new `docs/virtual-device.md` (Win11-only, video-only, app-compat matrix, audio-cable interop note) + contracts, api.md, error-catalog, runtime-states, hardware-detection.

**Out of scope (operator decision 2026-05-30):**
- A **virtual microphone / virtual audio device** entirely (requires a signed kernel-mode audio driver — RizoCast does not ship one).
- Legacy DirectShow virtual-camera filter (COM registration; against the portable ethos).
- Dependency on OBS VirtualCam.
- Win10 / DShow-only-app reach (Win11 MF frame-server only).
- "Audio via virtual audio cable" — only an interop note in `virtual-device.md`, not a deliverable.

## Tasks

| ID | Subject | Wave |
| --- | --- | --- |
| A1 | Feasibility spike — `MFCreateVirtualCamera` from .NET 10 (CsWin32/COM); app-compat sanity | W11.1 |
| A2 | ADR — Windows virtual camera via the MF frame-server, **video-only** (virtual mic out of scope) | W11.1 |
| A3 | ADR — virtual-device frame source = localhost RTSP client of the View/source mount (no double hardware open) | W11.1 |
| A4 | Contracts — `virtualDevice` block (enabled, sourceRef = viewId\|sourceId, video-only) + `contracts.ts` | W11.1 |
| B1 | MF virtual camera registration + lifetime | W11.2 |
| B2 | Frame feed — localhost `rtspsrc` of the chosen View/source → decode → MF frame-server | W11.2 |
| C1 | UI — enable toggle + View/source picker in Settings + `contracts.ts` | W11.3 |
| D1 | Docs — new `docs/virtual-device.md` (Win11-only/video-only/app-compat/audio-cable note) + contracts.md / api.md / error-catalog (`virtual_camera_register_failed` / `virtual_device_source_unresolved`) / runtime-states / hardware-detection.md | W11.4 |
| D2 | Gate prep / host-smoke (a Win11 conferencing app sees the «RizoCast» camera) | W11.4 |

## Gate criteria

1. On Win11 RizoCast appears as a selectable «RizoCast» camera in the Camera app + at least one conferencing app (recorded which: Teams/Slack/Zoom).
2. The chosen View/source is what the camera shows; changing the View (recycle) updates the feed.
3. Enabling the device opens the underlying hardware **exactly once** (it is an `rtsp`-kind consumer); disabling releases it with the normal grace.
4. **Audio:** honestly documented as out of scope; the "virtual audio cable" workaround in `virtual-device.md` as a non-deliverable interop note.
5. The DShow-only-app limitation is documented; no kernel driver is shipped.
6. **Docs synced:** 2 ADRs Accepted; contracts.md ↔ contracts.ts ↔ C# DTO; new `docs/virtual-device.md`; CLAUDE.md note (virtual device = RTSP-client consumer; video-only); `dotnet build` 0/0 + `npm run build` green.

## Open questions

- **Registration model (dominant risk, W11.1 spike):** a registered HKLM COM media source (admin/`regsvr32`, out-of-process Frame Server) — confirm/refute; if confirmed → gate = one-time elevated installer (operator-ratified).
- **Cross-process frame push:** the registered source delivers frames via `IMFMediaStream` → GStreamer `appsink` frames must cross the process boundary (candidate: shared-memory ring + `IMFCameraSyncObject`/event). Resolved by the spike.
- **.NET ↔ MF interop approach:** CsWin32 (for *calling* `MFCreateVirtualCamera`) vs `[GeneratedComInterface]`/ComWrappers (for *exposing* a managed `IMFMediaSource`) vs Windows App SDK (rejected). Bake-off in A1.
- **TFM:** the solution is entirely `net10.0` (centralized in `Directory.Build.props`, without `-windows`) → the new project `RizoCast.MediaCore.VirtualDevice` on `net10.0-windows10.0.22000.0` (local override, not global) for the Win11-only API.
- The MF virtual-camera app-compat matrix — which apps actually see it (recorded by host-smoke at the gate).
- Whether DShow is ever needed for Win10 reach — preliminarily **no** (Win11 MF only).
