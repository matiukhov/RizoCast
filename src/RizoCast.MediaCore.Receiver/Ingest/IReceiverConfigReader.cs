using System;
using RizoCast.Contracts.Receiver;

namespace RizoCast.MediaCore.Receiver.Ingest;

/// <summary>
/// Read-only window onto the in-memory <see cref="ReceiverConfig"/> held by
/// <c>ReceiverConfigStore</c>. Lets the media plane read config fields without the full
/// config-store contract, keeping the <c>RizoCast.Receiver → RizoCast.MediaCore.Receiver</c>
/// arrow one-way (symmetric to Source's <c>ICaptureConfigReader</c>).
///
/// <para>
/// <b>Snapshot semantics.</b> Each <see cref="Current"/> read returns the latest persisted value.
/// The ingest pipeline snapshots at <c>StartAsync</c> and reuses it for the session; mid-flight
/// changes recycle via <see cref="ConfigChanged"/> + the orchestrator.
/// </para>
/// </summary>
public interface IReceiverConfigReader
{
    /// <summary>Current persisted <see cref="ReceiverConfig"/>. Never <c>null</c> — the config store seeds a first-run default.</summary>
    ReceiverConfig Current { get; }

    /// <summary>
    /// Forwarded from <c>IReceiverConfigStore.ConfigChanged</c> so media-plane components can
    /// rebuild native resources. Handlers run on the writer's thread; marshal long work off.
    /// </summary>
    event EventHandler<ReceiverConfig>? ConfigChanged;
}
