# Phase 11 — Detailed Plan (Virtual USB video device, Windows, video-only)

> Authoritative how-to for Phase 11. Status and progress — in this phase log (closed phases — `CHANGELOG.md`).
> Created: 2026-05-30. **Updated 2026-06-18** (re-plan against the actual closure of Phase 10 on 2026-06-13 + rework). Phase log: [phase-11.md](phase-11.md).
> **Unit tests are not written** (operator directive) — verification = `dotnet build` 0/0 + `npm run build` (SourceAdminClient) + operator host-smoke on **Win11** (Slack/Teams/Camera app see the "RizoCast" camera).
>
> **Re-plan 2026-06-18 — what changed against the May 30 version (Phase 10 was not yet closed then):** (1) **"View" has been fully renamed to "device"** — `viewId`/`views[]`/"Views API" do NOT exist in the code; addressing = `/devices/<name>` multi-mount ([ADR-0044](../adr/0044-multi-mount-rtsp-virtual-devices.md)), the list = `GET /api/devices` → `DeviceListResponse`/`DeviceListEntry` (`src/RizoCast.Contracts/Source/VirtualDevice.cs`, `src/RizoCast.Source/Api/DeviceEndpoints.cs:100`). (2) **Naming collision:** Phase 10 already introduced the record `VirtualDevice` (a composited device-on-a-mount) — so the Phase 11 config block was renamed `VirtualDeviceConfig`→**`VirtualCameraConfig`** (field `VirtualCamera`); semantically it is a virtual *camera* exposing an existing device. (3) **`sourceRef`→`deviceRef`** = the name of a Phase 10 device; resolved to `/devices/<name>` via `GET /api/devices` → `DeviceListEntry.MountPath`; the single `cfg.Rtsp.MountPoint` is orthogonal (IP-camera passthrough, ADR-0039), it is NOT a device-mount. (4) **A ready precedent of a localhost-rtspsrc client of a device-mount** = `src/RizoCast.MediaCore.Receiver/Ingest/RtspIngestPipeline.cs` (Receiver ingest + the Receiver↔device-mount follow-on workstream) — B2 copies its architecture. (5) **Refcount is per-pool-source** (not per-device): a device with N sources = N producers + compositor; the client connects to the device-mount, lifecycle refcounts the sources beneath it (ADR-0011 semantics, key — `sourceId`). (6) ADR-0045/0046 numbers are **still free** (gap 0044→0047, current maximum is 0061). Error codes renamed `virtual_device_source_unresolved`→**`virtual_camera_device_unresolved`**.
>
> **This is the highest platform-feasibility-risk plan of the five new feature phases.** It is deliberately "honest about risk": the feasibility spike (A1) is front-loaded, and several central unknowns (interop approach, frame-push mechanism, admin/COM-registration requirement) are explicitly recorded as **open until the spike completes**. B1/B2 implementation does NOT begin until A1 closes the question "is it possible at all without a kernel driver and without a registered COM source, and if a COM source is required — is that acceptable for the portable-bundle ethos".

## Assumptions / closed open questions

Transposed from [phase-11.md §Open questions](phase-11.md) — closed by operator decision 2026-05-30, except one that is EXPLICITLY left to the spike:

- **OQ — audio scope** → **video-only confirmed by the operator.** A virtual microphone is **out of scope**: a real virtual audio *input* on Windows requires a signed kernel-mode audio driver (APO/AVStream) — which RizoCast does not ship (signing/WHQL/footprint). The MF frame server has **no** virtual-mic equivalent (the frame server is video-only). "Route audio through an operator-installed virtual audio cable (VB-CABLE)" is documented as a **non-deliverable interop note**, not a feature. → **ADR-0045.**
- **OQ — Win10 / DShow reach** → **Win11 MF frame server only.** `MFCreateVirtualCamera` requires **Windows Build 22000+** (Win11; see §Reference A1 — `Minimum supported client: Windows Build 22000`). A legacy DirectShow virtual-camera filter (broad compatibility, COM registration) and a dependency on OBS-VirtualCam are **rejected** (against the portable ethos / an external dependency). Applications that use **only** DShow capture will not see the camera — documented in the app-compat matrix. → **ADR-0045.**
- **OQ — frame source** → **localhost RTSP client of the chosen device-mount (`/devices/<name>`).** The virtual camera = another `rtsp`-kind consumer of the same device-mount ([ADR-0044](../adr/0044-multi-mount-rtsp-virtual-devices.md) multi-mount) → **no double hardware open** (reuse [ADR-0011](../adr/0011-shared-source-capture-refcount.md) shared-RTSP refcount, key `sourceId`; a device with N sources refcounts N producers under the mount). Alternatives — preview MJPEG (lossy, not a feed; moreover the device preview is now a composited MJPEG, ADR-0057 (d)) and producer inter-channels (a new kind + [ADR-0031](../adr/0031-per-consumer-kind-inter-channels.md) 1-reader constraint) — are **rejected** in favour of RTSP-client uniformity (the same machinery that already serves N VLC clients AND Receiver ingest). **A precedent exists:** `src/RizoCast.MediaCore.Receiver/Ingest/RtspIngestPipeline.cs` — a localhost `rtspsrc` of a device-mount with `pad-added`/`no-more-pads` flow (Receiver ingest + the Receiver↔device-mount follow-on); B2 copies it. → **ADR-0046.**
- **OQ — .NET ↔ MF COM interop approach** → **RESOLVED BY THE W11.1 SPIKE (A1).** Candidates: (a) **CsWin32** (`Microsoft.Windows.CsWin32` source generator over Win32 metadata — generates `MFCreateVirtualCamera` + `IMFVirtualCamera` from `NativeMethods.txt`); (b) hand-rolled `ComWrappers`/`[GeneratedComInterface]` (.NET 8+ source-generated COM, AOT-friendly); (c) Windows App SDK (rejected preliminarily — heavy, packaged-app-oriented). A1 empirically decides **whether the `net10.0-windows10.0.22000.0` TFM + CsWin32 expose the `MFCreateVirtualCamera` function** and what the minimal frame-push path is.
- **Assumption — the TFM shifts to `net10.0-windows`.** All projects are currently on `net10.0` (`Directory.Build.props`, no `-windows`). The MF virtual-camera P/Invoke + `[SupportedOSPlatform("windows10.0.22000")]` require a Windows TFM at least in the new `RizoCast.MediaCore.VirtualDevice` project (NOT globally — `Directory.Build.props` stays `net10.0`, override only in the new csproj so as not to RID-lock the rest of the solution). The project is already Windows-only de facto (gstreamer-sharp + OpenCvSharp4.runtime.win), but the formal Windows TFM adds analyzer gating of platform APIs.
- **Assumption (THE PRIMARY RISK, recorded honestly) — the MF virtual camera requires a REGISTERED COM media source.** Per §Reference A1, `MFCreateVirtualCamera(... sourceId ...)` accepts the **CLSID of a custom media source** that the Frame Server service (LocalService/LocalSystem) activates **out-of-process**. Per all reference implementations (Microsoft `Windows-Camera/VirtualCamera`, `smourier/VCamSample` C++, `smourier/VCamNetSample` .NET 9 AOT), the media source is a **separate COM DLL registered with `regsvr32` in HKLM (admin, not HKCU)**. This **contradicts** the "no driver install / no COM registration" of phase-11.md §Context (where OS-blessed-no-install was expected). **A1 must confirm or refute this empirically** and, if confirmed, redefine the gate: "the operator runs an elevated installer once to register the COM source". If A1 finds a session-lifetime path without HKLM registration — all the better; the plan documents BOTH outcomes (see A1 §Risk + the two B1 sub-paths).
- **Assumption — the frame-delivery mechanism crosses the process boundary.** The Frame Server loads the media-source DLL in its own process; RizoCast.Source is a different process. Frames from the GStreamer `appsink` must reach the media source's `IMFMediaStream` via IPC (shared memory / named pipe / memory-mapped ring + `IMFCameraSyncObject`). A1 determines the minimal transport; B2 implements it. This is the second-largest unknown after COM registration.
- **Assumption — Phase 10 is CLOSED as of 2026-06-13** (roadmap … 9 → 10 → **11**): per-device RTSP mounts `/devices/<name>` ([ADR-0044](../adr/0044-multi-mount-rtsp-virtual-devices.md)) and the split-pool source registry (`videoSources[]`/`audioSources[]`, ADR-0057) exist, and `virtualCamera.deviceRef` (= a device name from `SourceConfig.Devices`) references them. **Any** RizoCast output is now = a device (even a "single source" = a device with 1 video source) → there is no separate "source without device" branch; `cfg.Rtsp.MountPoint` (the orthogonal IP-camera passthrough mount, ADR-0039) is not involved. `deviceRef` is resolved to `/devices/<name>` via `GET /api/devices` → `DeviceListEntry.MountPath`; the device-mount factory is `SetShared(true)` → the localhost `rtspsrc` connects as an ordinary client.
- **Assumption — ADR numbering. Confirmed 2026-06-18: ADR-0045/0046 are FREE** (an actual gap in the index between `0044-multi-mount-rtsp-virtual-devices.md` and `0047-receiver-finalization-on-abrupt-source-disconnect.md`; the current maximum is 0061). Provisional **ADR-0045** (MF frame server, video-only) + **ADR-0046** (frame source = localhost RTSP client of a device-mount) occupy exactly this gap → the plan's original numbers remain valid without a shift. Implementation finally checks `docs/adr/README.md` before creating them.

