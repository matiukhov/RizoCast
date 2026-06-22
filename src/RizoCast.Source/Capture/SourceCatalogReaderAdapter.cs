using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Pipeline;

namespace RizoCast.Source.Capture;

/// <summary>
/// Bridges <see cref="MediaCore.Source.Pipeline.ICaptureCatalogReader"/> (consumed by the
/// media plane) to the <see cref="IHardwareDetectionService"/> implementation that lives
/// in <c>RizoCast.Source</c>. Keeps the project arrow one-way: MediaCore depends on the
/// abstraction; the adapter, which knows about both sides, lives on the Source side.
/// </summary>
internal sealed class SourceCatalogReaderAdapter : ICaptureCatalogReader
{
    private readonly IHardwareDetectionService _detection;

    public SourceCatalogReaderAdapter(IHardwareDetectionService detection)
    {
        _detection = detection;
    }

    public CaptureCatalog? Current => _detection.LatestCatalog;
}
