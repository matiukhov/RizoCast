using System;
using RizoCast.Contracts.Receiver;
using RizoCast.MediaCore.Receiver.Ingest;
using RizoCast.Receiver.Config;

namespace RizoCast.Receiver.MediaPlane;

/// <summary>
/// Exposes the on-disk <see cref="ReceiverConfig"/> to the media plane via
/// <see cref="IReceiverConfigReader"/>. Lives Receiver-side because the project arrow is
/// one-way (Receiver → MediaCore.Receiver) — the media plane can't reach the config store.
/// Mirror of Source's <c>SourceConfigReaderAdapter</c>.
/// </summary>
internal sealed class ReceiverConfigReaderAdapter : IReceiverConfigReader
{
    private readonly IReceiverConfigStore _store;

    public ReceiverConfigReaderAdapter(IReceiverConfigStore store)
    {
        _store = store;
        // Forward the store's event. No unsubscribe — adapter is a process-lifetime singleton.
        _store.ConfigChanged += (_, cfg) => ConfigChanged?.Invoke(this, cfg);
    }

    public ReceiverConfig Current => _store.Current;

    public event EventHandler<ReceiverConfig>? ConfigChanged;
}
