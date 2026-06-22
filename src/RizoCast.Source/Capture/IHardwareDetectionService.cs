using System;
using System.Threading;
using System.Threading.Tasks;
using RizoCast.Contracts.Source;

namespace RizoCast.Source.Capture;

/// <summary>
/// Owner of the hardware-detection state machine and in-memory catalog cache. Process
/// singleton; concurrent triggers serialize through a single-flight gate (second throws
/// <see cref="HardwareDetectionBusyException"/>, never queues → <c>409 hardware_detection_busy</c>).
/// API endpoints call <see cref="StartAsync"/> (reprobe/rebuild), <see cref="GetStatus"/>
/// (detection sub-state), and <see cref="LatestCatalog"/> (<c>GET /api/capture/catalog</c>).
/// </summary>
internal interface IHardwareDetectionService
{
    /// <summary>
    /// Most recent successfully built catalog; null until the first run finishes. Returning the
    /// cache (not re-running) keeps the catalog endpoint passive — passive calls must never open
    /// hardware.
    /// </summary>
    CaptureCatalog? LatestCatalog { get; }

    /// <summary>Current detection sub-state snapshot. Drives <c>GET /api/capture/hardware-detection/status</c> and the runtime status WebSocket's <c>hardware</c> slice.</summary>
    HardwareDetectionStatus GetStatus();

    /// <summary>
    /// Triggers a detection run in <paramref name="mode"/>, returning once it completes. Throws
    /// <see cref="HardwareDetectionBusyException"/> (→ HTTP 409
    /// <see cref="RizoCast.Contracts.Errors.ErrorCodes.HardwareDetectionBusy"/>) when another run
    /// is in flight. In-run failures land in <see cref="GetStatus"/>'s <c>lastError</c>; they
    /// surface as <see cref="HardwareDetectionFailedException"/> only for setup failures before
    /// the run reaches <c>running</c>.
    /// </summary>
    Task StartAsync(DetectionMode mode, CancellationToken cancellationToken);

    /// <summary>
    /// Raised after each successful run with the fresh catalog. Subscribers must not block —
    /// the event fires on the detection worker's continuation thread.
    /// </summary>
    event EventHandler<CaptureCatalog> CatalogUpdated;

    /// <summary>Raised on every detection-status mutation (state/progress/error) so the state feed can
    /// push <c>detection</c> messages without polling. Mirrors <see cref="CatalogUpdated"/>.</summary>
    event EventHandler<HardwareDetectionStatus>? StatusChanged;
}