---

## File structure

```
src/RizoCast.MediaCore.VirtualDevice/            # NEW project (net10.0-windows10.0.22000.0)
├── RizoCast.MediaCore.VirtualDevice.csproj      #   TFM override + CsWin32/ComWrappers ref (A1 decides)
├── NativeMethods.txt                            #   (if CsWin32) MFCreateVirtualCamera, MFStartup, ...
├── NativeMethods.json                           #   (if CsWin32) interop options
├── MfVirtualCameraHost.cs                        #  B1: MFCreateVirtualCamera + IMFVirtualCamera.Start/Stop/Remove lifetime
├── VirtualCameraFrameSource.cs                   #  B2: localhost rtspsrc (/devices/<name>) → decode → appsink → frame transport (copies the RtspIngestPipeline flow)
├── VirtualCameraMediaSource/                     #  B1 COM sub-path: a registered media source (if required)
│   └── (CLSID, IMFMediaSource/IMFMediaStream impl or a reference to a separate native/AOT artifact)
└── VirtualCameraService.cs                       #  IHostedService: orchestrates frame source ↔ camera lifetime
src/RizoCast.Contracts/Source/SourceConfig.cs    # A4: + VirtualCameraConfig? VirtualCamera { get; init; }  (the record is named VirtualCamera, NOT VirtualDevice — Phase 10 already took VirtualDevice)
src/RizoCast.Source/Config/SourceConfigDefaults.cs # A4: FirstRun seeds VirtualCamera = null
clients/SourceAdminClient/src/api/contracts.ts    # A4+C1: VirtualCameraConfig interface + SourceConfig field
clients/SourceAdminClient/src/pages/Settings/SettingsForm.tsx # C1: enable toggle + device picker (from GET /api/devices)
docs/virtual-device.md                            # D1: NEW — Win11-only/video-only/app-compat/audio-cable note
docs/adr/0045-*.md, docs/adr/0046-*.md            # A2/A3 (numbers gapless on Accepted)
build/publish-source.ps1                          # B1: shipping mfsensorgroup.dll — NOT needed (system DLL); installer for the COM source — if A1 confirms
```

The A1 spike preliminarily lives in `spikes/phase-11-mfvirtualcamera/` (throwaway console) — production code moves into `RizoCast.MediaCore.VirtualDevice` only after the spike is green.

---

## Wave W11.1: Feasibility spike + ADRs + contracts (front-loaded risk)

**Acceptance:** the A1 spike has empirically proven (or refuted) that from .NET 10 on Win11 one can create an enumerable virtual camera "RizoCast (Windows Virtual Camera)", visible in the Windows Camera app, running a synthetic frame; the interop approach is chosen and recorded; the COM-registration / admin requirement is confirmed or removed; 2 ADRs (Proposed) are written; the `virtualCamera` block (`VirtualCameraConfig`) is added to the C# DTO + the `contracts.ts` mirror; `dotnet build` 0/0 + `npm run build` are green. **If A1 shows that the feature is not shippable without a signed driver / unacceptable registration — the wave records this as a gate-blocker and the phase is re-evaluated by the operator BEFORE W11.2.**
**Blocks:** A1, A2, A3, A4.

### Block A1: Feasibility spike — `MFCreateVirtualCamera` from .NET 10 (CsWin32/COM) + app-compat sanity

