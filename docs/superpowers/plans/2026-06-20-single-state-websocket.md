# Single State WebSocket — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Collapse the SourceAdminClient's two WebSockets + all REST reads + the 5 Hz levels poll into a single `/api/state/ws` that is the sole source of every read and live update; add a Viewers count to the status bar and a stable `id` to `VirtualDevice`.

**Architecture:** A new singleton `StateFeedBroadcaster` on the Source host subscribes to existing change events (config / capture-lifecycle / runtime / hardware-detection), sends a full `snapshot` on every (re)connect and targeted per-domain messages on change, and streams per-device `levels` on a per-connection subscription. A new client `StateProvider` owns the single socket, holds every state slice, and exposes reader hooks; all `useQuery` reads are removed (mutations stay as `fetch`/`useMutation`). Edit targets are addressed by stable `id`, not array index, so live cross-tab updates are safe.

**Tech Stack:** .NET 10 / ASP.NET Core minimal APIs, `System.Text.Json` source-gen (`RizoCastJsonContext`), `System.Threading.Channels`; React 19 + TypeScript + Vite, `@tanstack/react-query` (mutations only after this change).

## Global Constraints

- **No backward-compat / no dead code** — remove the two old WS endpoints and their broadcasters outright; no aliases, no redirects (CLAUDE.md §"No backward-compatibility code").
- **No config validation** — last-writer-wins, no revision/concurrency control (ADR-0010).
- **Control vs media plane** — this is admin↔Source only; do not touch Receiver↔RTSP media-fact sourcing.
- **No unit tests for Source feature work** — verify via `dotnet build`, the black-box integration suite (`tests/RizoCast.Source.IntegrationTests`, spawns `Source.Host.exe`), client `tsc`/build, and operator host-smoke (memory: no-unit-tests-source-feature-work).
- **Never commit without an explicit operator request** — do the work, build, verify, then stop and report (memory: never-commit-without-explicit-request). Steps below that say "Commit" mean *stage-and-report*; only run `git commit` if the operator has asked.
- **Comments are a contract** — XML-doc every new `public`/`internal` type/method; inline WHY on non-trivial guards (CLAUDE.md §Code commentary conventions).
- **JSON is camelCase source-gen** — every new wire DTO must be added to `RizoCastJsonContext` with a `[JsonSerializable(...)]` line or serialization throws at runtime.
- **Message envelope** — `{ "type": <string>, "data": <payload> }`, unchanged from the existing broadcasters.

---

## File structure

**Server (create):**
- `src/RizoCast.Contracts/Source/StateMessages.cs` — `StateSnapshot`, `ConfigUpdate`, `DeviceLevelsMessage` wire DTOs.
- `src/RizoCast.Source/Api/StateProjections.cs` — reusable builders for the sources/devices/levels projections (extracted so REST + WS share one implementation).
- `src/RizoCast.Source/Api/StateFeedBroadcaster.cs` — the single broadcaster.

**Server (modify):**
- `src/RizoCast.Contracts/Source/VirtualDevice.cs` — add nullable `Id`.
- `src/RizoCast.Contracts/Json/RizoCastJsonContext.cs` — register the 3 new DTOs.
- `src/RizoCast.Source/Config/SourceConfigStore.cs` — mint missing device ids on load/write.
- `src/RizoCast.Source/Capture/HardwareDetectionService.cs` (+ its interface) — add a `StatusChanged` event.
- `src/RizoCast.Source/Api/DeviceEndpoints.cs` + `CaptureEndpoints.cs` — call the extracted builders (DRY, anti-drift).
- `src/RizoCast.Source/Api/SourceEndpointMapper.cs` — replace the two WS maps with `/api/state/ws`.
- `src/RizoCast.Source/SourceServicesExtensions.cs` — swap broadcaster registrations.

**Server (delete):**
- `src/RizoCast.Source/Runtime/RuntimeStatusBroadcaster.cs`
- `src/RizoCast.Source/Capture/CaptureFeedBroadcaster.cs`

**Client (create):**
- `clients/SourceAdminClient/src/state/StateProvider.tsx` — provider + all reader hooks.

**Client (modify):**
- `src/api/contracts.ts` — add `VirtualDevice.id` + the 3 message DTOs.
- `src/api/queries.ts` — delete all `useQuery`; keep mutations, drop their invalidations.
- `src/main.tsx`, `src/App.tsx` — mount `StateProvider`.
- `src/components/Header.tsx`, `src/components/CaptureStatusBar.tsx` — read from state hooks; add Viewers.
- `src/pages/{Sources,Devices,Hardware,Network}/*` + `DeviceEditor.tsx` — swap read hooks; id-based edit targets.
- `src/pages/Devices/DeviceLevelsPoll.tsx` — use `useDeviceLevels`.
- `src/lib/poolModel.ts` — `newVirtualDevice` mints an `id`.

**Client (delete):**
- `src/hooks/useRuntimeStatus.ts`, `src/hooks/useCaptureFeed.tsx`.

**Docs:** new `docs/adr/0065-single-state-websocket.md`; edits to `docs/api.md`, `docs/contracts.md`, `docs/ux/source-admin.md`, `technical-design-document.md`, `CLAUDE.md`.

---

## Phase 0 — Contracts & shared DTOs

### Task 0.1: Add `VirtualDevice.Id` (nullable) + register nothing new yet

**Files:**
- Modify: `src/RizoCast.Contracts/Source/VirtualDevice.cs` (after the `Name` property, ~line 179)

**Interfaces:**
- Produces: `VirtualDevice.Id` — `string?` (nullable; populated by the config store, §0.4).

- [ ] **Step 1: Add the field.** Immediately after the `Name` property add:

```csharp
/// <summary>
/// Stable internal device identifier — `dev-` + 4 lowercase hex (e.g. <c>dev-a1b2</c>), unique
/// within the config. The UI addresses edit/delete targets by this id (not array index) so live
/// cross-tab config updates can't hit the wrong row; <see cref="Name"/> stays the RTSP mount
/// segment and display label. NOT part of any mount path (Receiver resolves by name, ADR-0044).
/// Nullable on the wire so legacy <c>source.config.json</c> files still deserialize; the config
/// store (<see cref="Config.SourceConfigStore"/>) mints any missing id on load, so every snapshot
/// the UI sees carries one. See ADR-0065.
/// </summary>
public string? Id { get; init; }
```

- [ ] **Step 2: Build.** Run: `dotnet build src/RizoCast.Contracts/RizoCast.Contracts.csproj`
  Expected: build succeeds (a nullable init property needs no other change).

- [ ] **Step 3: Stage and report** (commit only if operator asked):

```bash
git add src/RizoCast.Contracts/Source/VirtualDevice.cs
```

### Task 0.2: Add state message DTOs

**Files:**
- Create: `src/RizoCast.Contracts/Source/StateMessages.cs`

**Interfaces:**
- Produces: `StateSnapshot`, `ConfigUpdate`, `DeviceLevelsMessage` records used by the broadcaster (§1.3) and the client (§2.x).

- [ ] **Step 1: Write the file.**

