using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Pipeline;

namespace RizoCast.MediaCore.Source.Lifecycle;
// Pipeline namespace kept for ICapturePipelineHost ctor dependency.

/// <summary>
/// Concrete <see cref="ICaptureLifecycle"/> implementing the ref-counted shared-capture lifecycle
/// from <see href="../../../docs/adr/0011-shared-source-capture-refcount.md">ADR-0011</see>,
/// generalized to PER-SOURCE producers
/// (<see href="../../../docs/adr/0042-multi-source-capture-pool.md">ADR-0042</see>).
///
/// <para>
/// <b>Per-source refcount + grace.</b> Refcount is keyed by (<c>sourceId</c>, <c>consumerKind</c>):
/// a source's producer opens on its per-source 0 → 1 TOTAL transition and a (source,kind) consumer
/// branch opens on its per-(source,kind) 0 → 1. Release is symmetric; the 15-second grace timer is
/// PER sourceId. <see cref="ForceCloseAsync"/> closes ALL producers (config-change full recycle).
/// </para>
///
/// <para>
/// <b>Concurrency.</b> A single <see cref="SemaphoreSlim"/> serialises every state mutation. All
/// event raises happen under the gate with a freshly built snapshot — listeners must NOT call back
/// into the lifecycle from a handler (would deadlock on the same gate).
/// </para>
/// </summary>
internal sealed class CaptureLifecycle : ICaptureLifecycle
{
    /// <summary>15 seconds — fixed by ADR-0011 §Refcount + lifecycle. Not a config setting.</summary>
    private static readonly TimeSpan GraceDuration = TimeSpan.FromSeconds(15);

    private readonly ICapturePipelineHost _pipelineHost;
    private readonly ILogger<CaptureLifecycle> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Per-source consumer-kind refcounts: <c>sourceId → (consumerKind → count)</c>. A source is OPEN
    /// while its inner dictionary has any positive count. Both levels guarded by <see cref="_gate"/>.
    /// </summary>
    private readonly Dictionary<string, Dictionary<string, int>> _consumersBySource = new(StringComparer.Ordinal);

    /// <summary>Per-source grace windows: <c>sourceId → CTS</c> for the in-flight 15s close timer. A source has at most one live window (ADR-0042).</summary>
    private readonly Dictionary<string, CancellationTokenSource> _graceCtsBySource = new(StringComparer.Ordinal);

    /// <summary>Per-source open timestamp (when the source's producer reached PLAYING). Cleared on close.</summary>
    private readonly Dictionary<string, DateTimeOffset> _openedAtBySource = new(StringComparer.Ordinal);

    /// <summary>Per-source grace-expiry timestamp (when the producer will close if no consumer returns). Cleared on open/close.</summary>
    private readonly Dictionary<string, DateTimeOffset> _graceUntilBySource = new(StringComparer.Ordinal);

    /// <summary>
    /// Per-source in-flight producer-open task (ADR-0059 §parallel-open). An acquire that triggers a
    /// real open dispatches <see cref="ICapturePipelineHost.OpenProducerAsync"/> on the thread pool and
    /// publishes the task here under <see cref="_gate"/>, then awaits OUTSIDE the gate — so opens of
    /// DIFFERENT sources run concurrently instead of serialising on the gate. A concurrent acquire of
    /// the SAME source awaits this task rather than opening a second producer. The opener removes the
    /// entry once the open completes. Guarded by <see cref="_gate"/>.
    /// </summary>
    private readonly Dictionary<string, Task> _openInFlightBySource = new(StringComparer.Ordinal);

    public CaptureLifecycle(ICapturePipelineHost pipelineHost, ILogger<CaptureLifecycle> logger)
    {
        _pipelineHost = pipelineHost;
        _logger = logger;
    }

    public async Task ForceCloseAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        CaptureLifecycleStatus? snapshot = null;
        try
        {
            // Cancel every pending grace timer first so no watchdog races our manual close.
            foreach (var cts in _graceCtsBySource.Values)
            {
                cts.Cancel();
                cts.Dispose();
            }
            _graceCtsBySource.Clear();

            if (_consumersBySource.Count == 0 && _openedAtBySource.Count == 0)
            {
                // Nothing open and no grace windows — already fully closed.
                snapshot = SnapshotUnderLock();
                return;
            }

            _logger.LogInformation("capture-recycle requested by config change · forcing close of all producers.");
            // Close ALL producers in one shot (config-change full recycle).
            await _pipelineHost.CloseAsync().ConfigureAwait(false);

            _consumersBySource.Clear();
            _openedAtBySource.Clear();
            _graceUntilBySource.Clear();
            snapshot = SnapshotUnderLock();
        }
        finally
        {
            _gate.Release();
        }

