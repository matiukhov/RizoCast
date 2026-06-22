# Playback device selector + device-name start — design

- Date: 2026-06-15
- Status: Approved (design) — pending implementation plan
- Area: Receiver WebClient (Playback) + Receiver runtime (start path) + Contracts
- Related: ADR-0044 (`/devices/<name>` multi-mount), ADR-0055 (`SourceLinkConfig` host/port redesign), follow-on workstream "Receiver ↔ device-mount ingest" (W3/C2 gate) — see `docs/master-tracker.md`.

## Problem

Phase 10 retired the single `/live` RTSP mount; Source now publishes one mount per virtual
device at `/devices/<name>` (ADR-0044). The Receiver still drove ingest from a persisted
`SourceLinkConfig.MountPoint`. With a first-run empty mount the Receiver targets
`rtsp://host:8554/` and Source answers `404 Not Found` → `rtsp_stream_timeout` (observed
2026-06-15). The operator also wants device selection to be a first-class, top-of-Playback
control — not buried in Settings → Advanced — and wants to see the selected device's media
parameters before starting.

## Goals

1. A device dropdown at the top of the Playback tab, populated from Source, first device
   selected by default.
2. Below the dropdown, a read-only panel of the selected device's parameters (RTSP URL,
   layout, output size, video/audio codecs + bitrates + fps + GOP, source counts, runnable).
3. **Nothing is persisted by the selection.** The chosen device travels to the Receiver only
   as a parameter of `POST /api/runtime/start`; the Receiver resolves the connection details
   live from Source.
4. `Start` is disabled when there are no devices or the selected device is not runnable.
5. `SourceLinkConfig.MountPoint` is removed entirely — mount is no longer a config concept on
   the Receiver.

## Non-goals

- No save-bar / auto-save / config-write for device selection (explicitly out).
- No multi-device parallel ingest (single device per run, unchanged).
- No Source-side changes (Source already exposes `GET /api/devices` + `/devices/<name>`).
- No unit tests (project policy, CLAUDE.md §Тесты). Verification = build + host-smoke.

## Architecture overview

```
WebClient (Playback)
  PlaybackDeviceBar  ──useSourceDevices()──▶  GET /api/source/devices (proxy)
        │ selection (deviceName) lifted to PlaybackPage
        ▼
  Start button ──POST /api/runtime/start { deviceName }──▶ Receiver
                                                              │
  ReceiverRuntimeOrchestrator.StartAsync(deviceName)         │
        ├─ _proxy.GetDevicesAsync()  ──▶ GET Source /api/devices
        ├─ resolve entry by name → mountPath (+ runnable gate)
        └─ ingest.StartAsync(mountPath) → BuildRtspUrl(secure, mountPath)
```

Control plane only — the resolved `mountPath` is a control-plane selection fact (ADR-0044),
not a media fact. Media facts continue to derive strictly from RTSP `DESCRIBE`/`SETUP`/`PLAY`
(CLAUDE.md §Control vs media plane).

## Frontend design

### New component: `PlaybackDeviceBar`
File: `clients/WebClient/src/pages/Playback/PlaybackDeviceBar.tsx`

- Props (controlled): `selectedName: string | null`, `onSelect(name: string): void`.
- Data: `useSourceDevices()` (`GET /api/source/devices`, already wired). `retry:false`,
  `staleTime` per the existing query — degrades gracefully when Source is unreachable.
- Renders:
  - A `<select>` over `devicesQuery.data.devices`, option label `device.name`, value
    `device.name`. Non-runnable devices render with a ` — not runnable` suffix (selectable so
    the operator can inspect params, but `Start` stays disabled — see gating).
  - A parameters panel for the selected entry, read-only, all fields from `DeviceListEntry`:
    - **RTSP URL** — built client-side `rtsp://{cfg.source.host}:{cfg.source.rtspPort}{mountPath}`
      (display only; the Receiver builds the authoritative URL server-side). Needs the
      Receiver config — read via `useReceiverConfig()` (already cached for Settings).
    - **Layout** (`computedLayout`: `1-up`/`2-up`/`2x2`), **Output** `width×height`.
    - **Video** — `device.video`: codec, `bitrateKbps`, `frameRateFps`, `gopSeconds`.
    - **Audio** — `device.audio`: codec, `bitrateKbps`.
    - **Sources** — `videoSourceIds.length` video, `audioSourceIds.length` audio.
    - **Runnable** badge — green when `runnable`, otherwise red with `missingFields` joined.
  - Empty/unreachable: when `devices` is empty, show a short "No devices on Source"
    notice and no params panel.

