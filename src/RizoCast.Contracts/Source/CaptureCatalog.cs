using System;
using System.Collections.Generic;

namespace RizoCast.Contracts.Source;

/// <summary>
/// Snapshot of every video/audio capture device + every encoder element discovered by the
/// hardware detection service. Returned by <c>GET /api/capture/catalog</c>. Shape mirrors
/// <see href="../../docs/contracts.md#capture-catalog-dto">contracts.md §Capture catalog DTO</see>.
/// </summary>
public sealed record CaptureCatalog
{
    /// <summary>Monotonically increasing counter bumped by every reprobe/rebuild. Independent of config revision — UI uses it to invalidate cached encoder/device lists without re-fetching config.</summary>
    public required int Revision { get; init; }

    /// <summary>UTC timestamp of the last successful detection. Surfaced in the UI so the operator can tell whether a probe is still pending.</summary>
    public required DateTimeOffset GeneratedAt { get; init; }

    public required CaptureCatalogVideo Video { get; init; }
    public required CaptureCatalogAudio Audio { get; init; }
    public required CodecMap CodecMap { get; init; }
}

/// <summary>Video half of the catalog payload. Separate wrapper record keeps the JSON shape (<c>video.devices</c>) symmetric with audio and lets each side grow independently (e.g. per-side metadata) without breaking the top-level DTO.</summary>
public sealed record CaptureCatalogVideo
{
    public required IReadOnlyList<VideoDevice> Devices { get; init; }
}

/// <summary>Audio half of the catalog payload — see <see cref="CaptureCatalogVideo"/> for the rationale behind the wrapper.</summary>
public sealed record CaptureCatalogAudio
{
    public required IReadOnlyList<AudioDevice> Devices { get; init; }
}

/// <summary>
/// One desktop monitor available for screen capture (ADR-0040). Produced by the LIVE
/// <c>GET /api/capture/monitors</c> enumeration — NOT part of the persisted hardware-map
/// (<see cref="HardwareMapSnapshot"/>), because the connected-display set changes at runtime
/// (hotplug, resolution change) independently of the capture-device/encoder probe. Maps the
/// <c>Source/Monitor</c> devices the <c>d3d11screencapturedeviceprovider</c> publishes; the
/// visual monitor picker in SourceAdminClient renders these so the operator selects a display
/// by name/resolution/spatial layout instead of guessing a numeric index.
/// </summary>
public sealed record DesktopMonitor
{
    /// <summary>Zero-based enumeration index = d3d11screencapturesrc monitor-index (the same Source/Monitor order the producer/RTSP resolver uses, ADR-0040). What capture.video.desktop.monitorIndex stores.</summary>
    public required int Index { get; init; }
    /// <summary>OS display name, e.g. "\\.\DISPLAY6".</summary>
    public required string DisplayName { get; init; }
    /// <summary>Native pixel width (from device caps).</summary>
    public required int Width { get; init; }
    /// <summary>Native pixel height (from device caps).</summary>
    public required int Height { get; init; }
    /// <summary>Virtual-desktop X (display.coordinates.left, native px) — for spatial layout in the picker.</summary>
    public required int X { get; init; }
    /// <summary>Virtual-desktop Y (display.coordinates.top, native px).</summary>
    public required int Y { get; init; }
    /// <summary>True for the primary monitor (device.primary).</summary>
    public required bool Primary { get; init; }
    /// <summary>GPU adapter description (device.adapter.description), e.g. "NVIDIA GeForce RTX 4070 Laptop GPU". Empty if absent.</summary>
    public required string AdapterDescription { get; init; }
}

/// <summary>
/// LIVE desktop-monitor enumeration payload returned by <c>GET /api/capture/monitors</c>
/// (ADR-0040). Symmetric to <see cref="CaptureCatalogVideo"/> but served by a dedicated live
/// endpoint — never cached and never folded into <see cref="CaptureCatalog"/>.
/// </summary>
public sealed record CaptureCatalogMonitors
{
    public required IReadOnlyList<DesktopMonitor> Devices { get; init; }
}

