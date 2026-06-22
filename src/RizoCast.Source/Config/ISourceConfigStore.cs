using System;
using System.Threading;
using System.Threading.Tasks;
using RizoCast.Contracts.Source;

namespace RizoCast.Source.Config;

/// <summary>
/// Read/write contract for <c>data/source.config.json</c>. Single point of access for
/// every <see cref="SourceConfig"/> consumer in the host. Implementations are expected to
/// be a singleton, hold the parsed document in memory, and serialize writes through an
/// internal lock.
/// </summary>
public interface ISourceConfigStore
{
    /// <summary>
    /// Last loaded or written config (in-memory snapshot, never re-read from disk).
    /// <see cref="LoadAsync"/> must run once before access.
    /// </summary>
    SourceConfig Current { get; }

    /// <summary>
    /// True iff <see cref="LoadAsync"/> found no file and materialized
    /// <see cref="SourceConfigDefaults.FirstRun"/> in THIS process — the only authoritative
    /// first-run signal for the post-detection auto-seeder (ADR-0057 (h), seed-once). Pool
    /// emptiness is NOT a proxy: an operator may empty both pools and restart, and re-seeding
    /// would resurrect deleted entries. Stays true for the process lifetime once set.
    /// </summary>
    bool CreatedFromDefaultsThisProcess { get; }

    /// <summary>
    /// Loads config from disk; if missing, atomically writes and returns a
    /// <see cref="SourceConfigDefaults.FirstRun"/> document. Throws on structurally invalid JSON
    /// (wrong-shape members, unknown closed-enum values).
    /// </summary>
    Task LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically replaces the on-disk document with <paramref name="config"/>. No runtime-state
    /// write-lock (ADR-0019): every successful write fires <see cref="ConfigChanged"/>, which the
    /// orchestrator (<c>RtspServerHost.OnConfigChanged</c>) uses to kick consumers and force-close
    /// the producer. Save = explicit "apply now, everything restarts" (ADR-0010).
    /// </summary>
    Task WriteAsync(SourceConfig config, CancellationToken cancellationToken = default);

    /// <summary>
    /// Raised after every successful <see cref="WriteAsync"/> (incl. first-run seed and
    /// post-detection auto-seed). Consumers — chiefly
    /// <see cref="RizoCast.MediaCore.Source.Rtsp.RtspServerHost"/> via
    /// <see cref="RizoCast.MediaCore.Source.Pipeline.ICaptureConfigReader.ConfigChanged"/> —
    /// re-evaluate runnability and rebuild native resources. Payload is the newly persisted config.
    ///
    /// <para>
    /// Handlers run on the writer's thread and MUST be non-blocking — long work (server recycle,
    /// GStreamer resources) belongs on a queued continuation or the GLib main loop.
    /// </para>
    /// </summary>
    event EventHandler<SourceConfig>? ConfigChanged;
}
