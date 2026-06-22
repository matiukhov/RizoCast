# Playback device selector + device-name start — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Put a virtual-device dropdown + parameter panel at the top of the Receiver Playback tab; `POST /api/runtime/start` carries the chosen device name, and the Receiver resolves the `/devices/<name>` mount live from Source — `SourceLinkConfig.MountPoint` is removed.

**Architecture:** WebClient lists devices from the existing proxied `GET /api/source/devices`, selects the first by default (ephemeral — nothing persisted), and posts `{ deviceName }` on Start. The orchestrator resolves the device → mount path from Source and passes it to the RTSP ingest pipeline, which builds the URL with that mount. Control plane only; media facts still come from RTSP.

**Tech Stack:** .NET 10 / ASP.NET Core minimal APIs, gstreamer-sharp (Receiver ingest), React 19 + Vite + TypeScript (WebClient), `@tanstack/react-query`.

**Project policy — NO UNIT TESTS** (CLAUDE.md §Tests, operator directive). Each task is verified by a clean **build** (`dotnet build` / `npm run build`) and the final **operator host-smoke** (Task 9). The plan's "verify" steps are build runs, not unit tests.

**Spec:** `docs/superpowers/specs/2026-06-15-playback-device-selector-design.md`

---

## File Structure

Backend (resolve-at-start):
- `src/RizoCast.Contracts/Receiver/RuntimeStartRequest.cs` — **new** start-body DTO `{ DeviceName }`.
- `src/RizoCast.Contracts/Json/RizoCastJsonContext.cs` — register the new DTO.
- `src/RizoCast.Contracts/Errors/ErrorCodes.cs` — `device_not_found` + `device_name_required` (`device_not_runnable` already exists).
- `src/RizoCast.Receiver/Runtime/ReceiverRuntimeExceptions.cs` — `DeviceNotFoundException` + `DeviceNotRunnableException`.
- `src/RizoCast.Contracts/Receiver/ReceiverConfig.cs` — `BuildRtspUrl(bool, string)` overload; later **remove** `MountPoint` + the 1-arg overload.
- `src/RizoCast.Receiver/Api/RuntimeEndpoints.cs` — parse start/restart body, new catch arms.
- `src/RizoCast.Receiver/Runtime/ReceiverRuntimeOrchestrator.cs` — `StartAsync(deviceName)` resolves mount from Source.
- `src/RizoCast.MediaCore.Receiver/Ingest/IRtspIngestPipeline.cs` + `RtspIngestPipeline.cs` — `StartAsync(mountPath, …)`.
- `src/RizoCast.Receiver/Config/ReceiverConfigDefaults.cs` — drop the MountPoint seed.

Frontend (Playback selector):
- `clients/WebClient/src/pages/Playback/PlaybackDeviceBar.tsx` — **new** dropdown + params panel.
- `clients/WebClient/src/pages/Playback/PlaybackPage.tsx` — selection state, render bar above content, gate Start.
- `clients/WebClient/src/components/RuntimeControls.tsx` — `deviceName` + gating + 2 error codes.
- `clients/WebClient/src/api/client.ts` + `queries.ts` — `postRuntimeStart(deviceName)`.
- `clients/WebClient/src/api/contracts.ts` — drop `mountPoint` from the `SourceLinkConfig` mirror.
- `clients/WebClient/src/pages/Settings/SettingsPage.tsx` — remove device picker + mount field.
- `clients/WebClient/src/index.css` — device-bar styling.

Docs:
- `docs/api.md`, `docs/contracts.md`, `docs/error-catalog.md`, `CLAUDE.md`.

**Build commands** (used throughout):
- Backend: `dotnet build src/Receiver.Host/Receiver.Host.csproj -c Debug --nologo -v q` (transitively builds Contracts + MediaCore.Receiver + Receiver).
- Frontend: `cd clients/WebClient && npm run build` (`tsc -b && vite build`).

---

## Task 1: Backend — additive contracts, error codes, exceptions, BuildRtspUrl overload

**Files:**
- Create: `src/RizoCast.Contracts/Receiver/RuntimeStartRequest.cs`
- Modify: `src/RizoCast.Contracts/Json/RizoCastJsonContext.cs`
- Modify: `src/RizoCast.Contracts/Errors/ErrorCodes.cs`
- Modify: `src/RizoCast.Receiver/Runtime/ReceiverRuntimeExceptions.cs`
- Modify: `src/RizoCast.Contracts/Receiver/ReceiverConfig.cs`

All changes here are **additive** — the solution still builds with the old `MountPoint`/`BuildRtspUrl(bool)` intact.

- [ ] **Step 1: Create the start-request DTO**

Create `src/RizoCast.Contracts/Receiver/RuntimeStartRequest.cs`:

```csharp
namespace RizoCast.Contracts.Receiver;

/// <summary>
/// Body of <c>POST /api/runtime/start</c> (and <c>/restart</c>). Names the virtual device whose
/// <c>/devices/&lt;name&gt;</c> mount the Receiver ingests for this run (ADR-0044). The mount is
/// resolved LIVE from Source <c>GET /api/devices</c> at start — it is NEVER persisted (there is no
/// <c>SourceLinkConfig.MountPoint</c>). Control-plane selection only; media facts still derive from
/// RTSP (CLAUDE.md §Control vs media plane).
/// </summary>
public sealed record RuntimeStartRequest
{
    /// <summary>The <see cref="VirtualDevice.Name"/> (= RTSP mount segment) to ingest. Required, non-blank.</summary>
    public required string DeviceName { get; init; }
}
```

- [ ] **Step 2: Register the DTO in the JSON source-gen context**

In `src/RizoCast.Contracts/Json/RizoCastJsonContext.cs`, after the line
`[JsonSerializable(typeof(ReceiverConfig))]` (around line 62), add:

```csharp
[JsonSerializable(typeof(RuntimeStartRequest))]
```

- [ ] **Step 3: Add the two new error codes**

In `src/RizoCast.Contracts/Errors/ErrorCodes.cs`, next to the existing
`public const string DeviceNotRunnable = "device_not_runnable";` (around line 180), add:

```csharp
    /// <summary>400 · Receiver <c>runtime/start</c> body missing or blank <c>deviceName</c>. The WebClient
    /// always sends the selected device; a blank value is a client bug or a hand-rolled request.</summary>
    public const string DeviceNameRequired = "device_name_required";

    /// <summary>404 · Receiver <c>runtime/start</c>: no virtual device with the requested name exists on Source
    /// (renamed/removed between list load and Start). The operator re-picks from the refreshed list.</summary>
    public const string DeviceNotFound = "device_not_found";
```

- [ ] **Step 4: Add the two runtime exceptions**

In `src/RizoCast.Receiver/Runtime/ReceiverRuntimeExceptions.cs`, append before the closing of the
file (after `BranchStartupTimeoutException`):

```csharp
/// <summary>
/// <c>runtime/start</c> named a virtual device that Source's <c>GET /api/devices</c> does not list
/// (renamed/removed since the WebClient loaded the list). Maps to 404 +
/// <see cref="ErrorCodes.DeviceNotFound"/>.
/// </summary>
public sealed class DeviceNotFoundException : ReceiverRuntimeException
{
    public DeviceNotFoundException(string deviceName)
        : base(ErrorCodes.DeviceNotFound,
            $"Source has no virtual device named '{deviceName}'. Pick an existing device and retry.")
    {
        DeviceName = deviceName;
    }

    public string DeviceName { get; }
}

/// <summary>
/// <c>runtime/start</c> named a device that exists on Source but is not runnable (an unresolved cell
/// source, out-of-range quadrant, …). Maps to 409 + <see cref="ErrorCodes.DeviceNotRunnable"/>; carries
/// the dotted <c>missingFields</c> reasons for the operator-facing message.
/// </summary>
public sealed class DeviceNotRunnableException : ReceiverRuntimeException
{
    public DeviceNotRunnableException(string deviceName, System.Collections.Generic.IReadOnlyList<string> missingFields)
        : base(ErrorCodes.DeviceNotRunnable,
            $"Device '{deviceName}' is not runnable on Source: {string.Join(", ", missingFields)}")
    {
        DeviceName = deviceName;
        MissingFields = missingFields;
    }

    public string DeviceName { get; }
    public System.Collections.Generic.IReadOnlyList<string> MissingFields { get; }
}
```

- [ ] **Step 5: Add the mount-parameterised `BuildRtspUrl` overload**

In `src/RizoCast.Contracts/Receiver/ReceiverConfig.cs`, add this overload right after the existing
`BuildRtspUrl(bool secure)` method (keep the old one for now — Task 3 removes it):

```csharp
    /// <summary>
    /// Effective Source RTSP URL for an explicit mount path resolved per-start from Source by device
    /// name (ADR-0044) — the mount is NOT stored in config. Scheme = <c>rtsps</c> iff
    /// <paramref name="secure"/>; else <c>rtsp</c>. Mount normalized to a leading slash.
    /// </summary>
    public string BuildRtspUrl(bool secure, string mountPath)
    {
        var mp = mountPath.StartsWith('/') ? mountPath : "/" + mountPath;
        return $"{(secure ? "rtsps" : "rtsp")}://{Host}:{RtspPort.ToString(CultureInfo.InvariantCulture)}{mp}";
    }
```

- [ ] **Step 6: Build**

Run: `dotnet build src/Receiver.Host/Receiver.Host.csproj -c Debug --nologo -v q`
Expected: `Build succeeded. 0 Warning(s) 0 Error(s)`

- [ ] **Step 7: Commit**

```bash
git add src/RizoCast.Contracts/Receiver/RuntimeStartRequest.cs src/RizoCast.Contracts/Json/RizoCastJsonContext.cs src/RizoCast.Contracts/Errors/ErrorCodes.cs src/RizoCast.Receiver/Runtime/ReceiverRuntimeExceptions.cs src/RizoCast.Contracts/Receiver/ReceiverConfig.cs
git commit -m "feat(receiver): device-name start contracts — RuntimeStartRequest + error codes + BuildRtspUrl(mount) overload"
```

---

## Task 2: Backend — resolve device→mount at start and pass to ingest

**Files:**
- Modify: `src/RizoCast.MediaCore.Receiver/Ingest/IRtspIngestPipeline.cs`
- Modify: `src/RizoCast.MediaCore.Receiver/Ingest/RtspIngestPipeline.cs`
- Modify: `src/RizoCast.Receiver/Runtime/ReceiverRuntimeOrchestrator.cs`
- Modify: `src/RizoCast.Receiver/Api/RuntimeEndpoints.cs`

All call sites land together so the build stays green; the old `MountPoint`/`BuildRtspUrl(bool)` are now unused (removed in Task 3).

- [ ] **Step 1: Add the mount parameter to the ingest interface**

In `src/RizoCast.MediaCore.Receiver/Ingest/IRtspIngestPipeline.cs`, change the `StartAsync` signature
(around line 52) from:

```csharp
    Task StartAsync(CancellationToken cancellationToken = default);
```

to:

```csharp
    /// <param name="mountPath">The <c>/devices/&lt;name&gt;</c> mount resolved per-start from Source by
    /// device name (ADR-0044). The URL is built from <c>SourceLinkConfig</c> host/port + this mount.</param>
    Task StartAsync(string mountPath, CancellationToken cancellationToken = default);
```