### Selection ownership
`selectedName` lives in `PlaybackPage` state (lifted) so both the bar and the Start button
read it.
- Default: on the first device-list load, if `selectedName` is null, set it to
  `devices[0]?.device.name ?? null` (first device, per operator). Re-resolve to a valid name
  if the current selection disappears from a refreshed list.

### `PlaybackPage` restructure
`PlaybackDeviceBar` must sit above all the existing conditional branches (Disconnected /
RuntimeNotRunning / DashNotAvailable / player). Wrap the current early-return logic into a
locally-computed `content` element and render:

```tsx
return (
  <>
    <PlaybackDeviceBar selectedName={selectedName} onSelect={setSelectedName} />
    {content}
  </>
);
```

No behavioural change to the player / mixer logic — only the surrounding render shape.

### Start gating + wiring
- `postRuntimeStart` / `useStartRuntime` gain a `deviceName: string` argument and POST it as
  the JSON body `{ deviceName }`.
- `RuntimeControls` (used only inside PlaybackPage's RuntimeNotRunning placeholder) gains two
  props: `deviceName: string | null` and `startDisabledReason: string | null`. The Start
  button is disabled when `deviceName` is null OR the selected device is not runnable OR there
  are no devices; the reason is surfaced as a small hint / tooltip. On click it passes
  `deviceName` to `startMut.mutate`.
- Error handling reuses `handleStartError`, extended with the two new codes
  (`device_not_found`, `device_not_runnable`) → actionable toasts.

### Settings cleanup
`clients/WebClient/src/pages/Settings/SettingsPage.tsx`:
- Remove the "Mount point (device)" `<select>`, the auto-select effect, the `useSourceDevices`
  import, and the `mountPoint` watch.
- Remove the mount from the Source-link contract usage. The Advanced `<details>` keeps API
  port + RTSP port only. The Source-link fieldset keeps Host.

## Backend design

### Contracts
`src/RizoCast.Contracts/Receiver/` — new request DTO:

```csharp
/// <summary>Body of POST /api/runtime/start. The virtual device whose /devices/<name>
/// mount the Receiver ingests for this run (ADR-0044). The mount is resolved live from
/// Source GET /api/devices — never persisted (no SourceLinkConfig.MountPoint).</summary>
public sealed record RuntimeStartRequest
{
    public required string DeviceName { get; init; }
}
```

Register `RuntimeStartRequest` in `RizoCastJsonContext`.

Remove `SourceLinkConfig.MountPoint` (the `required string MountPoint` property). Update
`BuildRtspUrl`:

```csharp
// Mount is supplied per-start (resolved from Source by device name), not stored.
public string BuildRtspUrl(bool secure, string mountPath)
{
    var mp = mountPath.StartsWith('/') ? mountPath : "/" + mountPath;
    return $"{(secure ? "rtsps" : "rtsp")}://{Host}:{RtspPort.ToString(CultureInfo.InvariantCulture)}{mp}";
}
```

Update `ReceiverConfigDefaults` (drop the MountPoint seed) and `SourceLinkConfig` XML-doc.

### Endpoint
`RuntimeEndpoints.Start` reads the JSON body as `RuntimeStartRequest`, validates a non-empty
`DeviceName` (400 + `device_name_required` when missing/blank), and calls
`orch.StartAsync(request.DeviceName, ct)`. Add catch arms for the new typed exceptions
(`DeviceNotFoundException` → 404, `DeviceNotRunnableException` → 409).

### Orchestrator
`ReceiverRuntimeOrchestrator.StartAsync(string deviceName, CancellationToken)`:
- In the **ConnectSource** step (after the runtime-status probe), call
  `_proxy.GetDevicesAsync(ct)`.
- Find the `DeviceListEntry` whose `Device.Name == deviceName`:
  - none → `throw new DeviceNotFoundException(deviceName)`.
  - not `Runnable` → `throw new DeviceNotRunnableException(deviceName, entry.MissingFields)`.
- Capture `entry.MountPath`; pass it to `_ingest.StartAsync(mountPath, ct)`.

`RestartAsync` carries the same `deviceName` through (the in-flight session's device).

### Ingest
`IRtspIngestPipeline.StartAsync(string mountPath, CancellationToken)` + impl
`RtspIngestPipeline`:
- The start-begin log and `ConfigureRtspsrc` call `cfg.Source.BuildRtspUrl(secure, mountPath)`
  with the passed mount instead of the (removed) config field.

### Error codes
Add to `ErrorCodes` + `docs/error-catalog.md`:
- `device_name_required` (400) — start body missing/blank device name.
- `device_not_found` (404) — no device with that name on Source.
- `device_not_runnable` (409) — device exists but is not runnable (carries `missingFields`).

Typed exceptions mirror the existing `ReceiverRuntimeException` pattern.

## Edge cases

- **Source unreachable at start** → `GetDevicesAsync` throws `SourceUnreachableException` →
  existing 502 `source_unreachable` path (unchanged).
- **Selected device disappears between list load and Start** → `device_not_found` at start;
  the WebClient toasts and the operator re-picks (the list query refetches on staleness).
- **No devices** → Start disabled client-side; server still defends with
  `device_name_required`/`device_not_found`.
- **Non-runnable selected for inspection** → params panel shows the red badge +
  `missingFields`; Start disabled.
- **TLS/secure mode** → unchanged; `BuildRtspUrl(secure, mountPath)` keeps deriving the
  `rtsp`/`rtsps` scheme from `cfg.Tls != null`.

## Verification (no unit tests)

- `dotnet build` of the touched projects → `0 Warning(s) 0 Error(s)`.
- `tsc` + `vite build` of WebClient → 0 errors.
- Host-smoke:
  1. Source with ≥1 runnable device, Receiver started. Open Playback → first device selected,
     params panel populated, RTSP URL correct.
  2. Click Start → runtime starts, LL-DASH plays the device mount (no 404).
  3. Switch device while idle, Start the other → plays the other mount.
  4. Source with zero devices → dropdown empty, Start disabled.
  5. Pick a non-runnable device → Start disabled, red badge + missingFields shown.
- This also satisfies the follow-on workstream W3/C2 operator gate (device-mount ingest).

## Files touched

Frontend:
- `clients/WebClient/src/pages/Playback/PlaybackDeviceBar.tsx` (new)
- `clients/WebClient/src/pages/Playback/PlaybackPage.tsx` (render restructure + selection state)
- `clients/WebClient/src/components/RuntimeControls.tsx` (deviceName prop + gating + error codes)
- `clients/WebClient/src/api/queries.ts` + `client.ts` (`postRuntimeStart(deviceName)`)
- `clients/WebClient/src/api/contracts.ts` (drop `mountPoint` from the Source-link mirror; add `RuntimeStartRequest` mirror if needed)
- `clients/WebClient/src/pages/Settings/SettingsPage.tsx` (remove device picker + mount field)
- WebClient CSS (device-bar styling)

Backend:
- `src/RizoCast.Contracts/Receiver/ReceiverConfig.cs` (remove `MountPoint`, change `BuildRtspUrl`)
- `src/RizoCast.Contracts/Receiver/RuntimeStartRequest.cs` (new)
- `src/RizoCast.Contracts/Json/RizoCastJsonContext.cs` (register new DTO)
- `src/RizoCast.Contracts/Errors/ErrorCodes.cs` + `docs/error-catalog.md` (3 codes)
- `src/RizoCast.Receiver/Api/RuntimeEndpoints.cs` (parse body + catch arms)
- `src/RizoCast.Receiver/Runtime/ReceiverRuntimeOrchestrator.cs` (deviceName resolve)
- `src/RizoCast.Receiver/Runtime/ReceiverRuntimeExceptions.cs` (2 new exceptions)
- `src/RizoCast.Receiver/Config/ReceiverConfigDefaults.cs` (drop MountPoint seed)
- `src/RizoCast.MediaCore.Receiver/Ingest/IRtspIngestPipeline.cs` + `RtspIngestPipeline.cs` (mount param)

Docs:
- `docs/api.md` (start body), `docs/contracts.md` (SourceLinkConfig minus MountPoint + RuntimeStartRequest), `docs/error-catalog.md`, CLAUDE.md if an invariant shifts (mount-resolution-at-start note).