- **Inputs:** the TFM fact (all projects `net10.0`, an override is needed), `smourier/VCamNetSample` (.NET 9 AOT reference), Microsoft `Windows-Camera/Samples/VirtualCamera` (C++ canonical).
- **Reference (Microsoft Learn — `MFCreateVirtualCamera`):** https://learn.microsoft.com/windows/win32/api/mfvirtualcamera/nf-mfvirtualcamera-mfcreatevirtualcamera (fetched 2026-05-30) — the exact signature + key constraints (`sourceId` = the CLSID of a custom media source; `Minimum supported client: Windows Build 22000`; `DLL: mfsensorgroup.dll`):
    ```cpp
    HRESULT MFCreateVirtualCamera(
      MFVirtualCameraType     type,       // only MFVirtualCameraType_SoftwareCameraSource
      MFVirtualCameraLifetime lifetime,   // _Session (dies with the process) | _System (persist across reboot)
      MFVirtualCameraAccess   access,     // _CurrentUser | _AllUsers (AllUsers requires admin)
      LPCWSTR                 friendlyName,// the pipeline appends "Windows Virtual Camera"
      LPCWSTR                 sourceId,    // "{CLSID}" of a registered media source — NOT nullptr
      const GUID              *categories, // nullptr → KSCATEGORY_VIDEO_CAMERA|VIDEO|CAPTURE
      ULONG                   categoryCount,
      IMFVirtualCamera        **virtualCamera
    );
    // IMFVirtualCamera: ::Start(IMFAsyncCallback*) makes the camera enumerable/activatable;
    // ::Stop() hides it; ::Remove() unregisters; ::Shutdown() releases resources;
    // ::GetMediaSource(); ::AddDeviceSourceInfo() (exclusive control of a physical camera — we do NOT need it).
    ```
    **Critical conclusion:** `sourceId` — the CLSID of a **registered** media source. The Frame Server service (LocalService/LocalSystem) activates it out-of-process; per all reference implementations the source is a separate COM DLL, `regsvr32`'d into **HKLM (admin)**, located outside user folders (the FrameServer service must have access to the file).
- **Reference (Microsoft Learn — `IMFVirtualCamera`):** https://learn.microsoft.com/windows/win32/api/mfvirtualcamera/nn-mfvirtualcamera-imfvirtualcamera (fetched 2026-05-30) — inherits `IMFAttributes`; lifecycle `Start → Stop → Remove → Shutdown`. On the first `MFCreateVirtualCamera` the object is a set of config options; the caller configures it, then calls `Start`.
- **Reference (Microsoft Learn — CsWin32):** https://learn.microsoft.com/windows/ai/app-actions/actions-filter-caller#detect-the-caller-at-runtime-from-com-activation (fetched 2026-05-30) — install `Microsoft.Windows.CsWin32` + a `NativeMethods.txt` listing the names of the Win32 functions for which C# wrappers are generated at build:
    ```text
    # NativeMethods.txt (CsWin32 source-generator input):
    MFCreateVirtualCamera
    MFStartup
    MFShutdown
    IMFVirtualCamera
    # CsWin32 generates Windows.Win32.Media.MediaFoundation.* wrappers + the COM interfaces.
    ```
    ```csharp
    // Spike, minimal happy path (pseudo — exact namespaces from CsWin32 generation):
    MFStartup(MF_VERSION, MFSTARTUP_FULL);
    HRESULT hr = MFCreateVirtualCamera(
        MFVirtualCameraType.SoftwareCameraSource,
        MFVirtualCameraLifetime.Session,          // spike: Session (no persist, no reboot litter)
        MFVirtualCameraAccess.CurrentUser,         // spike: no admin if possible
        "RizoCast",
        "{<registered-media-source-CLSID>}",       // ← blocker: a registered source is needed
        null, 0, out IMFVirtualCamera vcam);
    vcam.Start(null);                              // now visible in the Camera app
    // ... hold the process ...
    vcam.Stop(); vcam.Remove(); vcam.Shutdown();
    ```
- **Reference (.NET COM source-gen, fallback interop):** https://learn.microsoft.com/dotnet/standard/native-interop/comwrappers-source-generation (fetched 2026-05-30) — `[GeneratedComInterface]` (.NET 8+) generates `ComWrappers` with no runtime IL stub (AOT/trim-friendly). A candidate if CsWin32 does not cover `IMFVirtualCamera` fully (especially for **implementing** the media source's `IMFMediaSource`/`IMFMediaStream` on the managed side — CsWin32 is good for *calling*, source-gen COM is for *exposing* a managed COM object).
- **Implementation steps:**
  1. **Throwaway console** `spikes/phase-11-mfvirtualcamera/` (csproj `net10.0-windows10.0.22000.0`, `<UseWindowsForms>` NOT needed; ref `Microsoft.Windows.CsWin32`).
  2. **Interop bake-off:** generate `MFCreateVirtualCamera` + `IMFVirtualCamera` via CsWin32; record whether it compiles and whether the symbol resolves from `mfsensorgroup.dll`. If CsWin32 does not generate the `IMFVirtualCamera` methods — fall back to a manual `[GeneratedComInterface]` declaration. **Record the choice in the A2 ADR.**
  3. **The media-source question (central):** determine **whether** a registered COM media source is mandatory. Sub-variants to test:
     - (a) Implement a minimal managed-COM `IMFMediaSource`/`IMFMediaStream` (via `[GeneratedComInterface]`), register its CLSID (session-scope, if possible without HKLM) and pass it to `MFCreateVirtualCamera`.
     - (b) If a managed media source does not load in the FrameServer process (FrameServer is a native service; a managed COM server from a .NET DLL may not activate correctly) — record that a **native/AOT media-source artifact** is required (like `VCamNetSampleSourceAOT`) + admin `regsvr32`. This changes the deliverable (see §Risk).
  4. **Minimal frame:** the media source emits a synthetic NV12/RGB32 frame (a static fill/text) — prove that the Camera app **sees and shows** "RizoCast".
  5. **App-compat sanity:** check visibility in (i) the Windows Camera app, (ii) at least one conferencing app (Teams/Slack/Zoom — whichever is at hand), (iii) a note about a DShow-only legacy app (it will not see it).
  6. **Record the conclusion** in the A2/A3 ADRs: the interop approach; whether a COM source + admin is mandatory; lifetime (Session vs System); the transport candidate for frames (input to B2).
- **Acceptance:** the spike console on Win11 creates an enumerable "RizoCast (Windows Virtual Camera)", the Camera app shows a synthetic frame; the following are recorded: (1) the chosen interop approach, (2) whether an admin/HKLM COM source is mandatory, (3) Session-vs-System lifetime, (4) the transport for frames. The artifact — a short spike report (in the PR description or `spikes/phase-11-mfvirtualcamera/FINDINGS.md`, throwaway).
- **Risk (highest in the phase):**
  - **The COM media source = a DLL registered in HKLM (admin).** If confirmed — the feature is no longer "no-install": the gate is redefined to "a one-time elevated installer registers the RizoCast virtual-camera source". This is acceptable for the operator (they already install the .NET runtime + GPU driver per Phase 6), but **must be explicitly ratified** — NOT silently. Documented in `virtual-device.md` + ADR-0045 §Consequences.
  - **A managed media source in the native FrameServer.** A `[GeneratedComInterface]`/`ComWrappers` COM server activated by the FrameServer's LocalService process may require AOT (like `VCamNetSampleSourceAOT`) — a runtime-dependent managed COM server in someone else's service process is fragile. A1 decides: managed-in-process vs a separate AOT source artifact.
  - **Win11-only + Build 22000.** On Win10 / an old Win11 build — `MFIsVirtualCameraTypeSupported` returns false; fail-fast with a clear error (`virtual_camera_unsupported_platform`), not silently.
  - **If the spike is red** (no way without a kernel driver / without unacceptable registration) — W11.2+ are frozen, the operator re-evaluates the phase. The plan allows this explicitly (honest-about-risk).