```csharp
using RizoCast.Contracts.Runtime;

namespace RizoCast.Contracts.Source;

/// <summary>
/// Full control/data-plane snapshot pushed as the <c>data</c> of a <c>snapshot</c> message on every
/// <c>/api/state/ws</c> (re)connect (ADR-0065). One object so a reconnecting client re-reads the
/// entire admin state atomically. Reuses the same per-domain DTOs the REST GET endpoints return, so
/// there is a single source of truth per slice.
/// </summary>
public sealed record StateSnapshot
{
    /// <summary>The persisted config (authoritative for the pool/device objects the UI edits).</summary>
    public required SourceConfig Config { get; init; }
    /// <summary>Projection of the two pools (mirror of <c>GET /api/sources</c>).</summary>
    public required SourceListResponse Sources { get; init; }
    /// <summary>Device projection with mountPath/computedLayout/runnable/missingFields (mirror of <c>GET /api/devices</c>).</summary>
    public required DeviceListResponse Devices { get; init; }
    /// <summary>Hardware catalog (mirror of <c>GET /api/capture/catalog</c>).</summary>
    public required CaptureCatalog Catalog { get; init; }
    /// <summary>Live desktop monitors (mirror of <c>GET /api/capture/monitors</c>).</summary>
    public required CaptureCatalogMonitors Monitors { get; init; }
    /// <summary>Hardware-detection sub-state (mirror of <c>GET /api/capture/hardware-detection/status</c>).</summary>
    public required HardwareDetectionStatus Detection { get; init; }
    /// <summary>Runtime state machine snapshot (mirror of <c>GET /api/runtime/status</c>).</summary>
    public required RuntimeStatus Runtime { get; init; }
    /// <summary>Capture lifecycle + channel status (mirror of <c>GET /api/capture/status</c>).</summary>
    public required CaptureStatus Capture { get; init; }
}

/// <summary>
/// Payload of a <c>config</c> message — the raw config plus its two derived projections, always
/// pushed together because <see cref="SourceListResponse"/> and <see cref="DeviceListResponse"/> are
/// derived from the same config a <c>ConfigChanged</c> event just produced (ADR-0065).
/// </summary>
public sealed record ConfigUpdate
{
    public required SourceConfig Config { get; init; }
    public required SourceListResponse Sources { get; init; }
    public required DeviceListResponse Devices { get; init; }
}

/// <summary>
/// Payload of a <c>levels</c> message — one device's concatenated audio levels, streamed ~10 Hz only
/// while a connection has an active <c>subscribe-levels</c> for that device (ADR-0065).
/// </summary>
public sealed record DeviceLevelsMessage
{
    public required string DeviceName { get; init; }
    public required DeviceLevelsResponse Levels { get; init; }
}
```

- [ ] **Step 2: Build.** Run: `dotnet build src/RizoCast.Contracts/RizoCast.Contracts.csproj` — Expected: succeeds.
- [ ] **Step 3: Stage and report.** `git add src/RizoCast.Contracts/Source/StateMessages.cs`

### Task 0.3: Register the new DTOs in the JSON source-gen context

**Files:**
- Modify: `src/RizoCast.Contracts/Json/RizoCastJsonContext.cs` (after the existing `[JsonSerializable]` block, ~line 55–56)

- [ ] **Step 1: Add three lines** next to the other Source DTOs:

```csharp
[JsonSerializable(typeof(StateSnapshot))]
[JsonSerializable(typeof(ConfigUpdate))]
[JsonSerializable(typeof(DeviceLevelsMessage))]
```

(`DeviceLevelsResponse`, `SourceListResponse`, `DeviceListResponse`, `CaptureCatalog`, `CaptureCatalogMonitors`, `HardwareDetectionStatus`, `RuntimeStatus`, `CaptureStatus` are already registered — confirmed in recon.)

- [ ] **Step 2: Build.** `dotnet build src/RizoCast.Contracts/RizoCast.Contracts.csproj` — Expected: succeeds; the source generator emits converters for the 3 new types.
- [ ] **Step 3: Stage and report.** `git add src/RizoCast.Contracts/Json/RizoCastJsonContext.cs`

### Task 0.4: Mint missing device ids in the config store (server-authoritative)

**Files:**
- Modify: `src/RizoCast.Source/Config/SourceConfigStore.cs`

**Interfaces:**
- Produces: every `VirtualDevice` in `Current` (and in the persisted file after the next write) has a non-null, config-unique `Id`.

- [ ] **Step 1: Add a private normalizer** to `SourceConfigStore` (after the constructor):

```csharp
// Mint a stable id for any device that lacks one, deduped within the config. Server-authoritative
// so every browser tab reads the SAME id from the shared snapshot (a per-client mint would let two
// tabs disagree and break id-based edit targeting — ADR-0065). Returns the same instance when every
// device already has an id (no needless allocation / no spurious ConfigChanged churn).
private static SourceConfig EnsureDeviceIds(SourceConfig config)
{
    if (config.Devices.Count == 0 || config.Devices.All(d => !string.IsNullOrEmpty(d.Id)))
    {
        return config;
    }

    var taken = new HashSet<string>(
        config.Devices.Where(d => !string.IsNullOrEmpty(d.Id)).Select(d => d.Id!),
        StringComparer.Ordinal);
    var devices = new List<VirtualDevice>(config.Devices.Count);
    foreach (var device in config.Devices)
    {
        devices.Add(string.IsNullOrEmpty(device.Id) ? device with { Id = MintDeviceId(taken) } : device);
    }
    return config with { Devices = devices };
}

// `dev-` + 4 lowercase hex, retried until unique against `taken` (mirrors the TS generateSourceId
// convention; ids are internal and never operator-typed). Adds the chosen id to `taken`.
private static string MintDeviceId(HashSet<string> taken)
{
    for (; ; )
    {
        var id = string.Create(CultureInfo.InvariantCulture, $"dev-{Random.Shared.Next(0x10000):x4}");
        if (taken.Add(id)) return id;
    }
}
```

Add `using System.Collections.Generic;`, `using System.Globalization;`, and `using System.Linq;` to the file's usings if not present.

- [ ] **Step 2: Apply on load.** In `LoadAsync`, change the post-deserialize assignment from `_current = loaded;` to:

```csharp
_current = EnsureDeviceIds(loaded);
```

- [ ] **Step 3: Apply on write.** In `WriteAsync`, normalize before persisting. Replace the body around `WriteAtomicAsync(config, …); _current = config;` with:

```csharp
var normalized = EnsureDeviceIds(config);
await WriteAtomicAsync(normalized, cancellationToken).ConfigureAwait(false);
_current = normalized;
```

and change the final `RaiseConfigChanged(config);` (outside the gate) to `RaiseConfigChanged(normalized);`. Update the `config.LogSafe()` log call to `normalized.LogSafe()`.

- [ ] **Step 4: Build.** `dotnet build src/RizoCast.Source/RizoCast.Source.csproj` — Expected: succeeds.
- [ ] **Step 5: Stage and report.** `git add src/RizoCast.Source/Config/SourceConfigStore.cs`

---

## Phase 1 — Server: single broadcaster

### Task 1.1: Add a `StatusChanged` event to the hardware-detection service

**Files:**
- Modify: `src/RizoCast.Source/Capture/HardwareDetectionService.cs`
- Modify: its interface (search for `interface IHardwareDetectionService` — likely `IHardwareDetectionService.cs` in the same folder)

**Interfaces:**
- Produces: `event EventHandler<HardwareDetectionStatus>? StatusChanged;` raised whenever the detection status (state/progress/error) mutates.

- [ ] **Step 1: Declare on the interface.** Next to the existing `event EventHandler<CaptureCatalog>? CatalogUpdated;`:

```csharp
/// <summary>Raised on every detection-status mutation (state/progress/error) so the state feed can
/// push <c>detection</c> messages without polling. Mirrors <see cref="CatalogUpdated"/>.</summary>
event EventHandler<HardwareDetectionStatus>? StatusChanged;
```

- [ ] **Step 2: Implement.** In `HardwareDetectionService`, add the event field and a raise helper that builds the snapshot under `_statusLock` and invokes outside it:

```csharp
public event EventHandler<HardwareDetectionStatus>? StatusChanged;

// Snapshot under the lock, raise outside it (a subscriber must never re-enter _statusLock).
private void RaiseStatusChanged()
{
    StatusChanged?.Invoke(this, GetStatus());
}
```