/// <summary>
/// One discovered video capture device. <see cref="Id"/> is the deterministic
/// driver-prefixed identifier (<c>mf:</c>/<c>ds:</c>/<c>dlb:</c>) consumed by
/// <c>SourceConfig.capture.video.deviceId</c>. Hard-coded device names are forbidden by the
/// architecture invariants; <see cref="DiscoveryFields"/> carries the structured handles
/// (symbolic link, friendly name, endpoint id, …) for diagnostics.
/// </summary>
public sealed record VideoDevice
{
    /// <summary>Driver-prefixed structured ID. Stable across detection runs as long as <see cref="DiscoveryFields"/> stay the same; survives unplug/replug at the same USB port for the same VID/PID.</summary>
    public required string Id { get; init; }

    public required VideoDeviceKind Kind { get; init; }

    /// <summary>OS-provided human-readable label. Shown to the operator in the UI but never used as a stable identifier (CLAUDE.md §Hard-coding forbidden).</summary>
    public required string DisplayName { get; init; }

    /// <summary>Raw discovery handles (symbolic link on MediaFoundation, friendly name, endpoint id on WASAPI, …). Used for diagnostics and to reconstruct <see cref="Id"/> deterministically.</summary>
    public required IReadOnlyDictionary<string, string> DiscoveryFields { get; init; }

    /// <summary>Every format the device advertises. The Settings UI filters this against the configured pixel-format constraints.</summary>
    public required IReadOnlyList<VideoFormat> Formats { get; init; }
}

/// <summary>One discovered audio capture device — symmetric to <see cref="VideoDevice"/>.</summary>
public sealed record AudioDevice
{
    public required string Id { get; init; }
    public required AudioDeviceKind Kind { get; init; }
    public required string DisplayName { get; init; }
    public required IReadOnlyDictionary<string, string> DiscoveryFields { get; init; }
    public required IReadOnlyList<AudioFormat> Formats { get; init; }
}

/// <summary>
/// Codec map: every encoder element our pipeline knows about, plus the matching
/// RTP payloader. <c>available: false</c> means the plugin is present but probe failed —
/// the reason lives in <see cref="EncoderEntry.UnavailableReason"/>.
/// </summary>
public sealed record CodecMap
{
    public required CodecMapVideo Video { get; init; }
    public required CodecMapAudio Audio { get; init; }
    public required RtpPayMap RtpPay { get; init; }
}

/// <summary>Video encoders grouped by codec. Both AV1 and H.264 lists are always emitted (possibly empty) so the UI can render the "no encoder available for preset X" message without special-casing missing keys.</summary>
public sealed record CodecMapVideo
{
    public required IReadOnlyList<EncoderEntry> Av1 { get; init; }
    public required IReadOnlyList<EncoderEntry> H264 { get; init; }
}

/// <summary>Audio encoders grouped by codec. Same always-emit policy as <see cref="CodecMapVideo"/>.</summary>
public sealed record CodecMapAudio
{
    public required IReadOnlyList<EncoderEntry> Opus { get; init; }
    public required IReadOnlyList<EncoderEntry> Aac { get; init; }
}

/// <summary>Single-entry-per-codec map for RTP payloaders. RTSP server requires exactly one payloader per stream; multi-vendor selection is a non-goal.</summary>
public sealed record RtpPayMap
{
    public required RtpPayEntry Av1 { get; init; }
    public required RtpPayEntry H264 { get; init; }
    public required RtpPayEntry Opus { get; init; }
    public required RtpPayEntry Aac { get; init; }
}

/// <summary>
/// One encoder element + its probe result. <see cref="Vendor"/> is optional and only
/// meaningful for hardware encoders (e.g. <c>"nvidia"</c>, <c>"intel"</c>, <c>"microsoft"</c>) —
/// it's a UI hint, never used for codec selection (the operator picks <see cref="Element"/> directly).
/// </summary>
public sealed record EncoderEntry
{
    /// <summary>GStreamer element name (e.g. <c>"nvav1enc"</c>). What the operator picks in the UI and the pipeline sets up.</summary>
    public required string Element { get; init; }