### Block A2: ADR — Windows virtual camera via the MF frame server, **video-only** (virtual mic out of scope)

- **Inputs:** A1 findings, phase-11.md §Context/§Scope, [ADR-0035](../adr/0035-source-confidentiality-face-blur.md) (the "optional producer-level feature" ADR format).
- **Reference:** in-repo `docs/adr/0036-*.md` (format), `docs/adr/README.md` (append-only index — **in this phase we do NOT edit the index/README per the task directive; we create the ADR file, but the index row is added by the implementation agent, not the plan**).
- **Implementation steps:** (1) `docs/adr/00NN-windows-virtual-camera-mf-frame-server.md` Status: Proposed (NN = the next free gapless number, dep. ADR-0041); (2) **Decision:** the virtual camera via Win11 `MFCreateVirtualCamera` (frame server, `MFVirtualCameraType_SoftwareCameraSource`), **video-only**; interop approach = the one chosen in A1 (CsWin32 / source-gen COM); the COM media-source requirement = per A1 (in-process managed vs a registered AOT). (3) **Out of scope + why:** a virtual mic (no MF equivalent; a signed kernel-mode audio driver is required — RizoCast does not ship it); a legacy DShow filter (against the portable ethos); an OBS-VirtualCam dependency (external); Win10/DShow-only-app reach. (4) **Consequences:** Win11-only (Build 22000+); if A1 confirmed admin registration — a one-time elevated install step (operator-ratified); app-compat best-effort (frame-server-aware apps see it, DShow-only ones do not).
- **Acceptance:** the ADR exists (Proposed); Status → Accepted at the gate; it explicitly lists video-only + the out-of-scope audio.

### Block A3: ADR — virtual-camera frame source = a localhost RTSP client of a device-mount `/devices/<name>` (no double hardware open)

- **Inputs:** A1 findings (transport), `RtspIngestPipeline.cs` (the ready localhost-`rtspsrc`-client of a device-mount), `RtspServerHost.cs` (`SetShared(true)` factory + `OnClientConnected` → `AcquireAsync(sourceId, "rtsp", sessionId)` refcount), [ADR-0011](../adr/0011-shared-source-capture-refcount.md), [ADR-0031](../adr/0031-per-consumer-kind-inter-channels.md), [ADR-0044](../adr/0044-multi-mount-rtsp-virtual-devices.md) (Phase 10 device-mounts, closed).
- **Reference (in-repo precedent):** `src/RizoCast.MediaCore.Receiver/Ingest/RtspIngestPipeline.cs` — the Receiver already builds a localhost `rtspsrc` of a device-mount (`rtsp[s]://host:rtspPort/devices/<name>`, scheme from secure-mode ADR-0055, `ReceiverConfig.BuildRtspUrl`), with a `pad-added`/`no-more-pads` flow and `MediaFactsResolved`. This is the exact precedent for B2. `RtspServerHost.OnClientConnected` shows that ANY TCP client of a device-mount becomes an `rtsp`-kind consumer via `_lifecycle.AcquireAsync(sourceId, "rtsp", sessionId)` (refcount per-pool-source — a device with N sources refcounts N producers); `SetShared(true)` guarantees that N clients of the same mount share the same producer pipelines → one hardware open per source.
    ```
    // The virtual camera = another localhost rtspsrc client of the same SetShared(true) device-mount:
    //   rtspsrc location=rtsp://127.0.0.1:<rtspPort>/devices/<name> protocols=tcp
    // → gst-rtsp-server's OnClientConnected → AcquireAsync(sourceId, "rtsp", "vcam-<name>") for EACH device source
    // → refcount++ on ALREADY-open producers (or opens, if it is the first consumer)
    // → NO second hardware open (ADR-0011 shared/ref-counted invariant; the same producers as VLC + Receiver).
    ```
- **Implementation steps:** (1) `docs/adr/0046-virtual-camera-frame-source-localhost-rtsp.md` Status: Proposed (verify the gap in README before creating). (2) **Decision:** frames for the virtual camera are pulled from the chosen device via a **localhost `rtspsrc`** of its `/devices/<name>` `SetShared(true)` mount → decode → `appsink`; the virtual camera is an ordinary `rtsp`-kind consumer → reuse the ADR-0011 refcount → **no double hardware open**. Uniform for any device (even a single source = a device with 1 video source). (3) **Alternatives rejected:** preview MJPEG (lossy JPEG, not a raw feed, latency; the device preview is now a composited+processed MJPEG ADR-0057 (d)); producer inter-channels (a new consumer kind + ADR-0031 1-writer-1-reader → a second reader deadlocks a late-join `SetState(PLAYING)`, like the Receiver-first preview hang 2026-05-25; plus it breaks device-mount uniformity). (4) **Consequences:** a localhost hop (loopback RTSP + decode) is the price; a device change (mount recycle ADR-0044) → the virtual camera reconnects the `rtspsrc` (the feed updates); the camera holds a refcount while enabled → the grace timer per ADR-0011 on disable.
- **Acceptance:** the ADR exists (Proposed); Status → Accepted at the gate; it explicitly references the ADR-0011 refcount-reuse + the ADR-0044 device-mount + the `RtspIngestPipeline` precedent as the no-double-open mechanism.

### Block A4: Contracts — `VirtualCamera?` block (enabled, deviceRef = device name, video-only) + `contracts.ts`

> **Naming:** the record is named `VirtualCameraConfig` / the field `VirtualCamera` — NOT `VirtualDevice`, because Phase 10 already took the record `VirtualDevice` (a composited device-on-`/devices/<name>`). Phase 11 is a virtual *camera* exposing an existing device outward into Windows.