- [ ] **Step 3: Call it at every mutation site.** After each place the service mutates `_state`/`_progress`/`_startedAt`/`_finishedAt`/`_lastError` under `_statusLock` (the running-enter, success-exit, failure-exit transitions, and any progress bump), call `RaiseStatusChanged();` *after* releasing the lock. (Read the file's transition methods around lines 267–354; add the call at the end of each.)

- [ ] **Step 4: Build.** `dotnet build src/RizoCast.Source/RizoCast.Source.csproj` — Expected: succeeds.
- [ ] **Step 5: Stage and report.** `git add` the two files.

### Task 1.2: Extract reusable projection builders

**Files:**
- Create: `src/RizoCast.Source/Api/StateProjections.cs`
- Modify: `src/RizoCast.Source/Api/DeviceEndpoints.cs` (`GetSources`, `GetDevices`, `GetDeviceLevels`)

**Interfaces:**
- Produces:
  - `StateProjections.BuildSourceList(ISourcePoolRegistry pool) -> SourceListResponse`
  - `StateProjections.BuildDeviceList(SourceConfig cfg) -> DeviceListResponse`
  - `StateProjections.BuildLevels(DeviceLevelsSnapshot? snapshot) -> DeviceLevelsResponse`

- [ ] **Step 1: Write the builders** (lift the exact logic out of `DeviceEndpoints.GetDevices`/`GetSources`/`GetDeviceLevels`):

```csharp
using System;
using System.Collections.Generic;
using System.Globalization;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Pipeline;
using RizoCast.Source.Capture;

namespace RizoCast.Source.Api;

/// <summary>
/// Pure projection builders shared by the REST endpoints (<c>DeviceEndpoints</c>) and the state feed
/// (<see cref="StateFeedBroadcaster"/>). Centralised so the wire shape can't drift between a manual
/// REST GET and the WebSocket snapshot (ADR-0065 — the old CaptureFeedBroadcaster duplicated
/// CaptureEndpoints.GetStatus and the code flagged the drift risk).
/// </summary>
internal static class StateProjections
{
    /// <summary>The split-pool envelope (mirror of <c>GET /api/sources</c>, ADR-0057 (a)).</summary>
    public static SourceListResponse BuildSourceList(ISourcePoolRegistry pool)
        => new() { VideoSources = pool.ListVideo(), AudioSources = pool.ListAudio() };

    /// <summary>Device projection with derived mountPath/computedLayout/runnable/missingFields
    /// (mirror of <c>GET /api/devices</c>, ADR-0044/0010). Layout falls back to OneUp for a 0-video
    /// device (ComputedLayout's precondition is count>=1; runnability already flags the emptiness).</summary>
    public static DeviceListResponse BuildDeviceList(SourceConfig cfg)
    {
        var entries = new List<DeviceListEntry>(cfg.Devices.Count);
        foreach (var device in cfg.Devices)
        {
            var runnability = cfg.CheckDeviceRunnability(device);
            var computedLayout = device.VideoSourceIds.Count < 1
                ? ViewLayout.OneUp
                : VirtualDeviceLayout.ComputedLayout(device.VideoSourceIds.Count);
            entries.Add(new DeviceListEntry
            {
                Device = device,
                MountPath = device.MountPath(),
                ComputedLayout = computedLayout,
                Runnable = runnability.IsRunnable,
                MissingFields = runnability.MissingFields,
            });
        }
        return new DeviceListResponse { Devices = entries };
    }

    /// <summary>Device levels DTO from a snapshot store reading (mirror of <c>GET /api/devices/{name}/levels</c>).
    /// Null snapshot ⇒ idle (<c>channels: []</c>). Labels are neutral <c>chN</c> (ADR-0057 (i)).</summary>
    public static DeviceLevelsResponse BuildLevels(DeviceLevelsSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return new DeviceLevelsResponse { GeneratedAt = null, Channels = Array.Empty<LevelsChannel>() };
        }
        var count = Math.Min(snapshot.Peak.Length, snapshot.Rms.Length);
        var channels = new LevelsChannel[count];
        for (var i = 0; i < count; i++)
        {
            channels[i] = new LevelsChannel
            {
                Label = string.Create(CultureInfo.InvariantCulture, $"ch{i + 1}"),
                Peak = snapshot.Peak[i],
                Rms = snapshot.Rms[i],
            };
        }
        return new DeviceLevelsResponse { GeneratedAt = snapshot.GeneratedAt, Channels = channels };
    }
}
```

(If `ViewLayout`/`VirtualDeviceLayout`/`ISourcePoolRegistry`/`DeviceLevelsSnapshot` live in namespaces not imported above, add the usings the build errors point to — these are the same types `DeviceEndpoints` already references.)

- [ ] **Step 2: Re-point the REST handlers** at the builders so there's one implementation:
  - `GetSources`: `return Results.Json(StateProjections.BuildSourceList(pool), RizoCastJsonContext.Default.SourceListResponse, statusCode: 200);`
  - `GetDevices`: replace the inline loop with `var response = StateProjections.BuildDeviceList(configStore.Current);` then the existing `Results.Json(response, …)`.
  - `GetDeviceLevels`: replace the inline `DeviceLevelsResponse dto = …` construction with `var dto = StateProjections.BuildLevels(store.TryRead(name));` (keep the 404/409 runnability guards above it unchanged).

- [ ] **Step 3: Build.** `dotnet build src/RizoCast.Source/RizoCast.Source.csproj` — Expected: succeeds.
- [ ] **Step 4: Run the default integration suite** to confirm the REST projections are byte-identical: `pwsh tests/run-source-tests.ps1 -Suite default` — Expected: 6/6 green (the existing `HttpApi_ConfigSourcesDevices_ProjectSplitPoolShape` still passes; the extra `id` field is additive and its assertions are field-specific).
- [ ] **Step 5: Stage and report.** `git add` the new file + `DeviceEndpoints.cs`.

### Task 1.3: Write `StateFeedBroadcaster`

**Files:**
- Create: `src/RizoCast.Source/Api/StateFeedBroadcaster.cs`

**Interfaces:**
- Consumes: `ISourceConfigStore` (`Current`, `ConfigChanged`), `ISourcePoolRegistry`, `ICaptureLifecycle` (`Changed`, `GetStatus`), `IRuntimeStateProvider` (`Current`, `StateChanged`), `IHardwareDetectionService` (`GetStatus`, `LatestCatalog`, `CatalogUpdated`, `StatusChanged`), `IDeviceEnumerator` (`EnumerateMonitorsAsync`), `DeviceLevelsSnapshotStore` (`TryRead`), `StateProjections` (§1.2).
- Produces: `Task PumpAsync(WebSocket socket, CancellationToken ct)` — drives one connection.

- [ ] **Step 1: Write the broadcaster.** Model the per-connection bounded-channel + dual-task pump on `CaptureFeedBroadcaster`; add per-connection levels subscriptions and a client→server receive loop.

```csharp
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Runtime;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Lifecycle;
using RizoCast.MediaCore.Source.Pipeline;
using RizoCast.Source.Capture;
using RizoCast.Source.Config;
using RizoCast.Source.Runtime;

namespace RizoCast.Source.Api;

/// <summary>
/// The single host-wide admin state feed at <c>GET /api/state/ws</c> (ADR-0065). Replaces the two
/// former sockets (<c>/api/runtime/status/ws</c>, <c>/api/capture/feed/ws</c>). On connect it sends a
/// full <see cref="StateSnapshot"/>; thereafter it pushes one targeted message per subsystem change
/// (config / catalog / monitors / detection / runtime / capture) to every connection, plus a
/// per-connection <c>levels</c> stream gated by <c>subscribe-levels</c>. REST GET endpoints stay
/// (Receiver + integration tests consume them); only the two admin sockets are removed.
///
/// <para><b>Anti-drift.</b> Snapshot/update payloads are built from <see cref="StateProjections"/> and
/// the same status builders the REST endpoints use, so the wire shape cannot diverge.</para>
///
/// <para><b>Per-connection channel.</b> Each socket gets a bounded <see cref="Channel{T}"/> with
/// <c>DropOldest</c>; one task forwards frames, a second reads client messages
/// (subscribe/unsubscribe), a third pumps levels while subscriptions exist.</para>
/// </summary>
public sealed class StateFeedBroadcaster : IDisposable
{
    private const int ChannelCapacity = 64;
    private static readonly JsonWriterOptions WriterOptions = new() { SkipValidation = true };
    private static readonly TimeSpan LevelsInterval = TimeSpan.FromMilliseconds(100); // ~10 Hz

    private readonly ISourceConfigStore _configStore;
    private readonly ISourcePoolRegistry _pool;
    private readonly ICaptureLifecycle _lifecycle;
    private readonly IRuntimeStateProvider _runtime;
    private readonly IHardwareDetectionService _detection;
    private readonly IDeviceEnumerator _enumerator;
    private readonly DeviceLevelsSnapshotStore _levels;
    private readonly ILogger<StateFeedBroadcaster> _logger;

    private readonly ConcurrentDictionary<Guid, Channel<byte[]>> _channels = new();
    private bool _disposed;

    public StateFeedBroadcaster(
        ISourceConfigStore configStore,
        ISourcePoolRegistry pool,
        ICaptureLifecycle lifecycle,
        IRuntimeStateProvider runtime,
        IHardwareDetectionService detection,
        IDeviceEnumerator enumerator,
        DeviceLevelsSnapshotStore levels,
        ILogger<StateFeedBroadcaster> logger)
    {
        _configStore = configStore;
        _pool = pool;
        _lifecycle = lifecycle;
        _runtime = runtime;
        _detection = detection;
        _enumerator = enumerator;
        _levels = levels;
        _logger = logger;

        // Subscribe once for the singleton's lifetime; Dispose unhooks.
        _configStore.ConfigChanged += OnConfigChanged;
        _lifecycle.Changed += OnLifecycleChanged;
        _runtime.StateChanged += OnRuntimeChanged;
        _detection.StatusChanged += OnDetectionChanged;
        _detection.CatalogUpdated += OnCatalogUpdated;
    }

    /// <summary>Drives one WebSocket: sends the snapshot, then forwards pushes + reads client messages
    /// + pumps levels until the socket closes or <paramref name="ct"/> fires.</summary>
    public async Task PumpAsync(WebSocket socket, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        _channels[id] = channel;
        var subscriptions = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        _logger.LogInformation("state-feed connected · connectionId={ConnectionId}", id);

        try
        {
            channel.Writer.TryWrite(await BuildSnapshotEnvelopeAsync(ct).ConfigureAwait(false));

            var send = ForwardChannelAsync(socket, channel, ct);
            var receive = ReceiveLoopAsync(socket, subscriptions, ct);
            var levels = PumpLevelsAsync(channel, subscriptions, ct);
            await Task.WhenAny(send, receive, levels).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* normal */ }
        catch (WebSocketException ex)
        {
            _logger.LogInformation(ex, "state-feed WS failed (likely disconnect) · connectionId={ConnectionId}", id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "state-feed loop failed · connectionId={ConnectionId}", id);
        }
        finally
        {
            _channels.TryRemove(id, out _);
            channel.Writer.TryComplete();
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false); }
                catch (WebSocketException) { /* best-effort */ }
            }
            _logger.LogInformation("state-feed disconnected · connectionId={ConnectionId}", id);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _configStore.ConfigChanged -= OnConfigChanged;
        _lifecycle.Changed -= OnLifecycleChanged;
        _runtime.StateChanged -= OnRuntimeChanged;
        _detection.StatusChanged -= OnDetectionChanged;
        _detection.CatalogUpdated -= OnCatalogUpdated;
        foreach (var (_, ch) in _channels) ch.Writer.TryComplete();
        _channels.Clear();
    }

    // ── Event handlers → targeted broadcasts ────────────────────────────────────
    private void OnConfigChanged(object? sender, SourceConfig cfg) => Broadcast(BuildConfigEnvelope(cfg));
    private void OnLifecycleChanged(object? sender, CaptureLifecycleStatus s) => Broadcast(BuildCaptureEnvelope(s));
    private void OnRuntimeChanged(object? sender, RuntimeStatus s) => Broadcast(WrapEnvelope("runtime", Serialize(s, RizoCastJsonContext.Default.RuntimeStatus)));
    private void OnDetectionChanged(object? sender, HardwareDetectionStatus s) => Broadcast(WrapEnvelope("detection", Serialize(s, RizoCastJsonContext.Default.HardwareDetectionStatus)));
    private void OnCatalogUpdated(object? sender, CaptureCatalog c) => Broadcast(WrapEnvelope("catalog", Serialize(c, RizoCastJsonContext.Default.CaptureCatalog)));

    private void Broadcast(byte[] envelope)
    {
        if (_disposed) return;
        foreach (var (_, ch) in _channels) ch.Writer.TryWrite(envelope);
    }

    // ── Envelope builders (reuse StateProjections + the REST status builders) ────
    private async Task<byte[]> BuildSnapshotEnvelopeAsync(CancellationToken ct)
    {
        var cfg = _configStore.Current;
        var snapshot = new StateSnapshot
        {
            Config = cfg,
            Sources = StateProjections.BuildSourceList(_pool),
            Devices = StateProjections.BuildDeviceList(cfg),
            Catalog = _detection.LatestCatalog ?? CaptureEndpoints.EmptyCatalog(),
            Monitors = await EnumerateMonitorsSafeAsync(ct).ConfigureAwait(false),
            Detection = _detection.GetStatus(),
            Runtime = _runtime.Current,
            Capture = CaptureEndpoints.BuildCaptureStatus(cfg, _lifecycle.GetStatus()),
        };
        return WrapEnvelope("snapshot", Serialize(snapshot, RizoCastJsonContext.Default.StateSnapshot));
    }

    private byte[] BuildConfigEnvelope(SourceConfig cfg)
    {
        var update = new ConfigUpdate
        {
            Config = cfg,
            Sources = StateProjections.BuildSourceList(_pool),
            Devices = StateProjections.BuildDeviceList(cfg),
        };
        return WrapEnvelope("config", Serialize(update, RizoCastJsonContext.Default.ConfigUpdate));
    }

    private byte[] BuildCaptureEnvelope(CaptureLifecycleStatus lifecycle)
        => WrapEnvelope("capture", Serialize(CaptureEndpoints.BuildCaptureStatus(_configStore.Current, lifecycle), RizoCastJsonContext.Default.CaptureStatus));

    private async Task<CaptureCatalogMonitors> EnumerateMonitorsSafeAsync(CancellationToken ct)
    {
        // Monitor enumeration can throw on a headless box; the snapshot must still go out, so fall
        // back to an empty list (the UI shows "no monitors", same as the REST endpoint's error path).
        try { return await _enumerator.EnumerateMonitorsAsync(ct).ConfigureAwait(false); }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "state-feed monitor enumeration failed; sending empty list");
            return new CaptureCatalogMonitors { Devices = Array.Empty<DesktopMonitor>() };
        }
    }

    // ── Client→server receive loop: subscribe/unsubscribe levels ─────────────────
    private async Task ReceiveLoopAsync(WebSocket socket, ConcurrentDictionary<string, byte> subs, CancellationToken ct)
    {
        var buffer = new byte[1024];
        while (socket.State == WebSocketState.Open)
        {
            var result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return;
            if (result.MessageType != WebSocketMessageType.Text || result.Count == 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(buffer, 0, result.Count));
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                var name = root.TryGetProperty("data", out var d) && d.TryGetProperty("deviceName", out var n) ? n.GetString() : null;
                if (string.IsNullOrEmpty(name)) continue;
                if (type == "subscribe-levels") subs[name] = 0;
                else if (type == "unsubscribe-levels") subs.TryRemove(name, out _);
            }
            catch (JsonException) { /* ignore malformed client frame */ }
        }
    }

    // ── Per-connection levels pump (~10 Hz while subscriptions exist) ────────────
    private async Task PumpLevelsAsync(Channel<byte[]> channel, ConcurrentDictionary<string, byte> subs, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(LevelsInterval);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            if (subs.IsEmpty) continue;
            foreach (var name in subs.Keys)
            {
                var dto = StateProjections.BuildLevels(_levels.TryRead(name));
                var msg = new DeviceLevelsMessage { DeviceName = name, Levels = dto };
                channel.Writer.TryWrite(WrapEnvelope("levels", Serialize(msg, RizoCastJsonContext.Default.DeviceLevelsMessage)));
            }
        }
    }

    // ── Wire helpers (mirror CaptureFeedBroadcaster) ─────────────────────────────
    private static byte[] Serialize<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
        => JsonSerializer.SerializeToUtf8Bytes(value, info);

    private static byte[] WrapEnvelope(string type, byte[] dataBytes)
    {
        using var buffer = new MemoryStream(dataBytes.Length + 32);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("type", type);
            writer.WritePropertyName("data");
            writer.WriteRawValue(dataBytes, skipInputValidation: true);
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }

    private static async Task ForwardChannelAsync(WebSocket socket, Channel<byte[]> channel, CancellationToken ct)
    {
        while (await channel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            while (channel.Reader.TryRead(out var bytes))
            {
                if (socket.State != WebSocketState.Open) return;
                await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
    }
}
```

- [ ] **Step 2: Extract the two helper builders `CaptureEndpoints` must now expose.** In `CaptureEndpoints.cs` make the capture-status builder and the empty-catalog helper reusable (they're currently inline in `GetStatus`/`GetCatalog`):

```csharp
/// <summary>Builds the CaptureStatus DTO (shared by GET /api/capture/status and the state feed).</summary>
internal static CaptureStatus BuildCaptureStatus(SourceConfig cfg, CaptureLifecycleStatus lifecycle)
{
    var pipelineHoldsDevice = lifecycle.Pipeline != LifecycleStateValue.Closed;
    return new CaptureStatus
    {
        Video = new CaptureChannelStatus { DeviceId = (cfg.VideoSources.Count > 0 ? cfg.VideoSources[0].DeviceId : null) ?? string.Empty, Open = pipelineHoldsDevice },
        Audio = new CaptureChannelStatus { DeviceId = (cfg.AudioSources.Count > 0 ? cfg.AudioSources[0].DeviceId : null) ?? string.Empty, Open = pipelineHoldsDevice },
        Lifecycle = lifecycle,
    };
}
```

Make the existing private `EmptyCatalog()` `internal static`. Re-point `GetStatus` to `return Results.Json(BuildCaptureStatus(configStore.Current, lifecycle.GetStatus()), …);`.

- [ ] **Step 3: Build.** `dotnet build src/RizoCast.Source/RizoCast.Source.csproj` — Expected: succeeds. Fix any namespace/using gaps the compiler flags (the consumed types all already exist in the project).
- [ ] **Step 4: Stage and report.** `git add` the new file + `CaptureEndpoints.cs`.

### Task 1.4: Wire the endpoint + DI; delete the old broadcasters

**Files:**
- Modify: `src/RizoCast.Source/Api/SourceEndpointMapper.cs`
- Modify: `src/RizoCast.Source/SourceServicesExtensions.cs`
- Delete: `src/RizoCast.Source/Runtime/RuntimeStatusBroadcaster.cs`, `src/RizoCast.Source/Capture/CaptureFeedBroadcaster.cs`

- [ ] **Step 1: Replace the two `app.Map(...)` WS blocks** (the `/api/runtime/status/ws` block at lines ~54–70 and `/api/capture/feed/ws` at ~81–97) with a single:

```csharp
app.Map("/api/state/ws", async (
    HttpContext context,
    StateFeedBroadcaster broadcaster,
    IHostApplicationLifetime appLifetime) =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, appLifetime.ApplicationStopping);
    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    await broadcaster.PumpAsync(socket, cts.Token);
});
```

- [ ] **Step 2: Swap DI registration.** In `SourceServicesExtensions.cs` replace:

```csharp
builder.Services.AddSingleton<RuntimeStatusBroadcaster>();
builder.Services.AddSingleton<CaptureFeedBroadcaster>();
```

with:

```csharp
builder.Services.AddSingleton<StateFeedBroadcaster>();
```

(Keep `SourceRuntimeState`/`IRuntimeStateProvider` registrations — the broadcaster consumes the provider.)

- [ ] **Step 3: Delete** `RuntimeStatusBroadcaster.cs` and `CaptureFeedBroadcaster.cs`. Remove any now-dangling `using` referencing them.

- [ ] **Step 4: Build.** `dotnet build src/RizoCast.Source/RizoCast.Source.csproj` — Expected: succeeds with no references to the deleted types.
- [ ] **Step 5: Stage and report.** `git add -A` the four touched/deleted files.

### Task 1.5: Integration test — `/api/state/ws` emits a snapshot

**Files:**
- Create/modify: `tests/RizoCast.Source.IntegrationTests/StateFeedTests.cs`

**Interfaces:**
- Consumes: the existing `SourceHostFixture` (spawns `Source.Host.exe`, exposes the admin base URL/port).

- [ ] **Step 1: Write the test** (connect a `ClientWebSocket` to `/api/state/ws`, read the first frame, assert it's a `snapshot` carrying the expected slices). Follow the fixture pattern in `tests/RizoCast.Source.IntegrationTests/SourceApiTests.cs` for host spawn + base address.

```csharp
using System;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace RizoCast.Source.IntegrationTests;

[Collection("source-host")] // match the existing collection/fixture wiring in SourceApiTests
public sealed class StateFeedTests
{
    private readonly SourceHostFixture _fixture;
    public StateFeedTests(SourceHostFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task StateWs_OnConnect_SendsSnapshotWithAllSlices()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var ws = new ClientWebSocket();
        var uri = new Uri(_fixture.BaseAddress.Replace("http", "ws").TrimEnd('/') + "/api/state/ws");
        await ws.ConnectAsync(uri, cts.Token);

        var buffer = new byte[64 * 1024];
        var result = await ws.ReceiveAsync(buffer, cts.Token);
        using var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(buffer, 0, result.Count));
        var root = doc.RootElement;

        Assert.Equal("snapshot", root.GetProperty("type").GetString());
        var data = root.GetProperty("data");
        foreach (var slice in new[] { "config", "sources", "devices", "catalog", "monitors", "detection", "runtime", "capture" })
        {
            Assert.True(data.TryGetProperty(slice, out _), $"snapshot missing '{slice}'");
        }
    }
}
```

(Adjust the fixture accessor names — `BaseAddress`/collection name — to whatever `SourceApiTests` already uses; the recon noted the fixture writes a dynamic `listener.port`.)

- [ ] **Step 2: Run it.** `dotnet test tests/RizoCast.Source.IntegrationTests/ --filter StateWs_OnConnect_SendsSnapshotWithAllSlices` — Expected: PASS.
- [ ] **Step 3: Run the default suite** to confirm nothing regressed: `pwsh tests/run-source-tests.ps1 -Suite default` — Expected: green.
- [ ] **Step 4: Stage and report.**

---

## Phase 2 — Client: single provider + rewiring

### Task 2.1: Client contracts — add `id` + message DTOs

**Files:**
- Modify: `clients/SourceAdminClient/src/api/contracts.ts`

- [ ] **Step 1: Add `id` to `VirtualDevice`** (just under `name`, ~line 206):

```typescript
  /** Stable internal device id (`dev-` + 4 hex), server-authoritative. Used to address edit/delete
   *  targets instead of array index so live cross-tab config updates can't hit the wrong row (ADR-0065).
   *  Always present from the server snapshot; `newVirtualDevice` mints one for a brand-new device. */
  id: string;
```

- [ ] **Step 2: Add the message DTOs** near `SourceListResponse`/`DeviceListResponse`:

```typescript
/** Payload of a `config` state message — raw config + its two derived projections (ADR-0065). */
export interface ConfigUpdate {
  config: SourceConfig;
  sources: SourceListResponse;
  devices: DeviceListResponse;
}

/** Full snapshot pushed on every `/api/state/ws` (re)connect (ADR-0065). */
export interface StateSnapshot {
  config: SourceConfig;
  sources: SourceListResponse;
  devices: DeviceListResponse;
  catalog: CaptureCatalog;
  monitors: CaptureCatalogMonitors;
  detection: HardwareDetectionStatus;
  runtime: RuntimeStatus;
  capture: CaptureStatus;
}

/** Payload of a `levels` state message — one device's levels (ADR-0065). */
export interface DeviceLevelsMessage {
  deviceName: string;
  levels: DeviceLevelsResponse;
}
```

- [ ] **Step 3: Typecheck.** Run: `cd clients/SourceAdminClient && npx tsc --noEmit` — Expected: new types resolve; existing `VirtualDevice` literals that omit `id` will error in the next tasks (poolModel) — that's expected and fixed in Task 2.7.
- [ ] **Step 4: Stage and report.**

### Task 2.2: `StateProvider` + reader hooks

**Files:**
- Create: `clients/SourceAdminClient/src/state/StateProvider.tsx`

**Interfaces:**
- Produces (exports): `StateProvider`, `useConnection()`, `useStateConfig()`, `useStateSources()`, `useStateDevices()`, `useStateCatalog()`, `useStateMonitors()`, `useStateDetection()`, `useRuntimeStatus()`, `useCaptureStatus()`, `useDeviceLevels(deviceName: string)`.

- [ ] **Step 1: Write the provider.** Single WS, same backoff as the old hooks, full-snapshot replace on (re)connect, targeted updates, ref-counted levels subscriptions with a pre-open queue.

```tsx
import { createContext, useCallback, useContext, useEffect, useRef, useState, type ReactNode } from 'react';
import type {
  CaptureCatalog, CaptureCatalogMonitors, CaptureStatus, ConfigUpdate, DeviceLevelsMessage,
  DeviceLevelsResponse, DeviceListResponse, HardwareDetectionStatus, RuntimeStatus, SourceConfig,
  SourceListResponse, StateSnapshot,
} from '../api/contracts';

export type ConnState = 'connecting' | 'open' | 'closed';
const BACKOFF_MS = [0, 1_000, 2_000, 4_000, 10_000];

interface StateValue {
  connection: ConnState;
  config: SourceConfig | null;
  sources: SourceListResponse | null;
  devices: DeviceListResponse | null;
  catalog: CaptureCatalog | null;
  monitors: CaptureCatalogMonitors | null;
  detection: HardwareDetectionStatus | null;
  runtime: RuntimeStatus | null;
  capture: CaptureStatus | null;
  levelsByDevice: Record<string, DeviceLevelsResponse>;
  subscribeLevels: (deviceName: string) => void;
  unsubscribeLevels: (deviceName: string) => void;
}

const Ctx = createContext<StateValue | null>(null);

/** Owns the single `/api/state/ws`. Holds every read slice; a (re)connect snapshot replaces all
 *  slices atomically (this is the "re-read everything on reconnect" requirement). ADR-0065. */
export function StateProvider({ children }: { children: ReactNode }): React.JSX.Element {
  const [connection, setConnection] = useState<ConnState>('connecting');
  const [snap, setSnap] = useState<Omit<StateValue, 'connection' | 'levelsByDevice' | 'subscribeLevels' | 'unsubscribeLevels'>>({
    config: null, sources: null, devices: null, catalog: null, monitors: null, detection: null, runtime: null, capture: null,
  });
  const [levelsByDevice, setLevels] = useState<Record<string, DeviceLevelsResponse>>({});

  const wsRef = useRef<WebSocket | null>(null);
  const subsRef = useRef<Map<string, number>>(new Map()); // deviceName -> refcount

  const send = (obj: unknown): void => {
    const ws = wsRef.current;
    if (ws && ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify(obj));
  };

  const subscribeLevels = useCallback((name: string) => {
    const n = (subsRef.current.get(name) ?? 0) + 1;
    subsRef.current.set(name, n);
    if (n === 1) send({ type: 'subscribe-levels', data: { deviceName: name } });
  }, []);
  const unsubscribeLevels = useCallback((name: string) => {
    const n = (subsRef.current.get(name) ?? 0) - 1;
    if (n <= 0) {
      subsRef.current.delete(name);
      send({ type: 'unsubscribe-levels', data: { deviceName: name } });
      setLevels((m) => { const { [name]: _drop, ...rest } = m; return rest; });
    } else {
      subsRef.current.set(name, n);
    }
  }, []);

  useEffect(() => {
    let cancelled = false;
    let attempt = 0;
    let reconnectTimer: number | null = null;

    const connect = (): void => {
      if (cancelled) return;
      setConnection('connecting');
      const proto = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
      const ws = new WebSocket(`${proto}//${window.location.host}/api/state/ws`);
      wsRef.current = ws;

      ws.onopen = () => {
        if (cancelled) return;
        attempt = 0;
        setConnection('open');
        // Re-assert any live levels subscriptions after a reconnect.
        for (const name of subsRef.current.keys()) ws.send(JSON.stringify({ type: 'subscribe-levels', data: { deviceName: name } }));
      };
      ws.onmessage = (ev) => {
        if (cancelled || typeof ev.data !== 'string') return;
        try {
          const msg = JSON.parse(ev.data) as { type: string; data: unknown };
          switch (msg.type) {
            case 'snapshot': { const s = msg.data as StateSnapshot; setSnap({ ...s }); break; }
            case 'config': { const u = msg.data as ConfigUpdate; setSnap((p) => ({ ...p, config: u.config, sources: u.sources, devices: u.devices })); break; }
            case 'catalog': setSnap((p) => ({ ...p, catalog: msg.data as CaptureCatalog })); break;
            case 'monitors': setSnap((p) => ({ ...p, monitors: msg.data as CaptureCatalogMonitors })); break;
            case 'detection': setSnap((p) => ({ ...p, detection: msg.data as HardwareDetectionStatus })); break;
            case 'runtime': setSnap((p) => ({ ...p, runtime: msg.data as RuntimeStatus })); break;
            case 'capture': setSnap((p) => ({ ...p, capture: msg.data as CaptureStatus })); break;
            case 'levels': { const l = msg.data as DeviceLevelsMessage; setLevels((m) => ({ ...m, [l.deviceName]: l.levels })); break; }
            // Unknown types ignored — forward-compatible.
          }
        } catch { /* malformed frame — next one likely fine */ }
      };
      ws.onerror = () => { /* close handles reconnect */ };
      ws.onclose = () => {
        if (cancelled) return;
        setConnection('closed');
        const delay = BACKOFF_MS[Math.min(attempt, BACKOFF_MS.length - 1)] ?? 10_000;
        attempt += 1;
        reconnectTimer = window.setTimeout(connect, delay);
      };
    };

    connect();
    return () => {
      cancelled = true;
      if (reconnectTimer !== null) window.clearTimeout(reconnectTimer);
      try { wsRef.current?.close(1000, 'app unmount'); } catch { /* already closed */ }
    };
  }, []);

  const value: StateValue = { connection, ...snap, levelsByDevice, subscribeLevels, unsubscribeLevels };
  return <Ctx.Provider value={value}>{children}</Ctx.Provider>;
}

