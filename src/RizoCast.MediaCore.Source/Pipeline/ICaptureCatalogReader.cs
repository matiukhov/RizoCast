using RizoCast.Contracts.Source;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// One-way bridge letting the media plane read the latest <see cref="CaptureCatalog"/> snapshot without
/// depending on <c>RizoCast.Source.Capture</c> — keeps the project arrow Source → MediaCore.Source one-way
/// (ADR-0011 §Project boundaries); reversing it would pull the hardware-detection orchestrator into MediaCore
/// just to read discovery fields. The adapter (in <c>RizoCast.Source.Capture</c>) wraps
/// <c>IHardwareDetectionService.LatestCatalog</c>. Abstracting it also avoids duplicating the catalog's enriched
/// data (sort indices, dedup) and allows swapping the source-of-truth later.
/// </summary>
public interface ICaptureCatalogReader
{
    /// <summary>
    /// Latest catalog snapshot, or <c>null</c> if no hardware-detection run has completed. Callers must
    /// tolerate <c>null</c> — pipeline build falls back to suffix-only addressing (<c>CaptureSourceFactory</c>).
    /// </summary>
    CaptureCatalog? Current { get; }
}