- **Inputs:** `SourceConfig.cs` (the nullable-block precedent: `Instrumentation?` / `Confidentiality?` / `AudioPrivacy?`), `VirtualDevice.cs` (the existing record `VirtualDevice` + `DeviceListEntry` — not to be confused), `contracts.ts` (mirror), `SourceConfigDefaults.cs` (FirstRun seed).
- **Reference:** `src/RizoCast.Contracts/Source/SourceConfig.cs:69-86` — the exact shape of an optional-nullable block (`public AudioPrivacyConfig? AudioPrivacy { get; init; }` — non-`required`, nullable, XML-doc with "Optional in the contract / null = off / not a backward-compat shim"). The mirror — `contracts.ts:199-237` (`AudioPrivacyConfig` interface + `audioPrivacy?: AudioPrivacyConfig | null` field + normalize-to-default-off in `SettingsForm.tsx:100-101`). `deviceRef` is resolved against `SourceConfig.Devices` (`IReadOnlyList<VirtualDevice>`, `SourceConfig.cs:54`) → the mount `/devices/<name>` (`DeviceEndpoints.cs:100`).
- **Implementation steps:**
  1. **C# DTO** in `SourceConfig.cs`: add `public VirtualCameraConfig? VirtualCamera { get; init; }` (exactly per the `AudioPrivacy?` precedent — non-required, nullable, the same XML-doc pattern "null = the camera is not created; not a backward-compat shim"). New record:
      ```csharp
      /// <summary>
      /// Windows virtual camera (video-only) exposure of a chosen virtual <b>device</b>
      /// (<see cref="VirtualDevice"/> at <c>/devices/&lt;name&gt;</c>) via the Win11 Media
      /// Foundation frame-server (MFCreateVirtualCamera). <c>null</c> or
      /// <see cref="VirtualCameraConfig.Enabled"/> = <c>false</c> means no virtual camera is
      /// created (no MF registration, no localhost rtspsrc consumer). See ADR-0045 (video-only;
      /// virtual mic out of scope) + ADR-0046 (frame source = localhost RTSP client of a
      /// <c>/devices/&lt;name&gt;</c> mount → no double hardware open). Win11 Build 22000+ only.
      ///
      /// <para><b>Named <c>VirtualCamera</c>, not <c>VirtualDevice</c></b> — the latter already
      /// names the composited multi-source RTSP device (Phase 10, ADR-0044). This block is the
      /// OS-facing camera that re-exposes one such device.</para>
      ///
      /// <para><b>Optional in the contract.</b> Same standard new-field shape as
      /// <see cref="AudioPrivacy"/> — not a backward-compat shim under CLAUDE.md §"No
      /// backward-compatibility code". Not validated at save time (ADR-0010); an unresolvable
      /// <see cref="VirtualCameraConfig.DeviceRef"/> surfaces as <c>virtual_camera_device_unresolved</c>
      /// at camera start, an unsupported OS as <c>virtual_camera_register_failed</c>.</para>
      /// </summary>
      public VirtualCameraConfig? VirtualCamera { get; init; }

      public sealed record VirtualCameraConfig
      {
          /// <summary>Master switch. <c>false</c> (or a null parent block) = no virtual camera.</summary>
          public required bool Enabled { get; init; }

          /// <summary>
          /// Name of the virtual <see cref="VirtualDevice"/> (an entry of
          /// <see cref="SourceConfig.Devices"/>) whose <c>/devices/&lt;name&gt;</c> RTSP mount
          /// feeds the camera. Resolved to a localhost <c>rtspsrc</c> URL at camera start via the
          /// device list; unresolvable → <c>virtual_camera_device_unresolved</c> (loud, not silent).
          /// </summary>
          public required string DeviceRef { get; init; }

          /// <summary>
          /// Reserved video-only marker. Always <c>true</c> in Phase 11 (audio out of scope per
          /// ADR-0045). Present so the contract documents the constraint explicitly; a future
          /// audio phase would not reuse this flag (it needs a signed kernel driver — see ADR-0045).
          /// </summary>
          public bool VideoOnly { get; init; } = true;
      }
      ```
  2. **First-run seed:** `SourceConfigDefaults.FirstRun` → `VirtualCamera = null` (like `Confidentiality`/`AudioPrivacy` — the camera is off by default, the block is absent).
  3. **`contracts.ts` mirror:** add the `VirtualCameraConfig` interface + `virtualCamera?: VirtualCameraConfig | null` to `SourceConfig` (exactly per the `AudioPrivacyConfig` precedent — the same JSDoc pattern "Optional / normalize-to-default-off on load"):
      ```ts
      export interface VirtualCameraConfig {
        enabled: boolean;
        /** Name of the virtual device (SourceConfig.devices[].name) whose /devices/<name> RTSP mount feeds the camera. */
        deviceRef: string;
        /** Always true in Phase 11 — audio is out of scope (ADR-0045). */
        videoOnly: boolean;
      }
      // in SourceConfig: virtualCamera?: VirtualCameraConfig | null;
      ```
- **Acceptance:** `dotnet build` 0/0 (the DTO compiles, the seed is valid); `npm run build` green; the fields are consistent across C# ↔ ts ↔ (D1 contracts.md). `PUT /api/config` with `{ virtualCamera: { enabled: false, deviceRef: "", videoOnly: true } }` deserializes and is written atomically (full-document write, ADR-0010).

---

## Wave W11.2: MF virtual camera registration + frame feed

**Acceptance:** on Win11 with `virtualCamera.enabled=true` + a valid `deviceRef`, `Source.Host` brings up a "RizoCast" virtual camera into which a **live** frame of the chosen device flows (via a localhost `rtspsrc` on `/devices/<name>`); the camera = an `rtsp`-kind consumer (verify via `GET /api/capture/status` → `Lifecycle.Consumers["rtsp"]` count: with simultaneous VLC + virtual camera the hardware of each device source is open ONCE, refcount per-pool-source); disabling / config-recycle removes the camera and releases the refcount with the normal grace; `dotnet build` 0/0. (Visibility in a conferencing app — at the D2 gate, not here.)
**Blocks:** B1, B2.

### Block B1: MF virtual camera registration + lifetime

- **Inputs:** A1 (interop approach + COM-source decision), A2 (ADR), `RtspServerHost.cs` (the pattern of an `IHostedService` owning a native lifetime + GLib loop), [ADR-0028](../adr/0028-receiver-glib-main-loop-for-finalizer-drain.md) (MTA/loop discipline analogy).
- **Reference (Microsoft Learn — `IMFVirtualCamera::Start`/lifetime):** https://learn.microsoft.com/windows/win32/api/mfvirtualcamera/nf-mfvirtualcamera-imfvirtualcamera-start (fetched 2026-05-30) — `Start(IMFAsyncCallback*)` registers the camera; the async callback receives `MF_FRAMESERVER_VCAMEVENT_EXTENDED_SOURCE_START/STOP/INITIALIZE/UNINITIALIZE` events (when an app opened/closed the stream) — this is the signal of "when to actually start pushing frames" (the `rtspsrc` can be held in PAUSED until SOURCE_START to save resources):
    ```csharp
    // MfVirtualCameraHost (new project, [SupportedOSPlatform("windows10.0.22000")]):
    // 1. MTA: MF work-queues are MTA-only (Media Foundation and COM §Best Practices). NOT STA.
    //    Mark the owner thread [MTAThread] / CoInitializeEx(COINIT_MULTITHREADED).
    // 2. MFStartup(MF_VERSION, MFSTARTUP_LIGHT).
    // 3. MFIsVirtualCameraTypeSupported(SoftwareCameraSource) → false ⇒ virtual_camera_unsupported_platform fail-fast.
    // 4. MFCreateVirtualCamera(SoftwareCameraSource, lifetime, access, "RizoCast", "{CLSID}", null, 0, out vcam).
    //    lifetime: Session (dies with the process — preferred, no reboot litter if Source.Host crashes);
    //              System only if the operator wants persistence (a config knob — NOT in Phase 11 scope, default Session).
    //    access:   CurrentUser (no admin) if A1 showed it suffices; otherwise AllUsers + admin install.
    // 5. vcam.Start(asyncCallback) — now enumerable. The callback logs SOURCE_START/STOP.
    // 6. Shutdown path: vcam.Stop(); vcam.Remove() (if Session — redundant, but idempotent); vcam.Shutdown(); MFShutdown().
    ```