function useStateCtx(): StateValue {
  const v = useContext(Ctx);
  if (v === null) throw new Error('useState* must be used inside <StateProvider>');
  return v;
}

export const useConnection = (): ConnState => useStateCtx().connection;
export const useStateConfig = (): SourceConfig | null => useStateCtx().config;
export const useStateSources = (): SourceListResponse | null => useStateCtx().sources;
export const useStateDevices = (): DeviceListResponse | null => useStateCtx().devices;
export const useStateCatalog = (): CaptureCatalog | null => useStateCtx().catalog;
export const useStateMonitors = (): CaptureCatalogMonitors | null => useStateCtx().monitors;
export const useStateDetection = (): HardwareDetectionStatus | null => useStateCtx().detection;
export const useRuntimeStatus = (): { status: RuntimeStatus | null; connection: ConnState } => {
  const { runtime, connection } = useStateCtx();
  return { status: runtime, connection };
};
export const useCaptureStatus = (): CaptureStatus | null => useStateCtx().capture;

/** Subscribe to a device's levels for the component's lifetime; returns the latest reading or null. */
export function useDeviceLevels(deviceName: string): DeviceLevelsResponse | null {
  const { levelsByDevice, subscribeLevels, unsubscribeLevels } = useStateCtx();
  useEffect(() => {
    subscribeLevels(deviceName);
    return () => unsubscribeLevels(deviceName);
  }, [deviceName, subscribeLevels, unsubscribeLevels]);
  return levelsByDevice[deviceName] ?? null;
}
```

- [ ] **Step 2: Typecheck.** `npx tsc --noEmit` (expect errors only in not-yet-migrated consumers, which later tasks fix). Fix any typos in this file.
- [ ] **Step 3: Stage and report.**

### Task 2.3: Mount `StateProvider`; keep QueryClient for mutations only

**Files:**
- Modify: `clients/SourceAdminClient/src/main.tsx`, `clients/SourceAdminClient/src/App.tsx`

- [ ] **Step 1:** In `App.tsx` replace `<CaptureFeedProvider>…</CaptureFeedProvider>` with `<StateProvider>…</StateProvider>` (import from `./state/StateProvider`); remove the `useCaptureFeed` import.
- [ ] **Step 2:** Leave `main.tsx`'s `QueryClientProvider` in place (mutations still use it). No change needed beyond confirming it wraps `App`.
- [ ] **Step 3: Typecheck.** `npx tsc --noEmit` — Expected: `App.tsx` clean.
- [ ] **Step 4: Stage and report.**

### Task 2.4: Header + CaptureStatusBar read from state; add Viewers

**Files:**
- Modify: `clients/SourceAdminClient/src/components/Header.tsx`, `clients/SourceAdminClient/src/components/CaptureStatusBar.tsx`

- [ ] **Step 1: Header.** Change the import from `../hooks/useRuntimeStatus` to `../state/StateProvider`; the call `const { status, connection } = useRuntimeStatus();` keeps working (same shape).
- [ ] **Step 2: CaptureStatusBar.** Replace `const { status, error } = useCaptureFeed();` with:

```tsx
const status = useCaptureStatus();
const connection = useConnection();
const runtime = useRuntimeStatus().status;
const error = connection === 'closed' ? 'Disconnected' : null;
```

(import `useCaptureStatus, useConnection, useRuntimeStatus` from `../state/StateProvider`.) Keep the existing disconnect banner (now keyed off `error`/`connection`) and the `status === null` guard.

- [ ] **Step 3: Add the Viewers element** inside the status-bar inner row, after `ConsumerBreakdown`:

```tsx
<span className="capture-status-bar__viewers">
  Viewers: <strong>{runtime?.rtsp?.clients ?? 0}</strong>