        RaiseChanged(snapshot);
    }

    public event EventHandler<CaptureLifecycleStatus>? Changed;

    public CaptureLifecycleStatus GetStatus()
    {
        _gate.Wait();
        try
        {
            return SnapshotUnderLock();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IAsyncDisposable> AcquireAsync(string sourceId, string consumerKind, string consumerId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceId);
        ArgumentException.ThrowIfNullOrEmpty(consumerKind);
        ArgumentException.ThrowIfNullOrEmpty(consumerId);

        // Three-phase acquire (ADR-0059 §parallel-open). The slow producer open runs in Phase 2 OUTSIDE
        // the gate so distinct sources open concurrently; the gate is held only for the FAST refcount
        // reservation (Phase 1) and the FAST branch-open/snapshot (Phase 3). The refcount is incremented
        // in Phase 1 BEFORE the open, so any later throw must roll it back under the gate
        // (RollbackIncrementUnderLock) — else a phantom count no Release can dislodge.
        var prevKindCount = 0;
        Task? openTask = null;
        var weAreOpener = false;

        // ── Phase 1: reserve the refcount + decide/dispatch the open (under the gate, FAST). ──
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var kinds = _consumersBySource.GetValueOrDefault(sourceId);
            var prevTotalForSource = kinds is null ? 0 : SumCounts(kinds);
            prevKindCount = kinds?.GetValueOrDefault(consumerKind) ?? 0;

            if (kinds is null)
            {
                kinds = new Dictionary<string, int>(StringComparer.Ordinal);
                _consumersBySource[sourceId] = kinds;
            }
            kinds[consumerKind] = prevKindCount + 1;

            if (prevTotalForSource == 0)
            {
                // Per-source 0 → 1 TOTAL: resurrect from grace (producer still open — no open task), or
                // open its producer. Grace cancel/resurrect stays atomic under the gate, so it can never
                // race an in-flight open (an open is dispatched ONLY on this no-grace branch).
                if (_graceCtsBySource.TryGetValue(sourceId, out var graceCts))
                {
                    graceCts.Cancel();
                    graceCts.Dispose();
                    _graceCtsBySource.Remove(sourceId);
                    _graceUntilBySource.Remove(sourceId);
                    _logger.LogInformation(
                        "capture-grace-cancelled for source {Source} by {Kind}/{Id} — producer kept open",
                        sourceId, consumerKind, consumerId);
                }
                else
                {
                    // Real open. Dispatch on the thread pool so the SYNCHRONOUS PLAYING/first-buffer wait
                    // inside OpenProducerAsync runs OFF the gate — concurrent acquires of DIFFERENT sources
                    // open in parallel (ADR-0059 §parallel-open). Publish the task so a concurrent acquire
                    // of the SAME source awaits it instead of starting a second. A ForceClose/CloseAsync
                    // during this off-gate open is handled defensively in Phase 3: it detects the wiped
                    // reservation and closes the just-opened orphan producer.
                    openTask = Task.Run(() => _pipelineHost.OpenProducerAsync(sourceId, cancellationToken), cancellationToken);
                    _openInFlightBySource[sourceId] = openTask;
                    weAreOpener = true;
                }
            }
            else
            {
                // Source already open, OR an open started by a concurrent same-source acquire is still in
                // flight — in the latter case we MUST await it before OpenBranch (which needs the producer
                // ready). A null lookup means the producer is already fully open.
                openTask = _openInFlightBySource.GetValueOrDefault(sourceId);
                _logger.LogDebug(
                    "capture-acquired for source {Source} ({Total}) by {Kind}/{Id}",
                    sourceId, prevTotalForSource + 1, consumerKind, consumerId);
            }
        }
        catch
        {
            RollbackIncrementUnderLock(sourceId, consumerKind, prevKindCount);
            _gate.Release();
            throw;
        }
        _gate.Release();

        // ── Phase 2: await the (possibly parallel) producer open OUTSIDE the gate. ──
        if (openTask is not null)
        {
            try
            {
                await openTask.ConfigureAwait(false);
            }
            catch
            {
                // Open failed. Roll back our increment; the OPENER also clears the in-flight entry so a
                // later acquire retries (a non-opener that merely awaited must NOT remove another
                // acquire's entry). The identity check guards the ABA case where ForceClose+fresh-acquire
                // already replaced our entry with a newer task. Both under the gate.
                await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    RollbackIncrementUnderLock(sourceId, consumerKind, prevKindCount);
                    if (weAreOpener && ReferenceEquals(_openInFlightBySource.GetValueOrDefault(sourceId), openTask))
                    {
                        _openInFlightBySource.Remove(sourceId);
                    }
                }
                finally
                {
                    _gate.Release();
                }
                throw;
            }
        }

        // ── Phase 3: finalize open bookkeeping + branch open + snapshot (under the gate, FAST). ──
        CaptureLifecycleStatus? snapshot = null;
        var cancelledByForceClose = false;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            // Force-close-during-open detection. A ForceClose/CloseAsync that ran while this open was in
            // flight off-gate (Phase 2) clears the WHOLE refcount table and host._producers. Our Phase-1
            // increment keeps _consumersBySource[sourceId] alive unless that wholesale clear ran — so its
            // absence here is an exact "force-closed during my open" signal. The producer this acquire
            // opened was re-added AFTER the sweep → orphan; the opener closes it below (outside the gate).
            if (!_consumersBySource.ContainsKey(sourceId))
            {
                cancelledByForceClose = true;
                // Drop the in-flight entry only if it is still ours (a newer acquire may have replaced it).
                if (weAreOpener && ReferenceEquals(_openInFlightBySource.GetValueOrDefault(sourceId), openTask))
                {
                    _openInFlightBySource.Remove(sourceId);
                }
            }
            else
            {
                if (weAreOpener)
                {
                    _openedAtBySource[sourceId] = DateTimeOffset.UtcNow;
                    if (ReferenceEquals(_openInFlightBySource.GetValueOrDefault(sourceId), openTask))
                    {
                        _openInFlightBySource.Remove(sourceId);
                    }
                    _logger.LogInformation(
                        "capture-acquired (first) for source {Source} by {Kind}/{Id} — producer opened",
                        sourceId, consumerKind, consumerId);
                }

                // Branch open on the per-(source,kind) 0 → 1. The producer is guaranteed ready here: a
                // fresh open was awaited in Phase 2, a resurrect kept it open, and an already-open source
                // never needed an open. OpenBranch is refcount-only (synchronous).
                if (prevKindCount == 0)
                {
                    await _pipelineHost.OpenBranch(sourceId, consumerKind, cancellationToken).ConfigureAwait(false);
                }

                snapshot = SnapshotUnderLock();
            }
        }
        catch
        {
            RollbackIncrementUnderLock(sourceId, consumerKind, prevKindCount);
            _gate.Release();
            throw;
        }
        _gate.Release();

        if (cancelledByForceClose)
        {
            // The reservation was wiped mid-open — no refcount to roll back. Close the orphan producer
            // this acquire added after the sweep (opener only; outside the gate). Best-effort.
            if (weAreOpener)
            {
                try
                {
                    await _pipelineHost.CloseProducerAsync(sourceId).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "capture-acquire: closing orphan producer {Source} after force-close-during-open failed", sourceId);
                }
            }
            throw new OperationCanceledException(
                $"Source '{sourceId}' acquire cancelled: producer pool was force-closed during the open.");
        }

        RaiseChanged(snapshot);
        return new ReleaseHandle(this, sourceId, consumerKind, consumerId);
    }

    /// <summary>
    /// Roll back a Phase-1 refcount increment for (<paramref name="sourceId"/>,
    /// <paramref name="consumerKind"/>) given the count BEFORE the increment (<paramref name="prevKindCount"/>).
    /// Caller MUST hold <see cref="_gate"/>. Keeps the lifecycle refcount consistent with real pipeline
    /// state when an acquire throws after incrementing (ADR-0059 §parallel-open rollback).
    /// </summary>
    private void RollbackIncrementUnderLock(string sourceId, string consumerKind, int prevKindCount)
    {
        var kinds = _consumersBySource.GetValueOrDefault(sourceId);
        if (kinds is null)
        {
            return;
        }
        if (prevKindCount == 0)
        {
            kinds.Remove(consumerKind);
            if (kinds.Count == 0) _consumersBySource.Remove(sourceId);
        }
        else
        {
            kinds[consumerKind] = prevKindCount;
        }
    }

    /// <summary>
    /// Decrements the refcount for (<paramref name="sourceId"/>, <paramref name="consumerKind"/>).
    /// Called only by the release handle's <see cref="IAsyncDisposable.DisposeAsync"/>.
    /// </summary>
    private async ValueTask ReleaseAsync(string sourceId, string consumerKind, string consumerId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        CaptureLifecycleStatus? snapshot = null;
        CancellationTokenSource? graceCts = null;
        try
        {
            var kinds = _consumersBySource.GetValueOrDefault(sourceId);
            var current = kinds?.GetValueOrDefault(consumerKind) ?? 0;
            if (current <= 0)
            {
                _logger.LogWarning(
                    "capture-release with zero refcount for source {Source} kind {Kind} (id {Id}) — bookkeeping bug, ignoring",
                    sourceId, consumerKind, consumerId);
                return;
            }

            kinds![consumerKind] = current - 1;
            var kindEmpty = kinds[consumerKind] == 0;
            if (kindEmpty)
            {
                kinds.Remove(consumerKind);
                // Branch close on the per-(source,kind) N → 0, before the per-source total check so the
                // consumer branch is torn down first, then the grace timer takes over for the producer
                // (ADR-0011 §teardown ordering).
                await _pipelineHost.CloseBranch(sourceId, consumerKind).ConfigureAwait(false);
            }

            var totalForSource = kinds.Count == 0 ? 0 : SumCounts(kinds);
            if (totalForSource == 0)
            {
                // Per-source ≥1 → 0: arm THIS source's grace timer. Fresh CTS per window so a later
                // Acquire for this source targets exactly this window.
                if (kinds.Count == 0) _consumersBySource.Remove(sourceId);
                graceCts = new CancellationTokenSource();
                _graceCtsBySource[sourceId] = graceCts;
                _graceUntilBySource[sourceId] = DateTimeOffset.UtcNow + GraceDuration;
                _logger.LogInformation(
                    "capture-grace-start (15s) for source {Source} after {Kind}/{Id} — refcount=0",
                    sourceId, consumerKind, consumerId);
            }
            else
            {
                _logger.LogDebug(
                    "capture-released for source {Source} ({Total}) — last out was {Kind}/{Id}",
                    sourceId, totalForSource, consumerKind, consumerId);
            }

            snapshot = SnapshotUnderLock();
        }
        finally
        {
            _gate.Release();
        }

        RaiseChanged(snapshot);

        if (graceCts != null)
        {
            // Schedule the grace expiry OUTSIDE the lock. The watchdog re-enters the gate inside
            // CloseAfterGraceAsync; fire-and-forget so Release doesn't block on the future close.
            _ = GraceWatchdogAsync(sourceId, graceCts.Token);
        }
    }

    /// <summary>
    /// Awaits the 15-second window for one source's grace CTS, then closes that source's producer.
    /// Token cancelled (a new Acquire for the source arrived) → swallow and do nothing.
    /// </summary>
    private async Task GraceWatchdogAsync(string sourceId, CancellationToken windowToken)
    {
        try
        {
            await Task.Delay(GraceDuration, windowToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            await CloseAfterGraceAsync(sourceId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "capture-close failed at grace expiry for source {Source} — may be wedged until next acquire", sourceId);
        }
    }

    /// <summary>
    /// Final-stage of one source's grace timer: re-acquire the gate, verify nothing changed for that
    /// source, close its producer, drop its bookkeeping. Re-checking under the lock guards a race where
    /// an Acquire for the source just resurrected it and our cancellation hadn't propagated.
    /// </summary>
    private async Task CloseAfterGraceAsync(string sourceId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        CaptureLifecycleStatus? snapshot = null;
        var closed = false;
        try
        {
            // If a new Acquire raced us, this source either has consumers again or its grace CTS was
            // replaced — either way the responsibility for closing is the next watchdog, not us.
            var stillInGrace = _graceCtsBySource.ContainsKey(sourceId)
                && !_consumersBySource.ContainsKey(sourceId);
            if (!stillInGrace)
            {
                return;
            }

            await _pipelineHost.CloseProducerAsync(sourceId).ConfigureAwait(false);

            _openedAtBySource.Remove(sourceId);
            _graceUntilBySource.Remove(sourceId);
            if (_graceCtsBySource.TryGetValue(sourceId, out var cts))
            {
                cts.Dispose();
                _graceCtsBySource.Remove(sourceId);
            }
            closed = true;
            _logger.LogInformation("capture-closed for source {Source} (grace expired)", sourceId);
            snapshot = SnapshotUnderLock();
        }
        finally
        {
            _gate.Release();
        }

        if (closed && snapshot is not null)
        {
            RaiseChanged(snapshot);
        }
    }

    /// <summary>
    /// Builds a wire-shape snapshot. Caller must hold <see cref="_gate"/>. The per-source consumer
    /// breakdown is FLATTENED into the <c>Consumers</c> dictionary keyed by <c>"{sourceId}:{kind}"</c> to
    /// preserve the <see cref="CaptureLifecycleStatus"/> DTO shape. The outer <c>Pipeline</c> state is
    /// OPEN while any source is open, GRACE while any is in grace (and none open), CLOSED otherwise.
    /// </summary>
    private CaptureLifecycleStatus SnapshotUnderLock()
    {
        var consumers = new Dictionary<string, int>(StringComparer.Ordinal);
        var total = 0;
        foreach (var (sourceId, kinds) in _consumersBySource)
        {
            foreach (var (kind, count) in kinds)
            {
                consumers[$"{sourceId}:{kind}"] = count;
                total += count;
            }
        }

        // Outer aggregate state: any source open → Open; else any source in grace → Grace; else Closed.
        LifecycleStateValue state;
        if (_consumersBySource.Count > 0) state = LifecycleStateValue.Open;
        else if (_graceCtsBySource.Count > 0) state = LifecycleStateValue.Grace;
        else state = LifecycleStateValue.Closed;

        // Earliest open + earliest grace-until across sources, for the aggregate status fields.
        DateTimeOffset? openedAt = null;
        foreach (var t in _openedAtBySource.Values)
        {
            if (openedAt is null || t < openedAt) openedAt = t;
        }
        DateTimeOffset? graceUntil = null;
        foreach (var t in _graceUntilBySource.Values)
        {
            if (graceUntil is null || t < graceUntil) graceUntil = t;
        }

        return new CaptureLifecycleStatus
        {
            Pipeline = state,
            ConsumerCount = total,
            Consumers = consumers.Count == 0 ? EmptyConsumers : consumers,
            GraceUntil = graceUntil,
            OpenedAt = openedAt,
        };
    }

    /// <summary>Cached empty dictionary returned by snapshots when no consumers are active — avoids per-status-poll allocation.</summary>
    private static readonly IReadOnlyDictionary<string, int> EmptyConsumers =
        new Dictionary<string, int>(StringComparer.Ordinal);

    private static int SumCounts(Dictionary<string, int> kinds)
    {
        var total = 0;
        foreach (var n in kinds.Values) total += n;
        return total;
    }

    private void RaiseChanged(CaptureLifecycleStatus? snapshot)
    {
        if (snapshot is null) return;
        var handler = Changed;
        if (handler is null) return;
        try
        {
            handler(this, snapshot);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "capture-lifecycle Changed handler threw");
        }
    }

    /// <summary>
    /// Per-acquire handle returned to consumers. Dispose-once semantics enforced via
    /// <see cref="Interlocked.CompareExchange(ref int, int, int)"/>: a double Dispose is a silent no-op.
    /// Carries the (sourceId, kind, id) tuple so Release decrements the correct per-source bucket.
    /// </summary>
    private sealed class ReleaseHandle : IAsyncDisposable
    {
        private readonly CaptureLifecycle _owner;
        private readonly string _sourceId;
        private readonly string _kind;
        private readonly string _id;
        private int _disposed;

        public ReleaseHandle(CaptureLifecycle owner, string sourceId, string kind, string id)
        {
            _owner = owner;
            _sourceId = sourceId;
            _kind = kind;
            _id = id;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
            {
                return ValueTask.CompletedTask;
            }
            return _owner.ReleaseAsync(_sourceId, _kind, _id);
        }
    }
}