- **Reference (Microsoft Learn — MF + COM apartment):** https://learn.microsoft.com/windows/win32/medfound/media-foundation-and-com (fetched 2026-05-30) — `IMFMediaSource` is a cross-process proxy, **free-threaded/neutral**; the app works with MF from an **MTA** (`CoInitializeEx(COINIT_MULTITHREADED)`). Do NOT create the virtual camera on a UI thread (deadlock on the webcam-consent dialog for packaged apps; for our unpackaged host an MTA thread is correct anyway).
- **Implementation steps:**
  1. New project `src/RizoCast.MediaCore.VirtualDevice` (csproj TFM `net10.0-windows10.0.22000.0`, ref to `RizoCast.Contracts`, the interop package from A1). Does NOT reference `RizoCast.Source` (one-way direction, like MediaCore.Source).
  2. `MfVirtualCameraHost`: a dedicated **MTA** thread (analogous to `rzc-rtsp-main-loop`), owns the `IMFVirtualCamera` lifetime; `MFStartup`/`MFShutdown` paired; `MFIsVirtualCameraTypeSupported` preflight → `virtual_camera_register_failed`/`virtual_camera_unsupported_platform` fail-fast.
  3. **COM media-source sub-path (per A1):**
     - (a) **in-process managed source** (`[GeneratedComInterface] IMFMediaSource`/`IMFMediaStream`) — if A1 proved that the FrameServer activates it; the CLSID is registered session-scope.
     - (b) **registered AOT/native source** — if A1 showed it necessary; then B1 includes an elevated `regsvr32`-install step (documented in D1) + the bundle ships the source DLL outside user folders.
  4. The `IMFVirtualCamera.Start` callback catches `SOURCE_START`/`SOURCE_STOP` → toggles the B2 frame feed (PAUSED↔PLAYING) to save resources while no app has the camera open.
  5. **Lifecycle:** `VirtualCameraService : IHostedService` — `StartAsync` brings up the host iff `cfg.VirtualCamera?.Enabled == true`; subscribed to `ConfigChanged` (like `RtspServerHost`) → recycle on a `deviceRef`/toggle change (ADR-0019 orchestrator); `StopAsync` → `Stop/Remove/Shutdown`.
- **Acceptance:** on Win11 "RizoCast" appears in the Camera app when `virtualCamera.enabled=true`; disappears on disable/stop; `dotnet build` 0/0; on non-Win11 / Build<22000 → loud `virtual_camera_register_failed` (not silent).
- **Risk:** a managed COM source in the native FrameServer process (see A1 §Risk (b)) — if fragile, sub-path (b) with an AOT artifact; B1 is not blocked by the choice, but the bundle/install becomes more complex.

### Block B2: Frame feed — localhost `rtspsrc` of the chosen device (`/devices/<name>`) → decode → MF frame server

- **Inputs:** B1 (the media source receiving frames), A3 (ADR), A1 (transport candidate), **`RtspIngestPipeline.cs` (the ready precedent of a localhost-rtspsrc device-mount — we copy the element creation + pad-added/no-more-pads flow + URL building)**, `RtspServerHost.cs` (`SetShared(true)` mount — the server endpoint), gstreamer-sharp `AppSink` (already used in the Phase 4/5 bridges).
- **Reference (GStreamer appsink):** https://gstreamer.freedesktop.org/documentation/app/appsink.html (fetched 2026-05-30) — `emit-signals=true` + the `new-sample` signal (from the streaming thread); `max-buffers` + `leaky-type` (formerly `drop`) for a bounded queue; `sample.Buffer`/`sample.Caps` for extracting the frame:
    ```csharp
    // VirtualCameraFrameSource: one localhost rtspsrc consumer of the chosen device-mount.
    // Launch (conditional video-only — the camera is video; audio pads are ignored/not linked):
    //   rtspsrc location=rtsp://127.0.0.1:<rtspPort>/devices/<name> protocols=tcp latency=100 name=src
    //     src. ! rtp<av1|h264>depay ! <av1|h264>parse ! <decoder> ! videoconvert
    //         ! video/x-raw,format=NV12 ! appsink name=vsink emit-signals=true max-buffers=2 sync=false
    // Caps NV12 — the format preferred by MF frame-server consumers (VCamNetSample converts to NV12).
    var vsink = (Gst.App.AppSink)pipeline.GetByName("vsink");
    vsink.EmitSignals = true;
    vsink.NewSample += (_, _) =>
    {
        using var sample = vsink.PullSample();          // Gst.Sample (dispose → finalizer-drain, ADR-0028)
        if (sample is null) return;
        using var buffer = sample.Buffer;               // raw NV12 plane
        using var caps   = sample.Caps;                 // width/height/framerate/format
        if (buffer.Map(out var map, Gst.MapFlags.Read))
        {
            try { _mediaSource.PushFrame(map.DataPtr, (int)map.Size, /*pts from*/ buffer.Pts, caps); }
            finally { buffer.Unmap(map); }              // do NOT hold the map longer than the push — backpressure
        }
    };
    ```