    public required EncoderKind Kind { get; init; }

    /// <summary>Vendor hint for hardware encoders. Software encoders set this to <c>null</c>; UI just labels them "Software".</summary>
    public string? Vendor { get; init; }

    /// <summary>True when the encoder probe succeeded. False here means the plugin loaded but failed to enter <c>Paused</c>/<c>Playing</c> — see <see cref="UnavailableReason"/>.</summary>
    public required bool Available { get; init; }

    /// <summary>Encoder profile reported by the probe (e.g. <c>"main"</c>, <c>"high"</c>). Currently informational; Phase 2 may use it for receiver compatibility checks.</summary>
    public string? Profile { get; init; }

    /// <summary>Free-form short reason populated only when <see cref="Available"/> is false. Common values: <c>"plugin_missing"</c> (plugin DLL absent from the runtime), <c>"hardware_unsupported"</c> (vendor plugin is loaded but the GPU lacks an engine for this codec — e.g. <c>qsvav1enc</c> on an Intel iGPU without AV1 encode), <c>"state_change_failed"</c>, <c>"probe_timeout"</c>, <c>"probe_crashed"</c>.</summary>
    public string? UnavailableReason { get; init; }
}

/// <summary>RTP payloader entry. Simpler than <see cref="EncoderEntry"/> because the set of payloaders is fixed per codec and we never enumerate vendor variants.</summary>
public sealed record RtpPayEntry
{
    public required string Element { get; init; }
    public required bool Available { get; init; }
    public string? UnavailableReason { get; init; }
}

/// <summary>
/// Returned by <c>GET /api/capture/status</c>. <see cref="CaptureChannelStatus.Open"/>
/// reports whether the underlying device is currently held by the shared capture pipeline;
/// <see cref="Lifecycle"/> exposes the ref-counted lifecycle controller's full snapshot
/// (pipeline state, consumer breakdown, grace timer) per
/// <see href="../../docs/adr/0011-shared-source-capture-refcount.md">ADR-0011 §Server-side status</see>.
/// <c>Open</c> reflects <c>Lifecycle.Pipeline != "closed"</c> (open OR grace = held by pipeline).
/// </summary>
public sealed record CaptureStatus
{
    public required CaptureChannelStatus Video { get; init; }
    public required CaptureChannelStatus Audio { get; init; }

    /// <summary>Ref-counted lifecycle state of the shared capture pipeline. See <see cref="CaptureLifecycleStatus"/>.</summary>
    public required CaptureLifecycleStatus Lifecycle { get; init; }

    /// <summary>Active RTSP client sessions across all mounts — the operator-facing Viewers count. ADR-0065.</summary>
    public required int Viewers { get; init; }
}

/// <summary>Per-channel open/closed state for the shared capture pipeline.</summary>
public sealed record CaptureChannelStatus
{
    public required string DeviceId { get; init; }

    /// <summary>True only when the shared capture pipeline (ADR-0011) is holding the device.</summary>
    public required bool Open { get; init; }
}

/// <summary>
/// Persistence shape for <c>data/hardware-map.json</c>. Equivalent to the catalog body
/// but without <c>revision</c> (a runtime concept, not persisted) and with a single
/// <c>generatedAt</c> timestamp.
///
/// <para>
/// <b>Schema versioning.</b> Bump <see cref="Schema"/>/<see cref="CurrentSchema"/> whenever the
/// enumerator's emitted shape changes such that an older map would mislead the seeder or pipeline:
/// device-ID prefix conventions (<c>mf:</c>/<c>ds:</c>/<c>wasapi2:</c>…), format-sort order,
/// audio-device filtering, or EncoderEntry fields. (Cosmetic changes don't need a bump.) A mismatched
/// or JSON-missing (=0) schema deletes the file and triggers a fresh <c>startup-full</c> detection —
/// see <c>HardwareMapPersistence.LoadAsync</c>. WHY load-bearing: e.g. before the Audio/Sink filter,
/// render endpoints leaked into the capture list as <c>wasapi2:audio:in:N</c>, and reusing those IDs
/// made <c>wasapi2src</c> open a render endpoint for capture → "Failed to open device".
/// </para>
/// </summary>
public sealed record HardwareMapSnapshot
{
    /// <summary>
    /// Schema version this snapshot was produced under. Maps with a different value than
    /// <see cref="CurrentSchema"/> at load time are deleted and a fresh detection runs.
    /// JSON-missing (legacy maps) deserializes as 0, which is intentionally never equal
    /// to the current value (1+).
    /// </summary>
    public required int Schema { get; init; }