</span>
```

- [ ] **Step 4: Add minimal CSS** for `.capture-status-bar__viewers` in the existing stylesheet (mirror `.capture-status-bar__consumers` spacing).
- [ ] **Step 5: Typecheck + build.** `npx tsc --noEmit && npm run build` — Expected: both components compile.
- [ ] **Step 6: Stage and report.**

### Task 2.5: Strip read queries; rewire pages to state hooks

**Files:**
- Modify: `src/api/queries.ts`, `src/pages/Sources/SourcesPage.tsx`, `src/pages/Devices/DevicesPage.tsx`, `src/pages/Hardware/HardwarePage.tsx`, `src/pages/Network/NetworkPage.tsx`, `src/pages/Devices/DeviceEditor.tsx`

- [ ] **Step 1: `queries.ts`** — delete `useSourceConfig`, `useSources`, `useDevices`, `useCaptureCatalog`, `useDesktopMonitors`, `useCaptureStatus`, `useHardwareDetectionStatus` and the `QK` keys they used. Keep `useUpdateSourceConfig`, `useProvisionTls`, `useReprobe`, `useRebuild` but **remove their `onSuccess`/`onSettled` `invalidateQueries` calls** (the WS `config`/`catalog`/`detection` pushes now refresh state). Keep `useQueryClient` import only if still referenced; otherwise drop it. Keep `ApiError` re-export.

- [ ] **Step 2: Page loaders.** Each page currently gates on `config.isPending`/`config.isError`. Replace with a `null`-check on the state slice. For example, `DevicesPage`:

```tsx
const config = useStateConfig();
if (config === null) {
  return <section className="page"><p className="page__hint">Connecting…</p></section>;
}
return <section className="page"><DevicesView initial={config} /></section>;
```

Apply the same pattern to `SourcesPage` (gate on `useStateConfig()`), `NetworkPage` (gate on `useStateConfig()`), and `HardwarePage` (`const normalized = config ? normalizeSourceConfig(config) : null;`).

- [ ] **Step 3: Inside the views**, swap the data hooks:
  - `SourcesView`: `useCaptureCatalog()` → `useStateCatalog()`, `useDesktopMonitors()` → `useStateMonitors()`. These now return `T | null` directly (not `{data}`), so `const catalog = useStateCatalog();` and `const monitors = useStateMonitors()?.devices ?? null;`.
  - `DevicesView`: `useDevices()` → `useStateDevices()`; `entryByName` builds from `useStateDevices()?.devices ?? []`.
  - `HardwarePage`: `useCaptureCatalog()` → `useStateCatalog()`, `useHardwareDetectionStatus()` → `useStateDetection()`. Keep `useReprobe()`/`useRebuild()` mutations.
  - `DeviceEditor`: `useCaptureCatalog()` → `useStateCatalog()`, `useDesktopMonitors()` → `useStateMonitors()`; adjust the `?.data` accessors to direct values.

- [ ] **Step 4: Typecheck + build.** `npx tsc --noEmit && npm run build` — Expected: no remaining references to the deleted query hooks.
- [ ] **Step 5: Stage and report.**

### Task 2.6: Levels over the WS

**Files:**
- Modify: `clients/SourceAdminClient/src/pages/Devices/DeviceLevelsPoll.tsx`

- [ ] **Step 1: Rewrite** the component to use the subscription hook, preserving its render-prop API so `DevicesPage` is unchanged:

```tsx
import { useDeviceLevels } from '../../state/StateProvider';
import type { DeviceLevelsResponse } from '../../api/contracts';