- **Reference (transport across the process boundary — IMFCameraSyncObject):** https://learn.microsoft.com/windows/win32/api/mfvirtualcamera/nn-mfvirtualcamera-imfcamerasyncobject (search-surfaced 2026-05-30) — synchronization between the app managing the virtual camera and the media source; a candidate for a shared-memory ring + event sync (if A1 confirmed cross-process). The exact transport is finalized by A1; the plan documents the candidate (a shared MMF ring buffer + `IMFCameraSyncObject`/named event).
- **Implementation steps:**
  1. `VirtualCameraFrameSource` builds a localhost `rtspsrc` pipeline of the chosen device-mount (URL = `rtsp://127.0.0.1:<cfg.Rtsp.Port>/devices/<name>`; the mount is resolved from `deviceRef` against `SourceConfig.Devices` → `/devices/<name>`, like `DeviceEndpoints.cs:100`). **An unresolvable `deviceRef` → loud `virtual_camera_device_unresolved`** (not silent).
  2. depay/parse/decode by the device-output codec (`av1`/`h264` per-device, ADR-0057 (f)) → `videoconvert` → `video/x-raw,format=NV12` → `appsink`. Codecs are resolved via `pad-added`/`no-more-pads` (like `RtspIngestPipeline`), not from config (control-vs-media-plane invariant).
  3. `new-sample` → Map(READ) the buffer → push raw NV12 + caps + PTS into the B1 media source (an in-process direct call OR cross-process transport per A1).
  4. **Backpressure, not drop by default:** `max-buffers=2`, `sync=false`; if the consumer (MF) is slower — leaky-downstream (old frames are dropped — acceptable for a live camera, unlike recording). Consistent with CLAUDE.md "LL-DASH may drop; recording cannot" — the virtual camera is closer to the live-preview class.
  5. **A device change = recycle:** on a `deviceRef` change / device-recycle (Phase 10 ADR-0044) the localhost `rtspsrc` is rebuilt (the same `ConfigChanged`-orchestrator path as B1).
  6. **GLib MainLoop discipline:** a new process/thread with gstreamer-sharp **must** have a running MainLoop (CLAUDE.md §GLib MainLoop invariant / ADR-0028) — otherwise a leak of ~70 MB/min. The frame-source pipeline in Source.Host already lives under `RtspServerHost`'s loop; ensure our `rtspsrc`/`appsink` finalizers are drained by the same loop (Source.Host gets the loop for free via `RtspServerHost`).
- **Acceptance:** the Camera app shows a **live** frame of the chosen device (not a synthetic one); `GET /api/capture/status` → `Lifecycle.Consumers["rtsp"]` reflects both consumers (VLC + virtual camera), but the producers of each device source are open ONCE (no double open, ADR-0046/ADR-0011); a device change updates the feed after recycle; `dotnet build` 0/0.
- **Risk:** localhost-hop latency + decode CPU (the same price as Receiver ingest + Phase 10 composition); cross-process frame transport (if A1 cross-process) — the most fragile part; backpressure from a slow MF consumer must not wedge the producer (leaky-downstream protects it).

---

## Wave W11.3: UI — enable toggle + device picker

**Acceptance:** in SourceAdminClient Settings there is a "Virtual camera (Windows)" section with an enable toggle + a device picker (`deviceRef`, the list from `GET /api/devices`); saving writes the `virtualCamera` block; `npm run build` green; the form normalizes a null/missing block to default-off on load (like Confidentiality/AudioPrivacy).
**Blocks:** C1.

### Block C1: UI — enable toggle + device picker in Settings + `contracts.ts`

- **Inputs:** A4 (contracts.ts already has `VirtualCameraConfig`), `SettingsForm.tsx` (precedent: the `confidentiality.enabled` toggle around line 595, `audioPrivacy.enabled` ~707, normalize-to-default lines 97-101), `GET /api/devices` (the source of the device list for the picker — `DeviceListResponse`/`DeviceListEntry`, fields `.device.name`/`.runnable`).
- **Reference (in-repo precedent):** `clients/SourceAdminClient/src/pages/Settings/SettingsForm.tsx:581-722` — the privacy-section pattern: a `register('audioPrivacy.enabled')` checkbox + a conditional sub-block keyed off `watch('audioPrivacy.enabled')`; normalize in `useMemo`/load (`if (out.audioPrivacy == null) out.audioPrivacy = {...AUDIO_PRIVACY_DEFAULT}`). The device-list picker — a copy of the WebClient device picker from the Receiver↔device-mount workstream (`useSourceDevices` hook pattern), but against the Source-local `GET /api/devices` (SourceAdminClient is a local Source UI, not via the Receiver proxy).
    ```tsx
    // Defaults (mirror SourceConfigDefaults + the C# record), like AUDIO_PRIVACY_DEFAULT:
    const VIRTUAL_CAMERA_DEFAULT: VirtualCameraConfig = { enabled: false, deviceRef: '', videoOnly: true };
    // normalize on load:
    if (out.virtualCamera == null) out = { ...out, virtualCamera: { ...VIRTUAL_CAMERA_DEFAULT } };
    // UI:
    const vcamEnabled = watch('virtualCamera.enabled');
    // <input type="checkbox" {...register('virtualCamera.enabled')} />
    // {vcamEnabled && <select {...register('virtualCamera.deviceRef')}>{devices.map(d => <option value={d.device.name} disabled={!d.runnable}>...)}</select>}
    ```
- **Implementation steps:**
  1. If A4 did not yet add `VirtualCameraConfig` to `contracts.ts` — add it here (single-PR discipline: contracts.ts mirror).
  2. `VIRTUAL_CAMERA_DEFAULT` + normalize-to-default-off on load (exactly per `AUDIO_PRIVACY_DEFAULT`).
  3. New "Virtual camera (Windows)" section: a `register('virtualCamera.enabled')` checkbox; when enabled — a `<select {...register('virtualCamera.deviceRef')}>` with the device list (from `GET /api/devices`, `option value=d.device.name`, non-runnable — `disabled`). `videoOnly` — hidden/read-only `true` (audio out of scope, ADR-0045 — show an info note "video only").
  4. An info note in the section: "Win11 only; legacy DirectShow-only apps won't see it; audio not included (see docs)".
- **Acceptance:** `npm run build` green; the toggle + picker render; saving sends the `virtualCamera` block in `PUT /api/config`; a null block is normalized on load (no react-hook-form undefined-register crash).

---

## Wave W11.4: Docs + gate

**Acceptance:** a new `docs/virtual-device.md` (the filename from phase-11.md §Gate crit 6 — not renamed; Win11-only / video-only / app-compat matrix / audio-cable interop note); contracts.md / api.md / error-catalog / runtime-states / hardware-detection touch-points updated; a CLAUDE.md note (virtual camera = an RTSP-client consumer of a device-mount, video-only) — **the CLAUDE.md edit is made by the implementation agent at the gate, not the plan**; 2 ADRs → Accepted; `dotnet build` 0/0 + `npm run build` green; the operator host-smoke on Win11 is green.
**Blocks:** D1, D2.

### Block D1: Docs — `docs/virtual-device.md` + contracts/api/error-catalog/runtime-states/hardware-detection touch-points

