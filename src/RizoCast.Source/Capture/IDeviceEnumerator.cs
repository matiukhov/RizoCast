using System.Threading;
using System.Threading.Tasks;
using RizoCast.Contracts.Source;

namespace RizoCast.Source.Capture;

/// <summary>
/// Read-only enumeration of capture devices. The GStreamer-backed implementation starts/stops
/// a <c>GstDeviceMonitor</c> inside <see cref="EnumerateAsync"/> and never calls
/// <c>gst_device_create_element</c> (which would open hardware).
/// </summary>
internal interface IDeviceEnumerator
{
    /// <summary>
    /// One-shot device enumeration returning discovered video/audio sources already mapped to
    /// DTO shape (deterministic IDs, structured <c>discoveryFields</c>, filtered formats). Throws
    /// if the monitor can't start; <see cref="HardwareDetectionService"/> surfaces it as
    /// <see cref="HardwareDetectionFailedException"/>.
    /// </summary>
    Task<(CaptureCatalogVideo Video, CaptureCatalogAudio Audio)> EnumerateAsync(CancellationToken cancellationToken);

    /// <summary>
    /// One-shot LIVE enumeration of connected desktop monitors (ADR-0040) → <see
    /// cref="CaptureCatalogMonitors"/> for the monitor picker. Separate from
    /// <see cref="EnumerateAsync"/> because the monitor set is volatile (hotplug, resolution
    /// change), so it's served live rather than baked into the persisted catalog. Owns its own
    /// short-lived <c>Gst.DeviceMonitor</c>; never opens hardware.
    /// </summary>
    Task<CaptureCatalogMonitors> EnumerateMonitorsAsync(CancellationToken cancellationToken);
}
