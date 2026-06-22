using System.Collections.Generic;
using RizoCast.Contracts.Runtime;

namespace RizoCast.Contracts.Source;

/// <summary>
/// Live per-device runtime state (ADR-0065): whether the device's RTSP media is currently
/// prepared (active) and how many RTSP clients are playing its mount (viewers, best-effort native).
/// </summary>
public sealed record DeviceRuntimeEntry
{
    /// <summary>Virtual device name (matches <see cref="VirtualDevice.Name"/>).</summary>
    public required string Name { get; init; }
    /// <summary>True while the device's RTSP shared media is prepared (≥1 client has issued DESCRIBE/SETUP).</summary>
    public required bool Active { get; init; }
    /// <summary>Number of RTSP clients that have sent a PLAY request for this device's mount (best-effort; resets to 0 on media-unprepared).</summary>
    public required int Viewers { get; init; }
}

/// <summary>
/// Broadcast payload carrying the current number of admin UI browsers connected to the state
/// WebSocket. Pushed to ALL existing connections when a new client connects or an existing one
/// disconnects (ADR-0065).
/// </summary>
public sealed record AdminConnections
{
    /// <summary>Number of admin UI browsers currently connected to the state WebSocket.</summary>
    public required int Count { get; init; }
}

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
    /// <summary>Number of admin UI browsers currently connected to the state WebSocket. ADR-0065.</summary>
    public required int AdminConnections { get; init; }
    /// <summary>
    /// Per-device live runtime: active (media prepared) + viewer count (RTSP PLAY clients).
    /// Derived from <c>media-prepared</c>/<c>media-unprepared</c> (robust) and <c>play-request</c>
    /// (best-effort native). ADR-0065.
    /// </summary>
    public required IReadOnlyList<DeviceRuntimeEntry> DeviceRuntime { get; init; }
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