/** Subscribes to a device's levels over the single state WS (ADR-0065) and renders via `render`.
 *  Subscription starts on mount and is released on unmount (ref-counted in StateProvider). */
export function DeviceLevelsPoll({
  deviceName,
  render,
}: {
  deviceName: string;
  render: (levels: DeviceLevelsResponse | null) => React.JSX.Element;
}): React.JSX.Element {
  const levels = useDeviceLevels(deviceName);
  return render(levels);
}
```

- [ ] **Step 2: Typecheck + build.** `npx tsc --noEmit && npm run build` — Expected: clean.
- [ ] **Step 3: Stage and report.**

### Task 2.7: Delete dead hook files; `newVirtualDevice` mints an id

**Files:**
- Delete: `src/hooks/useRuntimeStatus.ts`, `src/hooks/useCaptureFeed.tsx`
- Modify: `src/lib/poolModel.ts`

- [ ] **Step 1: Delete** the two hook files. Grep to confirm no remaining imports: `cd clients/SourceAdminClient && npx tsc --noEmit` should report no missing-module errors.
- [ ] **Step 2: `newVirtualDevice` mints `id`.** Update it to include a fresh id (server is the dedup backstop, so a plain random is fine):

```typescript
export function newVirtualDevice(name: string): VirtualDevice {
  let hex = '';
  for (let i = 0; i < 4; i++) hex += Math.floor(Math.random() * 16).toString(16);
  return {
    id: `dev-${hex}`,
    name,
    mountPrefix: 'devices',
    videoSourceIds: [],
    audioSourceIds: [],
    video: { codec: 'h264', bitrateKbps: 4000, frameRateFps: 30, gopSeconds: 1.6 },
    audio: { codec: 'aac', bitrateKbps: 128 },
    output: { width: 1280, height: 720 },
    processing: null,
  };
}
```

- [ ] **Step 3: Typecheck + build.** `npx tsc --noEmit && npm run build` — Expected: clean (the `VirtualDevice` literal now satisfies the required `id`).
- [ ] **Step 4: Stage and report.**

---

## Phase 3 — Stable-`id` edit targets

### Task 3.1: Devices page — address edit/delete by `id`

**Files:**
- Modify: `clients/SourceAdminClient/src/pages/Devices/DevicesPage.tsx`

- [ ] **Step 1: Change `EditorState`** from index- to id-based:

```tsx
type EditorState = { mode: 'closed' } | { mode: 'add' } | { mode: 'edit'; id: string };
```

- [ ] **Step 2: Resolve the editing device by id** and fix the open/commit/delete handlers:

```tsx
const editingDevice = editor.mode === 'edit' ? devices.find((d) => d.id === editor.id) ?? null : null;
```

In `onCommit`:

```tsx
const next = editor.mode === 'edit'
  ? devices.map((d) => (d.id === editor.id ? device : d)) // map by id; a rename still hits the right slot
  : (() => {
      const dup = devices.findIndex((d) => d.id === device.id);
      return dup >= 0 ? devices.map((d, i) => (i === dup ? device : d)) : [...devices, device];
    })();