    public required DateTimeOffset GeneratedAt { get; init; }
    public required CaptureCatalogVideo Video { get; init; }
    public required CaptureCatalogAudio Audio { get; init; }
    public required CodecMap CodecMap { get; init; }

    /// <summary>
    /// Current schema version emitted by the enumerator (bump policy: see type-level doc).
    /// <b>Version 2:</b> audio list excludes render endpoints (Audio/Sink); video/audio formats
    /// sorted descending by resolution/sample-rate; audio devices alphabetical. Pre-fix maps
    /// (Schema=0/1) invalidate so the seeder doesn't pick a render endpoint as the capture default.
    /// <b>Version 3 (ADR-0070):</b> device id's trailing segment is the STABLE hardware handle
    /// (mediafoundation <c>device.path</c>, wasapi2 endpoint id) instead of a positional sort index.
    /// Pre-ADR-0070 maps (Schema≤2) carry positional ids that no longer resolve, so they invalidate →
    /// fresh detection re-emits handle ids (the operator's pool sources must be re-added once).
    /// </summary>
    public const int CurrentSchema = 3;
}

/// <summary>
/// Returned by <c>GET /api/capture/hardware-detection/status</c>. The detection
/// sub-state runs orthogonally to the main runtime state (see
/// <see href="../../docs/runtime-states.md#hardware-detection-sub-state">runtime-states.md §Hardware detection sub-state</see>),
/// so it has its own status DTO instead of being folded into <see cref="Runtime.RuntimeStatus"/>.
/// </summary>
public sealed record HardwareDetectionStatus
{
    public required HardwareDetectionStateValue State { get; init; }

    /// <summary>Free-form detection-mode label (e.g. <c>"startup-full"</c>, <c>"reprobe"</c>, <c>"rebuild"</c>). Null when idle.</summary>
    public string? Mode { get; init; }

    public HardwareDetectionProgress? Progress { get; init; }

    /// <summary>UTC timestamp when the current run began. Null when idle.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>UTC timestamp when the last run finished. Survives across <see cref="HardwareDetectionStateValue.Idle"/> transitions so the UI can show "last completed N seconds ago".</summary>
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>Short error message from the most recent failed run. Cleared on the next successful run.</summary>
    public string? LastError { get; init; }
}

/// <summary>Two-state enum for the hardware detection service — see <see href="../../docs/runtime-states.md#hardware-detection-sub-state">runtime-states.md</see>.</summary>
public enum HardwareDetectionStateValue
{
    [System.Text.Json.Serialization.JsonStringEnumMemberName("idle")]
    Idle,

    [System.Text.Json.Serialization.JsonStringEnumMemberName("running")]
    Running,
}

/// <summary>Progress shape consumed by the SourceAdminClient overlay during a detection run.</summary>
public sealed record HardwareDetectionProgress
{
    /// <summary>Current step label (e.g. <c>"enumerate-video"</c>, <c>"probe-encoder:nvav1enc"</c>). Surfaced in the UI for diagnostic detail.</summary>
    public required string Step { get; init; }

    /// <summary>Integer percent in [0, 100]. UI clamps to 100 if the server-side estimator overshoots.</summary>
    public required int Percent { get; init; }

    public string? Message { get; init; }
}
