using System.Threading;
using System.Threading.Tasks;
using RizoCast.Contracts.Source;

namespace RizoCast.Source.Capture;

/// <summary>
/// File-backed cache of the most recent successful detection run. Persists exactly the
/// <see cref="HardwareMapSnapshot"/> shape from <c>RizoCast.Contracts</c>; no separate disk
/// schema or versioning (ADR-0005). Atomic writes use the same <c>tmp &#8594; File.Replace</c>
/// as <see cref="RizoCast.Source.Config.SourceConfigStore"/>.
/// </summary>
internal interface IHardwareMapPersistence
{
    /// <summary>
    /// Loads the snapshot. Returns <c>null</c> when missing <em>or</em> structurally invalid (the
    /// latter also deletes the file) so the caller falls back to
    /// <see cref="DetectionMode.StartupFull"/>. Both map to the same outcome — only logging keeps
    /// the absent/corrupt distinction for the operator.
    /// </summary>
    Task<HardwareMapSnapshot?> LoadAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Atomically writes <paramref name="snapshot"/>, overwriting the previous document (no merge
    /// — every run produces a complete catalog). Throws on I/O errors; the caller decides whether
    /// to surface or just log (it's a cache, not a contract).
    /// </summary>
    Task SaveAsync(HardwareMapSnapshot snapshot, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the snapshot if present (no-op otherwise). Used by
    /// <see cref="DetectionMode.Rebuild"/> to make the discard step explicit in the audit log
    /// before the fresh probe.
    /// </summary>
    Task DeleteAsync(CancellationToken cancellationToken);
}