```

In `onDelete`, take the device (already by index in the row map) but filter by id:

```tsx
const onDelete = useCallback((target: VirtualDevice) => {
  setConfirm({
    open: true,
    message: `Delete device "${target.name}" (mount /devices/${target.name})?`,
    onConfirm: () => {
      setPreviewName((cur) => (cur === target.name ? null : cur));
      persistDevices(devices.filter((d) => d.id !== target.id), 'Device deleted');
      setConfirm({ open: false });
    },
  });
}, [devices, persistDevices]);
```

- [ ] **Step 3: Update the row map** to pass identity, not index: the Edit button calls `setEditor({ mode: 'edit', id: d.id })`; the Delete button calls `onDelete(d)`. Keep `key={d.id}` (switch the list key from `d.name` to `d.id`).
- [ ] **Step 4: `takenNames`** still excludes the editing device by name: `takenNames.filter((n) => n !== editingDevice?.name)` — unchanged (name uniqueness is the mount constraint).
- [ ] **Step 5: Typecheck + build.** `npx tsc --noEmit && npm run build` — Expected: clean.
- [ ] **Step 6: Stage and report.**

### Task 3.2: Sources page — address edit/delete by `id`

**Files:**
- Modify: `clients/SourceAdminClient/src/pages/Sources/SourcesPage.tsx`

- [ ] **Step 1: Change the editor state** to carry the source `id` instead of index:

```tsx
type VideoEditorState =
  | { mode: 'closed' } | { mode: 'picking' }
  | { mode: 'adding'; draft: VideoPoolSource }
  | { mode: 'editing'; id: string; draft: VideoPoolSource };
