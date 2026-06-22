using System.Collections.Generic;
using RizoCast.Contracts.Source;

namespace RizoCast.MediaCore.Source.Rtsp;

/// <summary>
/// Exposes the live per-device runtime snapshot: which devices are currently streaming
/// (media prepared) and how many RTSP clients are playing each device's mount.
/// Implemented by <see cref="RtspServerHost"/> as part of ADR-0065.
/// </summary>
public interface IDeviceRuntimeProvider
{
    /// <summary>Per-device live runtime: device name → (active=streaming, viewers=playing RTSP clients).</summary>
    IReadOnlyList<DeviceRuntimeEntry> SnapshotDeviceRuntime();

    /// <summary>
    /// Raised on the GLib main-loop thread whenever any device's active or viewer state changes
    /// (media-prepared, media-unprepared, or a client sends a PLAY request / disconnects).
    /// </summary>
    event EventHandler? DeviceRuntimeChanged;
}
