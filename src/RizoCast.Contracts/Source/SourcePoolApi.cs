using System.Collections.Generic;

namespace RizoCast.Contracts.Source;

/// <summary>
/// Response shape for <c>GET /api/sources</c> — both node-local pools (video + audio) in one envelope
/// (<see href="../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057 (a)</see>).
/// Named wrapper (not a bare array) so the JSON source-generator has a top-level type and the
/// contract can grow without a breaking shape change. See
/// <see href="../../../docs/api.md">api.md §Sources &amp; Devices</see>.
/// </summary>
public sealed record SourceListResponse
{
    /// <summary>The configured video pool, in declaration order (addressable by <see cref="VideoPoolSource.Id"/>).</summary>
    public required IReadOnlyList<VideoPoolSource> VideoSources { get; init; }

    /// <summary>The configured audio pool, in declaration order (addressable by <see cref="AudioPoolSource.Id"/>).</summary>
    public required IReadOnlyList<AudioPoolSource> AudioSources { get; init; }
}

/// <summary>
/// Response shape for <c>GET /api/devices</c> — the configured virtual devices
/// (<see cref="VirtualDevice"/>, ADR-0044) plus per-device derived fields the UI needs
/// but that are not stored in config: the RTSP mount path and the runtime runnability
/// verdict. Runnability is the runtime gate (ADR-0010 — not validated at save).
/// </summary>
public sealed record DeviceListResponse
{
    /// <summary>The configured devices with their derived mount path + runnability.</summary>
    public required IReadOnlyList<DeviceListEntry> Devices { get; init; }
}

/// <summary>
/// One device's wire entry: the stored <see cref="VirtualDevice"/> plus its derived
/// <see cref="MountPath"/> (<c>/devices/&lt;name&gt;</c>, ADR-0044) and the
/// <see cref="SourceConfigRunnability.CheckDeviceRunnability"/> verdict so the UI can surface a loud
/// <c>device_not_runnable</c>/<c>view_source_unresolved</c> state without re-deriving it.
/// </summary>
public sealed record DeviceListEntry
{
    /// <summary>The device as stored in <see cref="SourceConfig.Devices"/>.</summary>
    public required VirtualDevice Device { get; init; }

    /// <summary>Derived RTSP mount path <c>/devices/&lt;name&gt;</c> (ADR-0044); never persisted.</summary>
    public required string MountPath { get; init; }

    /// <summary>The derived <see cref="ViewLayout"/>
    /// (<see cref="VirtualDeviceLayout.ComputedLayout"/> over <see cref="VirtualDevice.VideoSourceIds"/>.Count).
    /// Typed as the closed enum — its <c>[JsonConverter]</c> emits the stable wire tokens
    /// <c>"1-up"</c> / <c>"2-up"</c> / <c>"2x2"</c>. Layout is computed, never stored (ADR-0057 (e));
    /// surfaced here so the UI shows it read-only without re-deriving.</summary>
    public required ViewLayout ComputedLayout { get; init; }

    /// <summary><c>true</c> when all referenced pool sources resolve and the device is runnable (ADR-0044).</summary>
    public required bool Runnable { get; init; }

    /// <summary>
    /// Dotted reasons the device is not runnable (empty when <see cref="Runnable"/>), mirroring
    /// <see cref="SubstreamRunnability.MissingFields"/> semantics — e.g. an unresolved cell source
    /// or out-of-range quadrant. Stable for the same config.
    /// </summary>
    public required IReadOnlyList<string> MissingFields { get; init; }
}