- [ ] **Step 2: Thread the mount through the ingest implementation**

In `src/RizoCast.MediaCore.Receiver/Ingest/RtspIngestPipeline.cs`:

(a) Change the method signature `public async Task StartAsync(CancellationToken cancellationToken = default)`
to `public async Task StartAsync(string mountPath, CancellationToken cancellationToken = default)`.

(b) Replace the start-begin log's URL argument (around line 202) from
`state: cfg.Source.BuildRtspUrl(cfg.Tls != null),` to:

```csharp
                state: cfg.Source.BuildRtspUrl(cfg.Tls != null, mountPath),
```

(c) Pass the mount into `ConfigureRtspsrc`. Change the call (around line 215)
`ConfigureRtspsrc(rtspsrc, cfg);` to `ConfigureRtspsrc(rtspsrc, cfg, mountPath);` and update the helper
signature + its `location` line (around line 361-366):

```csharp
    private static void ConfigureRtspsrc(Element rtspsrc, ReceiverConfig cfg, string mountPath)
    {
        // Secure-mode flag (ADR-0055): drives BOTH the built URL scheme and the rtspsrc TLS
        // trust below. One denominator — no hand-typed rtsps:// scheme.
        var secure = cfg.Tls != null;
        rtspsrc.Prop("location", cfg.Source.BuildRtspUrl(secure, mountPath));
```

(Keep the rest of `ConfigureRtspsrc` unchanged; only the signature, the `secure` local if it already
exists is reused, and the `location` line change.)

- [ ] **Step 3: Resolve the device in the orchestrator**

In `src/RizoCast.Receiver/Runtime/ReceiverRuntimeOrchestrator.cs`:

(a) Add `using System.Linq;` to the using block at the top.

(b) Change `StartAsync(CancellationToken cancellationToken)` to
`StartAsync(string deviceName, CancellationToken cancellationToken)`.

(c) In the **ConnectSource** step, after the existing
`var srcStatus = await _proxy.GetRuntimeStatusAsync(cancellationToken).ConfigureAwait(false);`
line, insert the device resolution:

```csharp
            // Resolve the operator-selected device → its /devices/<name> mount, LIVE from Source
            // (ADR-0044). Control-plane only; the mount is never persisted (no SourceLinkConfig.MountPoint).
            // Media facts still derive from RTSP DESCRIBE/SETUP/PLAY (CLAUDE.md §Control vs media plane).
            var devices = await _proxy.GetDevicesAsync(cancellationToken).ConfigureAwait(false);
            var deviceEntry = devices.Devices.FirstOrDefault(d => d.Device.Name == deviceName)
                ?? throw new DeviceNotFoundException(deviceName);
            if (!deviceEntry.Runnable)
            {
                throw new DeviceNotRunnableException(deviceName, deviceEntry.MissingFields);
            }
            var mountPath = deviceEntry.MountPath;
```

(d) Change the RtspDiscover step's ingest call (around line 152) from
`await _ingest.StartAsync(cancellationToken).ConfigureAwait(false);` to:

```csharp
            await _ingest.StartAsync(mountPath, cancellationToken).ConfigureAwait(false);
```

(e) Change `RestartAsync(CancellationToken cancellationToken)` to
`RestartAsync(string deviceName, CancellationToken cancellationToken)` and forward the name to the inner
Start: change `await StartAsync(cancellationToken).ConfigureAwait(false);` to
`await StartAsync(deviceName, cancellationToken).ConfigureAwait(false);`.

- [ ] **Step 4: Parse the body + map new exceptions in the endpoint**

In `src/RizoCast.Receiver/Api/RuntimeEndpoints.cs`, replace the `Start` method with (adds the body param,
the blank-name guard, and the two new catch arms — everything else preserved):

```csharp
    private static async Task<IResult> Start(
        RuntimeStartRequest request,
        ReceiverRuntimeOrchestrator orch,
        ILogger<ReceiverRuntimeOrchestrator> logger,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.DeviceName))
        {
            return ErrorResults.Json(ErrorCodes.DeviceNameRequired,
                "POST /api/runtime/start requires a non-empty 'deviceName'.", statusCode: 400);
        }
        try
        {
            await orch.StartAsync(request.DeviceName, cancellationToken).ConfigureAwait(false);
            return Results.Json(new { state = "running" }, statusCode: 202);
        }
        catch (ReceiverAlreadyRunningException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (DeviceNotFoundException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 404);
        }
        catch (DeviceNotRunnableException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (NoUsableBranchException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (RecordingRootMissingException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (DashRootMissingException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (ReceiverInvalidTransitionException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (BranchStartupTimeoutException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 500);
        }
        catch (SourceUnreachableException ex)
        {
            return ErrorResults.Json(ErrorCodes.SourceUnreachable, ex.Message, statusCode: 502);
        }
        catch (HttpRequestException ex)
        {
            return ErrorResults.Json(ErrorCodes.SourceRuntimeFailed, ex.Message, statusCode: 502);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "runtime/start: unexpected failure");
            return ErrorResults.Json(ErrorCodes.InternalError, $"{ex.GetType().Name}: {ex.Message}", statusCode: 500);
        }
    }
```

Also update `Restart` to accept the body and forward the name. Change its signature + the orchestrator
call, and add the two new catch arms (place them right after the `ReceiverAlreadyRunningException` arm):

