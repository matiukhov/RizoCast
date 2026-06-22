using System;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Pipeline;
using RizoCast.Source.Config;

namespace RizoCast.Source.Capture;

/// <summary>
/// Adapter that exposes the on-disk <see cref="SourceConfig"/> to the media plane through
/// <see cref="ICaptureConfigReader"/>. Companion to <see cref="SourceCatalogReaderAdapter"/>;
/// same rationale (one-way project arrow Source → MediaCore.Source).
/// </summary>
internal sealed class SourceConfigReaderAdapter : ICaptureConfigReader
{
    private readonly ISourceConfigStore _store;

    public SourceConfigReaderAdapter(ISourceConfigStore store)
    {
        _store = store;
        // Forward the underlying store's event through this adapter. We don't unsubscribe
        // because the adapter is a process-lifetime singleton — the store handler chain
        // dies with the process.
        _store.ConfigChanged += (_, cfg) => ConfigChanged?.Invoke(this, cfg);
    }

    public SourceConfig Current => _store.Current;

    public event EventHandler<SourceConfig>? ConfigChanged;
}