- **Inputs:** A1 findings (admin/COM-registration reality), A2/A3 ADRs, A4 contracts, B1/B2 behaviour.
- **Reference:** in-repo `docs/contracts.md` §audioPrivacy / §confidentiality (the optional-block description format), `docs/error-catalog.md` (the error-code format), `docs/runtime-states.md` (consumer-kind lifecycle).
- **Implementation steps:**
  1. **New `docs/virtual-device.md`:**
     - Win11-only (Build 22000+), video-only, the `MFCreateVirtualCamera` frame-server model.
     - **App-compat matrix:** which applications see the MF frame-server camera (Camera app ✓, Teams ✓, frame-server-aware Electron ✓; legacy DShow-only apps ✗ — the list is recorded by the host-smoke at the gate).
     - **Install/registration reality (per A1):** if an admin COM source — describe the one-time elevated install step; if no-install — record that.
     - **Audio-cable interop NOTE as a non-deliverable:** "route RizoCast audio through an operator-installed virtual audio cable (e.g. VB-CABLE) + select it as a mic" — explicitly NOT a shipped feature, just an interop hint; a virtual mic requires a signed kernel driver (out of scope, ADR-0045).
     - **No double hardware open:** the virtual camera = an `rtsp`-kind consumer of a device-mount `/devices/<name>` (ADR-0046 + ADR-0044 + ADR-0011).
  2. **contracts.md:** §virtualCamera (mirror the C# DTO + contracts.ts; the "Optional / null = off" pattern like audioPrivacy; `deviceRef` = a device name).
  3. **api.md:** `PUT /api/config` accepts the `virtualCamera` block (full-document write); optionally `GET /api/virtual-camera/status` (if added — enabled/registered/deviceRef/frameSourceState).
  4. **error-catalog.md:** new codes `virtual_camera_register_failed` (MF create/start fail / unsupported platform) + `virtual_camera_device_unresolved` (`deviceRef` does not resolve to a `/devices/<name>` mount).
  5. **runtime-states.md:** the virtual camera = an `rtsp`-kind consumer of a device-mount in the refcount fan-out (consumer counts include `vcam-*`); the grace timer per ADR-0011 on disable.
  6. **hardware-detection.md:** touch-point — the virtual camera does NOT open new hardware (not a source); a mention that it is a consumer, not a capture device; `MFIsVirtualCameraTypeSupported` as a platform-capability preflight.
- **Acceptance:** `virtual-device.md` exists and is complete; cross-refs resolve; contracts.md ↔ contracts.ts ↔ C# DTO are consistent; the 2 new error codes are described; honest about admin/Win11/DShow limitation.

### Block D2: Gate prep / host-smoke (a Win11 conferencing app sees "RizoCast")

- **Inputs:** everything above; phase-11.md §Gate criteria.
- **Implementation steps:** (1) `dotnet build RizoCast.slnx` 0/0 + `npm run build` green; (2) full `pwsh build/publish-source.ps1` (+ the admin COM-source install step, if A1 confirmed) → the bundle runs on a clean Win11; (3) operator host-smoke: "RizoCast" enumerable in the Camera app + ≥1 conferencing app (record which: Teams/Slack/Zoom); the chosen device = what the camera shows; a device change updates the feed; `GET /api/capture/status` → `Lifecycle.Consumers["rtsp"]` reflects VLC + virtual camera, the source producers are open once; disabling → grace + release; (4) the DShow-only-app limitation + audio-out-of-scope are recorded in the gate report; (5) 2 ADRs → Accepted, `docs/adr/README.md` index rows + the CLAUDE.md "active phase" — the implementation agent.
- **Acceptance:** see phase-11.md §Gate criteria (6 items). **If A1 showed that the shippable path requires an admin install — the gate report explicitly notes it as an accepted compromise (operator-ratified), not silent.**
- **Risk:** app-compat — the real visibility in each application is empirical (frame-server adoption varies by version); recorded factually at the gate, not assumed.

---

## Verification (end-to-end)

- **Build:** `dotnet build RizoCast.slnx` 0/0 after each wave; `npm run build` (SourceAdminClient) green. (The new `net10.0-windows10.0.22000.0` project is the only one with a Windows TFM; the rest of the solution stays `net10.0`.)
- **A1 (W11.1) — feasibility-critical:** the spike creates an enumerable "RizoCast" in the Camera app with a synthetic frame; the interop approach + admin/COM-source reality + transport are recorded. **A red spike = the phase is re-evaluated BEFORE W11.2.**
- **B1 (W11.2):** "RizoCast" appears/disappears per `virtualCamera.enabled`; non-Win11 → loud `virtual_camera_register_failed`.
- **B2 (W11.2):** a live frame of the chosen device in the Camera app; `GET /api/capture/status` → the source producers are open ONCE with simultaneous VLC + virtual camera (no double open, ADR-0046/ADR-0044/ADR-0011); a device change updates the feed.
- **UI (W11.3):** toggle + device picker (from `GET /api/devices`); a null block is normalized; saving writes `virtualCamera`.
- **Gate (W11.4):** a Win11 conferencing app sees "RizoCast" (record which); audio honestly out of scope; the DShow limitation + admin install (if any) are documented; 2 ADRs Accepted.

## Sanity check

- Every phase-11.md task (A1..D2) has a block in a wave: A1/A2/A3/A4 → W11.1; B1/B2 → W11.2; C1 → W11.3; D1/D2 → W11.4. ✓ (4 waves, 9 blocks.) **NB: phase-11.md §Tasks uses the old "View" terminology (frozen scope-log from May 30) — this plan translates it into device terms (`/devices/<name>`, `deviceRef`, `VirtualCamera`-config); when closing, phase-11.md → phase-11.closed.md and the implementation agent updates its terms.**
- The feasibility spike A1 is front-loaded first and explicitly gates W11.2+. ✓
- Every external dependency has a Reference (fetched 2026-05-30): MFCreateVirtualCamera + IMFVirtualCamera + IMFVirtualCamera::Start + MF/COM apartment + IMFCameraSyncObject (Microsoft Learn); CsWin32 + ComWrappers source-gen (Microsoft Learn); GStreamer appsink (freedesktop); in-repo precedents (`SourceConfig.cs`, `VirtualDevice.cs`/`DeviceEndpoints.cs`, `contracts.ts`, `SettingsForm.tsx`, `RtspServerHost.cs`, **`RtspIngestPipeline.cs` — the localhost-rtspsrc device-mount precedent**). ✓
- Every block has an acceptance; risk blocks are marked. ✓
- ADRs are **named, not created**: ADR-0045 (MF frame server, video-only, virtual mic out of scope), ADR-0046 (frame source = localhost RTSP client of a device-mount, no double hardware open); the numbers are **confirmed free** (gap 0044→0047, verified 2026-06-18) — implementation checks the index before creating. ✓
- **Honest about risk:** the central unknown (a registered COM media source + admin/HKLM vs the portable-no-install ethos) is explicitly recorded in Assumptions + A1 §Risk + A2 ADR §Consequences; cross-process frame transport is the second unknown, left to A1. ✓
- NEITHER the master-tracker / CLAUDE.md / ADR files / ADR index is touched in this plan — ONLY this file was created. ✓
- Wave acceptance ≠ phase gate (W11.x = build-green / spike-resolved / camera-appears; gate = operator-ratified conferencing-app visibility on Win11). ✓