```csharp
    private static async Task<IResult> Restart(
        RuntimeStartRequest request,
        ReceiverRuntimeOrchestrator orch,
        ILogger<ReceiverRuntimeOrchestrator> logger,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.DeviceName))
        {
            return ErrorResults.Json(ErrorCodes.DeviceNameRequired,
                "POST /api/runtime/restart requires a non-empty 'deviceName'.", statusCode: 400);
        }
        try
        {
            await orch.RestartAsync(request.DeviceName, cancellationToken).ConfigureAwait(false);
            return Results.Json(new { state = "running" }, statusCode: 202);
        }
        catch (ReceiverAlreadyRunningException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (DeviceNotFoundException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 404);
        }
        catch (DeviceNotRunnableException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (NoUsableBranchException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (RecordingRootMissingException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (DashRootMissingException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (SourceUnreachableException ex)
        {
            return ErrorResults.Json(ErrorCodes.SourceUnreachable, ex.Message, statusCode: 502);
        }
        catch (HttpRequestException ex)
        {
            return ErrorResults.Json(ErrorCodes.SourceRuntimeFailed, ex.Message, statusCode: 502);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "runtime/restart: unexpected failure");
            return ErrorResults.Json(ErrorCodes.InternalError, $"{ex.GetType().Name}: {ex.Message}", statusCode: 500);
        }
    }
```

Add `using RizoCast.Contracts.Receiver;` to the file's using block if not already present (needed for
`RuntimeStartRequest`).

- [ ] **Step 5: Build**

Run: `dotnet build src/Receiver.Host/Receiver.Host.csproj -c Debug --nologo -v q`
Expected: `Build succeeded. 0 Warning(s) 0 Error(s)`

- [ ] **Step 6: Commit**

```bash
git add src/RizoCast.MediaCore.Receiver/Ingest/IRtspIngestPipeline.cs src/RizoCast.MediaCore.Receiver/Ingest/RtspIngestPipeline.cs src/RizoCast.Receiver/Runtime/ReceiverRuntimeOrchestrator.cs src/RizoCast.Receiver/Api/RuntimeEndpoints.cs
git commit -m "feat(receiver): runtime/start resolves device-name to mount via Source, threads to ingest"
```

---

## Task 3: Backend — remove `MountPoint` (dead config) + the 1-arg `BuildRtspUrl`

**Files:**
- Modify: `src/RizoCast.Contracts/Receiver/ReceiverConfig.cs`
- Modify: `src/RizoCast.Receiver/Config/ReceiverConfigDefaults.cs`

- [ ] **Step 1: Confirm no remaining references**

Run a grep so the removal can't break a hidden caller:
`git grep -n "MountPoint" -- "src/**/*.cs"` and `git grep -n "BuildRtspUrl(" -- "src/**/*.cs"`

Expected after Task 2: the only `MountPoint` hits are the `SourceLinkConfig.MountPoint` definition + the
`ReceiverConfigDefaults` seed; the only `BuildRtspUrl(` hits are the two overloads' definitions and the
single 2-arg call in `RtspIngestPipeline`. If anything else references the 1-arg `BuildRtspUrl(bool)` or
`MountPoint`, STOP and update it to the device-name path before deleting.

- [ ] **Step 2: Remove `MountPoint` and the 1-arg overload**

In `src/RizoCast.Contracts/Receiver/ReceiverConfig.cs`:
- Delete the `MountPoint` property (the `public required string MountPoint { get; init; }` line + its
  `<summary>` doc, around line 87-88).
- Delete the 1-arg `BuildRtspUrl(bool secure)` method (the one whose body reads `MountPoint`, around
  line 101-110). Keep the 2-arg overload added in Task 1.

- [ ] **Step 3: Remove the MountPoint seed from defaults**

In `src/RizoCast.Receiver/Config/ReceiverConfigDefaults.cs`, delete the `MountPoint = "",` line
(around line 62) inside the `Source = new SourceLinkConfig { … }` initializer, and trim the now-stale
sentence about the mount from the surrounding comment (the `// Empty by default — Phase 10 retired …`
block at lines 57-61) — replace that comment block with:

```csharp
            // Mount is NOT stored: each run targets a device by name (POST /api/runtime/start),
            // and the Receiver resolves the /devices/<name> mount live from Source (ADR-0044).
```

Also update the class-level `<summary>` sentence that mentions "The mount is left empty by default …
the WebClient Settings picker auto-selects the first runnable device into the mount" to reflect that the
mount is now resolved per-start from the device name (remove the picker/auto-select claim).

- [ ] **Step 4: Build**

Run: `dotnet build src/Receiver.Host/Receiver.Host.csproj -c Debug --nologo -v q`
Expected: `Build succeeded. 0 Warning(s) 0 Error(s)`

- [ ] **Step 5: Commit**

```bash
git add src/RizoCast.Contracts/Receiver/ReceiverConfig.cs src/RizoCast.Receiver/Config/ReceiverConfigDefaults.cs
git commit -m "refactor(receiver): remove SourceLinkConfig.MountPoint — mount resolved per-start by device name"
```

---

## Task 4: Frontend — `PlaybackDeviceBar` component + styles

**Files:**
- Create: `clients/WebClient/src/pages/Playback/PlaybackDeviceBar.tsx`
- Modify: `clients/WebClient/src/index.css`

- [ ] **Step 1: Create the component**

Create `clients/WebClient/src/pages/Playback/PlaybackDeviceBar.tsx`:

```tsx
import { useEffect } from 'react';
import { useReceiverConfig, useSourceDevices } from '../../api/queries';
import type { DeviceListEntry } from '../../api/contracts';

/**
 * Top-of-Playback virtual-device selector + read-only parameter panel. Lists the Source's
 * configured virtual devices (proxied GET /api/source/devices — control-plane, ADR-0044) and shows
 * the selected device's media parameters. Selection is EPHEMERAL — nothing is persisted; the chosen
 * device name travels to the Receiver only as the POST /api/runtime/start body, where the mount is
 * resolved live from Source (no SourceLinkConfig.MountPoint). The first device is selected by default.
 * When Source has no devices the panel shows a notice and Start is disabled (gated in PlaybackPage).
 */
export function PlaybackDeviceBar({
  selectedName,
  onSelect,
}: {
  selectedName: string | null;
  onSelect: (name: string) => void;
}): React.JSX.Element {
  const devicesQuery = useSourceDevices();
  const { data: cfg } = useReceiverConfig();
  const devices = devicesQuery.data?.devices ?? [];

  // Default-select the first device once the list loads (operator: first device by default).
  // Re-resolve if the current selection vanished from a refreshed list. Guarded on identity so it
  // doesn't loop on react-query's stable data reference.
  useEffect(() => {
    if (devices.length === 0) return;
    const stillThere = selectedName !== null && devices.some((d) => d.device.name === selectedName);
    if (!stillThere) onSelect(devices[0].device.name);
  }, [devices, selectedName, onSelect]);

  const selected: DeviceListEntry | undefined = devices.find((d) => d.device.name === selectedName);

  return (
    <section className="device-bar">
      <label className="device-bar__pick">
        Virtual device
        <select
          value={selectedName ?? ''}
          disabled={devices.length === 0}
          onChange={(e) => onSelect(e.target.value)}
        >
          {devices.length > 0 ? (
            devices.map((d) => (
              <option key={d.device.name} value={d.device.name}>
                {d.device.name}{d.runnable ? '' : ' — not runnable'}
              </option>
            ))
          ) : (
            <option value="">— no devices on Source —</option>
          )}
        </select>
      </label>
      {devicesQuery.isError && (
        <small className="dim">Source device list unavailable (Source unreachable).</small>
      )}
      {selected && (
        <DeviceParams
          entry={selected}
          host={cfg?.source.host ?? '127.0.0.1'}
          rtspPort={cfg?.source.rtspPort ?? 8554}
        />
      )}
    </section>
  );
}

/** Read-only parameter grid for the selected device — all fields from the DeviceListEntry (media-plane
 *  config the Source already returns). The RTSP URL is composed for display only; the authoritative URL
 *  is built server-side at start. */
function DeviceParams({
  entry,
  host,
  rtspPort,
}: {
  entry: DeviceListEntry;
  host: string;
  rtspPort: number;
}): React.JSX.Element {
  const d = entry.device;
  const rtspUrl = `rtsp://${host}:${rtspPort}${entry.mountPath}`;
  return (
    <dl className="device-params">
      <div><dt>Mount</dt><dd><code>{rtspUrl}</code></dd></div>
      <div><dt>Layout</dt><dd>{entry.computedLayout}</dd></div>
      <div><dt>Output</dt><dd>{d.output.width}×{d.output.height}</dd></div>
      <div><dt>Video</dt><dd>{d.video.codec} · {d.video.bitrateKbps} kbps · {d.video.frameRateFps} fps · GOP {d.video.gopSeconds}s</dd></div>
      <div><dt>Audio</dt><dd>{d.audio.codec} · {d.audio.bitrateKbps} kbps</dd></div>
      <div><dt>Sources</dt><dd>{d.videoSourceIds.length} video · {d.audioSourceIds.length} audio</dd></div>
      <div>
        <dt>Runnable</dt>
        <dd>
          {entry.runnable ? (
            <span className="badge badge--ok">runnable</span>
          ) : (
            <span className="badge badge--err">not runnable · {entry.missingFields.join(', ')}</span>
          )}
        </dd>
      </div>
    </dl>
  );
}
```

- [ ] **Step 2: Add styles**

Append to `clients/WebClient/src/index.css`:

```css
/* Playback virtual-device selector bar (top of the Playback tab). */
.device-bar {
  display: flex;
  flex-direction: column;
  gap: 0.5rem;
  padding: 0.75rem 1rem;
  margin-bottom: 1rem;
  border: 1px solid var(--border, #2a2a2a);
  border-radius: 8px;
  background: var(--surface, #161616);
}
.device-bar__pick {
  display: flex;
  align-items: center;
  gap: 0.5rem;
  font-weight: 600;
}
.device-bar__pick select { min-width: 16rem; }
.device-params {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(18rem, 1fr));
  gap: 0.25rem 1.5rem;
  margin: 0;
  font-size: 0.9rem;
}
.device-params > div { display: flex; gap: 0.5rem; }
.device-params dt { color: var(--text-dim, #9a9a9a); min-width: 4.5rem; }
.device-params dd { margin: 0; }
.badge { padding: 0.05rem 0.4rem; border-radius: 4px; font-size: 0.8rem; }
.badge--ok { background: #14532d; color: #bbf7d0; }
.badge--err { background: #7f1d1d; color: #fecaca; }
```

- [ ] **Step 3: Build**

Run: `cd clients/WebClient && npm run build`
Expected: `tsc -b` clean + `vite build` succeeds (no TS errors). The component is not imported yet —
that's fine (it's exported, not dead).

- [ ] **Step 4: Commit**

```bash
git add clients/WebClient/src/pages/Playback/PlaybackDeviceBar.tsx clients/WebClient/src/index.css
git commit -m "feat(webclient): PlaybackDeviceBar — virtual-device dropdown + params panel"
```

---

## Task 5: Frontend — start API carries deviceName; RuntimeControls gating

**Files:**
- Modify: `clients/WebClient/src/api/client.ts`
- Modify: `clients/WebClient/src/api/queries.ts`
- Modify: `clients/WebClient/src/api/contracts.ts`
- Modify: `clients/WebClient/src/components/RuntimeControls.tsx`

- [ ] **Step 1: POST a JSON body on start**

In `clients/WebClient/src/api/client.ts`, add a body-capable POST helper after `apiPost` (around line 85):

```ts
async function apiPostJson<TBody>(path: string, body: TBody): Promise<void> {
  const resp = await fetch(path, {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify(body),
  });
  if (!resp.ok) {
    const err = await parseError(resp);
    throw new ApiError(resp.status, err, err?.message ?? `POST ${path} → ${resp.status}`);
  }
}
```

Then change `postRuntimeStart` (line 92) from:

```ts
export const postRuntimeStart = async (): Promise<void> => { await apiPost('/api/runtime/start'); };
```

to:

```ts
export const postRuntimeStart = (deviceName: string): Promise<void> =>
  apiPostJson('/api/runtime/start', { deviceName });
```

- [ ] **Step 2: Pass deviceName through the mutation**

In `clients/WebClient/src/api/queries.ts`, change `useStartRuntime` (around line 99) from:

```ts
export function useStartRuntime() {
  return useMutation<void, ApiError>({
    mutationFn: () => postRuntimeStart(),
  });
}
```

to (TVariables = the device name string):

```ts
export function useStartRuntime() {
  return useMutation<void, ApiError, string>({
    mutationFn: (deviceName: string) => postRuntimeStart(deviceName),
  });
}
```

- [ ] **Step 3: Drop `mountPoint` from the SourceLinkConfig mirror**

In `clients/WebClient/src/api/contracts.ts`, remove the `mountPoint: string;` line (line 56) from the
`SourceLinkConfig` interface. The interface becomes `{ host, apiPort, rtspPort, credentials }`.

- [ ] **Step 4: Gate Start on the selected device in RuntimeControls**

In `clients/WebClient/src/components/RuntimeControls.tsx`:

(a) Change the component signature to accept the two new props:

```tsx
export function RuntimeControls({
  deviceName,
  startDisabledReason,
}: {
  deviceName: string | null;
  startDisabledReason: string | null;
}): React.JSX.Element {
```

(b) Change `onStart` to pass the device name (guard the null case the gating already prevents):

```tsx
  const onStart = () => {
    if (deviceName === null) return; // gated by startDisabledReason; defensive.
    startMut.mutate(deviceName, {
      onError: (err) => handleStartError(err),
    });
  };
```

(c) Disable the Start button when a reason is present — change its `disabled` expression to:

```tsx
            disabled={busy || isStarting || !isIdleOrFailed || startDisabledReason !== null}
```

(d) Surface the reason. Immediately after the `runtime-controls__row` closing `</div>` (before the
`pipelineStep` block), add:

```tsx
      {isIdleOrFailed && startDisabledReason !== null && (
        <div className="runtime-controls__hint dim">{startDisabledReason}</div>
      )}
```

(e) Extend `handleStartError`'s `switch` with the two new codes (place before `default:`):

```ts
    case 'device_not_found':
      pushToast('warning', 'Device not found on Source', 'Pick an existing device and retry.');
      return;
    case 'device_not_runnable':
      pushToast('error', 'Device is not runnable', err.body?.message ?? 'Check the device sources on Source.');
      return;
    case 'device_name_required':
      pushToast('warning', 'No device selected', 'Choose a virtual device before starting.');
      return;
```

- [ ] **Step 5: Build**

Run: `cd clients/WebClient && npm run build`
Expected: a TS error in `PlaybackPage.tsx` (it renders `<RuntimeControls />` without the new required
props) — this is EXPECTED and fixed in Task 6. To verify just this task in isolation, confirm the error
is ONLY the missing-props error in `PlaybackPage.tsx` (`RuntimeControls`), nothing else. Do NOT commit a
broken build — Tasks 5 + 6 ship together. Proceed directly to Task 6, then build + commit both.

- [ ] **Step 6: (deferred commit — see Task 6)**

Do not commit yet; Task 6 makes the tree compile again.

---

## Task 6: Frontend — wire selection through PlaybackPage

**Files:**
- Modify: `clients/WebClient/src/pages/Playback/PlaybackPage.tsx`

- [ ] **Step 1: Imports + selection state**

In `clients/WebClient/src/pages/Playback/PlaybackPage.tsx`:

(a) Add to the imports near the top (the `useState` import already exists; add the bar + the query):

```tsx
import { PlaybackDeviceBar } from './PlaybackDeviceBar';
```

and add `useSourceDevices` to the existing `'../../api/queries'` import line (alongside `useLiveSnapshot, useStopRuntime`).

(b) Inside `PlaybackPage`, near the other `useState` hooks (after `const [audioChannelCounts, …]`), add:

```tsx
  // Ephemeral virtual-device selection (NOT persisted). Feeds the device bar + gates Start;
  // the chosen name is sent on POST /api/runtime/start where the mount resolves from Source.
  const [selectedDeviceName, setSelectedDeviceName] = useState<string | null>(null);
  const devicesQuery = useSourceDevices();
```

- [ ] **Step 2: Compute the Start-gate reason and restructure the render**

Find the tail of the component starting at
`const state: ReceiverRuntimeStateValue = runtime?.state ?? 'idle';` through the final `return (…)`.
Replace that whole tail with:

```tsx
  const state: ReceiverRuntimeStateValue = runtime?.state ?? 'idle';

  // Start-gate reason (null = enabled). devicesQuery.data presence distinguishes "loaded, empty"
  // from "still loading". Mirrors the spec gating order.
  const devices = devicesQuery.data?.devices ?? [];
  const selectedEntry = devices.find((d) => d.device.name === selectedDeviceName);
  const startDisabledReason: string | null =
    devicesQuery.data && devices.length === 0
      ? 'No devices on Source'
      : selectedDeviceName === null
        ? 'Select a device'
        : selectedEntry && !selectedEntry.runnable
          ? 'Selected device is not runnable'
          : null;

  // Body computed first, then rendered UNDER the always-visible device bar. The early-return
  // ladder is preserved verbatim inside the IIFE — only the surrounding shape changed so the
  // bar sits above every state (disconnected / not-running / dash-waiting / player).
  const content = (() => {
    if (connection === 'closed' && player === null) {
      return <ReceiverDisconnected />;
    }
    if (state !== 'running') {
      return (
        <RuntimeNotRunning
          state={state}
          deviceName={selectedDeviceName}
          startDisabledReason={startDisabledReason}
        />
      );
    }
    if (!dashAvailable) {
      return (
        <DashNotAvailable
          enabled={runtime?.dash.enabled ?? false}
          branchState={runtime?.dash.state ?? 'idle'}
        />
      );
    }

    const showMixer =
      audioChannelCounts !== null
      && (audioChannelCounts.length > 1 || (audioChannelCounts[0] ?? 1) > 1);

    const dashState = runtime?.dash.state ?? 'idle';
    const recordingState = runtime?.recording.state ?? 'idle';

    return (
      <section className="playback">
        <div className="player-viewport">
          <video ref={videoRef} playsInline controls crossOrigin="anonymous" />
          <div className={`player-status player-status--${state}`}>
            <span className="player-status__item">
              <span className="player-status__led" aria-hidden="true" />
              <strong>{state}</strong>
            </span>
            <span className="player-status__item">dash <strong>{dashState}</strong></span>
            <span className="player-status__item">rec <strong>{recordingState}</strong></span>
            {player !== null && liveLatency !== null && (
              <span className="player-status__latency">latency {liveLatency.toFixed(1)}s</span>
            )}
          </div>
        </div>
        <div className="playback-controls">
          {stopMut.isPending ? (
            <button type="button" disabled>
              Stopping…
            </button>
          ) : (
            <>
              {player === null && (
                <button
                  type="button"
                  onClick={handlePlay}
                  disabled={mpdUrl === null || connection !== 'open'}
                >
                  ▶ Play
                </button>
              )}
              <button
                type="button"
                className="playback-controls__stop"
                onClick={handleStop}
                title="Stop the Receiver runtime — disconnects RTSP, finalizes the recording, stops LL-DASH"
              >
                ■ Stop
              </button>
            </>
          )}
        </div>
        {playerError !== null && <div className="error-toast">{playerError}</div>}
        {showMixer && audioChannelCounts !== null && player !== null && mpdUrl !== null
          && audioContext !== null && videoRef.current !== null && (
          <AudioMixer
            audioContext={audioContext}
            getOrCreateSource={(el) => getOrCreateSourceRef.current(el)}
            videoEl={videoRef.current}
            primaryPlayer={player}
            mpdUrl={mpdUrl}
            channelCounts={audioChannelCounts}
            lowLatency={lowLatency}
          />
        )}
      </section>
    );
  })();

  return (
    <>
      <PlaybackDeviceBar selectedName={selectedDeviceName} onSelect={setSelectedDeviceName} />
      {content}
    </>
  );
}
```

- [ ] **Step 3: Thread the props into `RuntimeNotRunning`**

Replace the `RuntimeNotRunning` function definition with one that accepts + forwards the props:

```tsx
function RuntimeNotRunning({
  state,
  deviceName,
  startDisabledReason,
}: {
  state: ReceiverRuntimeStateValue;
  deviceName: string | null;
  startDisabledReason: string | null;
}): React.JSX.Element {
  const bannerKind = state === 'failed' ? 'banner--error' : 'banner--info';
  return (
    <div className="page-section">
      <div className={`banner ${bannerKind}`}>
        Receiver runtime is <strong>{state}</strong>.
      </div>
      <p>
        Start the Receiver runtime to begin playback. Configuration is on the{' '}
        <Link to="/settings">Settings</Link> tab.
      </p>
      <RuntimeControls deviceName={deviceName} startDisabledReason={startDisabledReason} />
    </div>
  );
}
```

- [ ] **Step 4: Build (Tasks 5 + 6 together)**

Run: `cd clients/WebClient && npm run build`
Expected: `tsc -b` clean + `vite build` succeeds. No TS errors.

- [ ] **Step 5: Commit (Tasks 5 + 6)**

```bash
git add clients/WebClient/src/api/client.ts clients/WebClient/src/api/queries.ts clients/WebClient/src/api/contracts.ts clients/WebClient/src/components/RuntimeControls.tsx clients/WebClient/src/pages/Playback/PlaybackPage.tsx
git commit -m "feat(webclient): device-name start — bar selection gates Start, posts deviceName"
```

---

## Task 7: Frontend — remove the Settings device picker + mount field

**Files:**
- Modify: `clients/WebClient/src/pages/Settings/SettingsPage.tsx`

- [ ] **Step 1: Remove the picker plumbing**

In `clients/WebClient/src/pages/Settings/SettingsPage.tsx`:
- Remove `useSourceDevices` from the `'../../api/queries'` import.
- Delete the `devicesQuery` declaration + its doc comment (around lines 108-111).
- Delete the `mountPoint` watch (around line 115) + the auto-select `useEffect` block (around lines
  118-131).
- In the `<details>` "Advanced (ports + mount)" block, delete the entire `Mount point (device)`
  `<label>…</label>` (the `<select>` over devices) and the `devicesQuery.isError` `<small>` notice
  (around lines 251-279). Keep the API port + RTSP port inputs. Update the `<summary>` text from
  `Advanced (ports + mount)` to `Advanced (ports)`.
- Update the Source-link `<small className="dim">` and the `<details>` intro comment that mention the
  mount being picked from the device list — trim to: ports default to Source's listener/RTSP defaults;
  the device is chosen on the Playback tab.

- [ ] **Step 2: Build**

Run: `cd clients/WebClient && npm run build`
Expected: `tsc -b` clean + `vite build` succeeds. (If TS flags an unused `ReceiverConfig`/`TlsConfig`
import, leave those — they are still used; only the device-picker symbols are removed.)

- [ ] **Step 3: Commit**

```bash
git add clients/WebClient/src/pages/Settings/SettingsPage.tsx
git commit -m "refactor(webclient): remove Settings device picker + mount field (device chosen on Playback)"
```

---

## Task 8: Docs sync

**Files:**
- Modify: `docs/api.md`
- Modify: `docs/contracts.md`
- Modify: `docs/error-catalog.md`
- Modify: `CLAUDE.md`

- [ ] **Step 1: api.md — start body**

In `docs/api.md`, find the `POST /api/runtime/start` (and `/restart`) row/section for the Receiver and
document the request body `{ "deviceName": "<virtual device name>" }` (required). Note the resolution:
the Receiver fetches `GET /api/devices` from Source, maps the name → `/devices/<name>` mount, and
ingests that mount; the mount is not stored. Add the response codes `400 device_name_required`,
`404 device_not_found`, `409 device_not_runnable`.

- [ ] **Step 2: contracts.md — SourceLinkConfig + RuntimeStartRequest**

In `docs/contracts.md`, remove the `mountPoint` field from the `SourceLinkConfig` description (it now
carries only host/apiPort/rtspPort/credentials). Add a `RuntimeStartRequest { deviceName }` entry under
the Receiver runtime contracts.

- [ ] **Step 3: error-catalog.md — three codes**

In `docs/error-catalog.md` §Receiver, add rows for `device_name_required` (400), `device_not_found`
(404), and confirm `device_not_runnable` (409) is documented for the Receiver start path as well as the
existing Source preview path.

- [ ] **Step 4: CLAUDE.md — mount-resolution note**

In `CLAUDE.md`, in the Receiver-related invariant area (the §Architectural invariants block describing
the single shared `rtspsrc` / Source-link), add one sentence: the Receiver no longer stores an RTSP
mount — `POST /api/runtime/start` carries a `deviceName`, and the orchestrator resolves the
`/devices/<name>` mount live from Source `GET /api/devices` at start (control plane; ADR-0044). Remove
any lingering reference to `SourceLinkConfig.MountPoint` / the WebClient Settings mount-picker.

- [ ] **Step 5: Commit**

```bash
git add docs/api.md docs/contracts.md docs/error-catalog.md CLAUDE.md
git commit -m "docs: device-name start + remove SourceLinkConfig.MountPoint (api/contracts/errors/CLAUDE)"
```

---

## Task 9: Full build, publish, operator host-smoke

**Files:** none (verification + handoff).

- [ ] **Step 1: Full backend + frontend build**

Run: `dotnet build src/Receiver.Host/Receiver.Host.csproj -c Debug --nologo -v q`
Expected: `Build succeeded. 0 Warning(s) 0 Error(s)`

Run: `cd clients/WebClient && npm run build`
Expected: clean `tsc -b` + `vite build`.

- [ ] **Step 2: Publish the Receiver bundle**

Run: `pwsh build/publish-receiver.ps1`
Expected: exit 0; Vite build OK; bundle emitted under `publish/receiver/`.

- [ ] **Step 3: Operator host-smoke (this is the gate — no unit tests prove UX)**

Hand to the operator; record results in the PR / master-tracker:
1. Start Source (config with device `main`: 2 video + 1 audio, H.264/AAC) + the published Receiver.
2. Open the Receiver WebClient → **Playback**. Expect the device dropdown at the top with `main`
   selected by default, and the parameter panel showing the RTSP URL
   (`rtsp://127.0.0.1:8554/devices/main`), layout, output, video/audio codecs + bitrates, source counts,
   runnable badge.
3. Click **Start** → runtime starts, recording + LL-DASH play the device mount; **no 404** (the
   2026-06-15 `rtsp_stream_timeout`/`Not Found` is gone).
4. Stop, switch the dropdown to another device (if configured), Start → plays the other mount.
5. Stop Source / configure zero devices → dropdown shows "no devices", **Start disabled** with the hint.
6. Point at a non-runnable device → red badge + missingFields, **Start disabled**.

- [ ] **Step 4: On sign-off — update tracker**

Mark the follow-on workstream W3/C2 gate satisfied in `docs/master-tracker.md` and note that
`receiver-cannot-ingest-device-mounts` memory is resolved. Commit the tracker update.

---

## Self-review notes (author)

- **Spec coverage:** dropdown + first-default (Task 4/6), params panel (Task 4), nothing-persisted +
  device-name start (Tasks 1-2, 5-6), no-devices → Start disabled (Task 6 gating), MountPoint removed
  (Task 3 + 5 + 8), Settings picker removed (Task 7), verification (Task 9). Covered.
- **Type consistency:** `RuntimeStartRequest.DeviceName` (C#) ↔ `{ deviceName }` (TS body);
  `BuildRtspUrl(bool, string)` used in Task 2, old `BuildRtspUrl(bool)` removed in Task 3;
  `IRtspIngestPipeline.StartAsync(string, CancellationToken)` matches the orchestrator call;
  `useStartRuntime` TVariables = `string`, `RuntimeControls` `deviceName: string | null` →
  `startMut.mutate(deviceName)` guarded non-null; `DeviceNotFoundException`/`DeviceNotRunnableException`
  thrown in the orchestrator and caught in both `Start` and `Restart`.
- **No unit tests:** deliberate (CLAUDE.md §Tests). Verification = per-task build + Task 9 host-smoke.
- **Intermediate build:** Task 5 leaves the WebClient temporarily non-compiling by design; Tasks 5+6
  share one commit. All C# commits (1-3) build green independently.
```
