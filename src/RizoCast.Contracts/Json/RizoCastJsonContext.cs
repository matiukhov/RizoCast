using System.Text.Json.Serialization;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Receiver;
using RizoCast.Contracts.Runtime;
using RizoCast.Contracts.Source;

namespace RizoCast.Contracts.Json;

/// <summary>
/// Single System.Text.Json source-generated serializer context for every DTO exchanged
/// between Source.Host and SourceAdminClient (and persisted to disk). Reflection-based
/// serialization is forbidden across the codebase — every type wired here is the only
/// sanctioned shape on the wire.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    UseStringEnumConverter = true,
    GenerationMode = JsonSourceGenerationMode.Default,
    // Emit null for present-but-null fields rather than omitting them. Required for round-trip
    // integrity when a DTO has `required` nullable properties (e.g. SourceConfig.Tls): STJ's
    // source-gen enforces `required` at deserialize time, so the property MUST appear even when
    // null. Omitting nulls broke the host's restart path.
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(SourceConfig))]
// Standalone accessors for the pool-source + virtual-device DTOs (ADR-0042/0044/0057), served by
// GET /api/sources / GET /api/devices. SourceConfig covers them transitively for round-trip, but the
// source generator emits a typed JsonTypeInfo<T> for standalone use only when registered directly.
[JsonSerializable(typeof(VideoPoolSource))]
[JsonSerializable(typeof(AudioPoolSource))]
[JsonSerializable(typeof(VirtualDevice))]
// GET /api/sources / GET /api/devices response envelopes (Block A5). DeviceListResponse carries the
// derived mount path + runnability verdict that are NOT stored in config.
[JsonSerializable(typeof(SourceListResponse))]
[JsonSerializable(typeof(DeviceListResponse))]
// Standalone TlsConfig accessor: hosts deserialize the bare `tls` slice pre-host (DI/config-store
// not up yet) and need a typed JsonTypeInfo<TlsConfig>, emitted only when registered directly
// (ADR-0037 — Kestrel HTTPS wiring, boot-time slice read).
[JsonSerializable(typeof(TlsConfig))]
[JsonSerializable(typeof(CaptureCatalog))]
// Live desktop-monitor enumeration (ADR-0040). Served by GET /api/capture/monitors, never
// cached into CaptureCatalog. CaptureCatalogMonitors recursively covers DesktopMonitor through
// the source generator (nested-type registration not required for the list element).
[JsonSerializable(typeof(CaptureCatalogMonitors))]
[JsonSerializable(typeof(CaptureStatus))]
[JsonSerializable(typeof(CaptureLifecycleStatus))]
[JsonSerializable(typeof(HardwareMapSnapshot))]
[JsonSerializable(typeof(HardwareDetectionStatus))]
// Device-scoped levels (ADR-0057 (d)) — GET /api/devices/{name}/levels.
[JsonSerializable(typeof(DeviceLevelsResponse))]
// Single-state WebSocket DTOs (ADR-0065): snapshot on connect, config update, levels stream,
// admin-connections count, per-device runtime status. Registered directly so the source-gen emits
// typed JsonTypeInfo<T> for the WS frame path in StateFeedBroadcaster.
[JsonSerializable(typeof(StateSnapshot))]
[JsonSerializable(typeof(ConfigUpdate))]
[JsonSerializable(typeof(DeviceLevelsMessage))]
[JsonSerializable(typeof(AdminConnections))]
// Per-device live runtime (ADR-0065): active + viewer count, pushed over the state WebSocket.
[JsonSerializable(typeof(DeviceRuntimeEntry))]
[JsonSerializable(typeof(DeviceRuntimeEntry[]))]
[JsonSerializable(typeof(RuntimeStatus))]
[JsonSerializable(typeof(ErrorResponse))]
// Receiver slice. Same source-gen-only rule: every top-level DTO crossing the Receiver's wire
// surface must appear here. RecordingFileInfo is serialised as an array (GET /api/recordings), so
// register the array type too — STJ source-gen needs the element-array shape declared explicitly.
[JsonSerializable(typeof(ReceiverConfig))]
[JsonSerializable(typeof(RuntimeStartRequest))]
[JsonSerializable(typeof(ReceiverRuntimeStatus))]
[JsonSerializable(typeof(MediaFactsSnapshot))]
[JsonSerializable(typeof(RecordingFileInfo))]
[JsonSerializable(typeof(RecordingFileInfo[]))]
// W2.4 D4 — flat wire shapes for /api/dash/status and /api/live. LiveSnapshot recursively
// covers its nested LiveDashInfo + LiveRecordingInfo through the source generator.
[JsonSerializable(typeof(DashStatusResponse))]
[JsonSerializable(typeof(LiveSnapshot))]
public sealed partial class RizoCastJsonContext : JsonSerializerContext
{
}
