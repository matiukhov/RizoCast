using System;
using System.Threading;
using System.Threading.Tasks;
using RizoCast.Contracts.Receiver;

namespace RizoCast.Receiver.Config;

/// <summary>
/// Read/write contract for <c>data/receiver.config.json</c>. Mirror of
/// <c>RizoCast.Source.Config.ISourceConfigStore</c>: atomic-write + in-memory-snapshot +
/// ConfigChanged-event. Implementations are singletons holding the parsed document in
/// memory and serializing writes through an internal lock.
/// </summary>
public interface IReceiverConfigStore
{
    /// <summary>
    /// Last loaded or written configuration (in-memory snapshot, never re-read from disk).
    /// <see cref="LoadAsync"/> must run once before <see cref="Current"/> is accessed.
    /// </summary>
    ReceiverConfig Current { get; }

    /// <summary>
    /// Loads the configuration from disk. If the file is missing, writes a
    /// <see cref="ReceiverConfigDefaults.FirstRun"/> document atomically and returns it.
    /// Throws when the on-disk JSON is structurally invalid.
    /// </summary>
    Task LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically replaces the on-disk document with <paramref name="config"/>. No
    /// runtime-state write-lock per <see href="../../../docs/adr/0019-config-change-orchestrator-and-tcp-only.md">ADR-0019</see>
    /// (same as Source). Each successful write fires <see cref="ConfigChanged"/>.
    /// </summary>
    Task WriteAsync(ReceiverConfig config, CancellationToken cancellationToken = default);

    /// <summary>
    /// Raised after every successful <see cref="WriteAsync"/> (including the first-run
    /// seed). The runtime orchestrator subscribes to recycle branches + ingest pipeline on
    /// mid-flight config change. Handlers run on the writer's thread; long work (branch
    /// teardown, pipeline rebuild) must be marshaled off it by the handler.
    /// </summary>
    event EventHandler<ReceiverConfig>? ConfigChanged;
}