// (mirror for AudioEditorState)
```

- [ ] **Step 2: Commit maps by id:**

```tsx
const onVideoCommit = useCallback((source: VideoPoolSource) => {
  const next = videoEditor.mode === 'editing'
    ? videoSources.map((s) => (s.id === videoEditor.id ? source : s))
    : [...videoSources, source];
  persistSources(next, audioSources, videoEditor.mode === 'editing' ? 'Video source updated' : 'Video source added');
  setVideoEditor({ mode: 'closed' });
}, [videoEditor, videoSources, audioSources, persistSources]);
```

(mirror for `onAudioCommit`.)

- [ ] **Step 3: Delete filters by id.** In `onVideoDelete`/`onAudioDelete`, the cascade already removes the source's id from devices; change the pool filter from `videoSources.filter((_, i) => i !== index)` to `videoSources.filter((s) => s.id !== target.id)` (and audio likewise). Change the handler signatures to take the source (the row already has it) or look it up by id.
- [ ] **Step 4: Row wiring.** The Edit button calls `setVideoEditor({ mode: 'editing', id: s.id, draft: s })`; Delete passes the source. Keep `key={s.id}`.
- [ ] **Step 5: Typecheck + build.** `npx tsc --noEmit && npm run build` — Expected: clean.
- [ ] **Step 6: Stage and report.**

---

## Phase 4 — Docs, ADR, host-smoke gate

### Task 4.1: ADR-0065

**Files:**
- Create: `docs/adr/0065-single-state-websocket.md`
- Modify: `docs/adr/README.md` (index)

- [ ] **Step 1: Write the ADR** (status Proposed) covering: the consolidation of the two admin WS + REST reads + levels poll into `/api/state/ws`; the message catalog; the per-connection levels subscription and why resurrecting a levels stream is safe now (device-scoped, gated, ~10 Hz vs the wide per-source 10 Hz fan-out removed in ADR-0057 (d)); `VirtualDevice.Id` (server-authoritative mint, not in mount path); last-writer-wins unchanged (ADR-0010); control-vs-media-plane unaffected; REST GETs retained for Receiver + tests. Reference the spec.
- [ ] **Step 2: Add the index row** in `docs/adr/README.md`.
- [ ] **Step 3: Stage and report.**

### Task 4.2: Sync the contract docs

**Files:**
- Modify: `docs/api.md`, `docs/contracts.md`, `docs/ux/source-admin.md`, `technical-design-document.md`, `CLAUDE.md`

- [ ] **Step 1: `docs/api.md` + TDD §API** — add `GET /api/state/ws` and its message catalog (server→client + client→server); remove `/api/runtime/status/ws` and `/api/capture/feed/ws`.
- [ ] **Step 2: `docs/contracts.md`** — document `StateSnapshot`/`ConfigUpdate`/`DeviceLevelsMessage` and the new `VirtualDevice.id` field.
- [ ] **Step 3: `docs/ux/source-admin.md`** — describe the single-channel data flow + the Viewers element.
- [ ] **Step 4: `CLAUDE.md` §Architectural invariants** — add one line establishing `/api/state/ws` as the admin read/update channel (snapshot-on-reconnect; REST only for commands + MJPEG preview).
- [ ] **Step 5: Stage and report.**

### Task 4.3: Full build + integration + host-smoke gate

- [ ] **Step 1: Solution build.** `dotnet build` (the Source + Contracts + tests) — Expected: 0 errors.
- [ ] **Step 2: Client build.** `cd clients/SourceAdminClient && npm run build` — Expected: 0 TS errors, Vite bundle emitted to `wwwroot/admin/`.
- [ ] **Step 3: Integration suite.** `pwsh tests/run-source-tests.ps1 -Suite default` — Expected: green, including the new `StateFeedTests`.
- [ ] **Step 4: Operator host-smoke gate** (this is the acceptance gate — no unit tests for Source feature work). Verify with the operator:
  - Open the admin UI in **two** browser tabs; create/edit/delete a device in one → the other updates live (no reload).
  - Kill and restart `Source.Host.exe` → both tabs show "Connecting…", then auto-recover with a fresh snapshot (all data re-read).
  - Open a device preview → audio levels animate (over the WS); close it → levels stop.
  - Status bar shows a live **Viewers: N** that increments when a VLC/RTSP client connects to a device mount.
  - Hardware reprobe → catalog/detection update live in the Hardware tab.
- [ ] **Step 5: Stage and report** the full changeset; **await explicit operator approval before any commit**.

---

## Self-review

**Spec coverage:** §3 endpoint/protocol → Tasks 0.2/0.3/1.3/1.4; §4 server → 1.1–1.4; §5 client → 2.1–2.7; §6 multi-tab (id targets) → 3.1/3.2 + 0.4 (server-authoritative id); §7 Viewers → 2.4; §8 ADR/docs → 4.1/4.2; `VirtualDevice.id` → 0.1/0.4/2.1/2.7. All covered.

**Placeholder scan:** No silent placeholders. Two spots are explicitly flagged as "confirm against the actual file" because they depend on code not fully quoted in recon — the integration-test fixture accessor names (Task 1.5) and the exact detection-status mutation call sites (Task 1.1 Step 3); everything else is concrete code.

**Type consistency:** `StateSnapshot`/`ConfigUpdate`/`DeviceLevelsMessage` field names match across C# (Task 0.2) and TS (Task 2.1); `BuildSourceList`/`BuildDeviceList`/`BuildLevels` and `BuildCaptureStatus`/`EmptyCatalog` are defined in 1.2/1.3 before the broadcaster consumes them; hook names in `StateProvider` (2.2) match their consumers (2.4/2.5/2.6).

**Open items carried from spec §10:** runtime already exposes `StateChanged` (recon confirmed); detection gets a new `StatusChanged` (Task 1.1); Viewers uses `RuntimeRtspInfo.Clients` (recon confirmed authoritative); `@tanstack/react-query` kept for mutations (Task 2.5).
