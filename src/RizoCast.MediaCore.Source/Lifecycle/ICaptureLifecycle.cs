using System;
using System.Threading;
using System.Threading.Tasks;
using RizoCast.Contracts.Source;

namespace RizoCast.MediaCore.Source.Lifecycle;

/// <summary>
/// Demand-driven, ref-counted controller for the Source's shared GStreamer capture pipeline
/// (<see href="../../../docs/adr/0011-shared-source-capture-refcount.md">ADR-0011</see> "one pipeline, many
/// consumers"): consumers flow through a single tee fanout, hardware opens on the 0 → 1 transition, and a
/// 15-second grace timer governs ≥ 1 → 0. The interface lets endpoint handlers and the runtime state machine
/// consume state without a hard dependency on the GStreamer implementation.
///
/// <para>
/// <b>Concurrency.</b> Acquire/Release are serialised through one gate so refcount and pipeline state stay
/// coherent under concurrent consumers (preview poll + RTSP signal + ASP.NET threads). Callers need not lock.
/// </para>
/// </summary>
public interface ICaptureLifecycle
{
    /// <summary>
    /// Reserves a consumer slot for ONE pool source (<see href="../../../docs/adr/0042-multi-source-capture-pool.md">ADR-0042</see>).
    /// Increments the per-(<paramref name="sourceId"/>, <paramref name="consumerKind"/>) refcount; the source's
    /// 0 → 1 total transition opens its producer (hardware → <c>PLAYING</c>). If the source is in its
    /// <see cref="LifecycleStateValue.Grace"/> window the grace timer is cancelled — no hardware reopen.
    /// </summary>
    /// <param name="sourceId">Pool source id (<see cref="VideoPoolSource.Id"/> / <see cref="AudioPoolSource.Id"/>);
    /// each source has its OWN producer + refcount + grace window. Unresolved id fails the open loudly (<c>view_source_unresolved</c>).</param>
    /// <param name="consumerKind">Closed string <c>"rtsp"</c> or <c>"preview"</c>; drives the
    /// <see cref="CaptureLifecycleStatus.Consumers"/> breakdown (keyed <c>"{sourceId}:{kind}"</c>).</param>
    /// <param name="consumerId">Opaque diagnostic id (RTSP session id / preview GUID), logged on every transition.</param>
    /// <param name="cancellationToken">Cancels the acquire if the open path blocks; refcount unchanged on cancel.</param>
    /// <returns><see cref="IAsyncDisposable"/> handle; disposing decrements the refcount (≥ 1 → 0 starts the
    /// 15-second grace timer). Double-dispose is a no-op.</returns>
    /// <exception cref="OperationCanceledException">Thrown if
    /// <paramref name="cancellationToken"/> fires before the acquire completes.</exception>
    Task<IAsyncDisposable> AcquireAsync(string sourceId, string consumerKind, string consumerId, CancellationToken cancellationToken);

    /// <summary>
    /// Point-in-time snapshot of pipeline state, refcount, and per-kind breakdown — shape matches
    /// <c>GET /api/capture/status</c>'s <c>lifecycle</c> field (<see cref="CaptureLifecycleStatus"/>).
    /// Lock-free and cheap; suitable for every status poll.
    /// </summary>
    CaptureLifecycleStatus GetStatus();

    /// <summary>
    /// Raised on every observable transition (open, grace start/cancel, close) plus every Acquire/Release that
    /// changes the consumer breakdown. The new snapshot is the event payload, so listeners need not call
    /// <see cref="GetStatus"/> from the handler.
    /// </summary>
    /// <remarks>Handlers run on the transition's thread (usually a thread-pool worker) and must not block.</remarks>
    event EventHandler<CaptureLifecycleStatus>? Changed;

    /// <summary>
    /// Force-close the producer pipeline immediately, regardless of refcount or grace state. Callers:
    /// <list type="bullet">
    ///   <item><description><c>RtspServerHost.OnConfigChanged</c> — config-change orchestrator
    ///     (<see href="../../../docs/adr/0019-config-change-orchestrator-and-tcp-only.md">ADR-0019</see>);
    ///     the next AcquireAsync rebuilds against the new config.</description></item>
    ///   <item><description><c>POST /api/runtime/stop</c> — operator "drop everything now", overriding grace.</description></item>
    /// </list>
    ///
    /// <para>
    /// <b>Why force-close, not wait for grace.</b> Otherwise an RTSP client that drops + reconnects within the
    /// 15-s grace short-circuits the close, and the same producer (with the OLD device/format) keeps publishing —
    /// the operator sees the previous camera after switching devices.
    /// </para>
    ///
    /// <para>
    /// <b>Outstanding handles.</b> A stale <see cref="IAsyncDisposable"/> from a prior <see cref="AcquireAsync"/>
    /// is tolerated — its Dispose logs a warning and noops (ReleaseAsync's <c>current &lt;= 0</c> guard); the
    /// concurrent factory recycle has usually already dropped those clients.
    /// </para>
    /// </summary>
    Task ForceCloseAsync();
}
