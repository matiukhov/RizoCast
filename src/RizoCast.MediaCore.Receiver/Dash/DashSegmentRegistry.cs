using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace RizoCast.MediaCore.Receiver.Dash;

/// <summary>
/// Default <see cref="IDashSegmentRegistry"/> + <see cref="IDashSegmentRegistryWriter"/>
/// implementation. Singleton — both interfaces resolve to the same instance so writer and
/// reader observe a coherent view.
///
/// <para>
/// Concurrency: single-producer-per-rep writer (<see cref="DashBranch"/>), many readers.
/// One <see cref="_gate"/> lock covers all mutation; long-poll TCSes are signalled outside
/// the lock to avoid holding it across continuation runs.
/// </para>
///
/// <para>
/// Session model (ADR-0030): each <c>runtime/start</c> creates a session root under
/// <c>&lt;dashRoot&gt;/&lt;sessionId&gt;/</c>. Path derivation goes through
/// <see cref="DashStorageLayout"/>; the registry stores only the session ID, session root,
/// and registered rep IDs.
/// </para>
/// </summary>
internal sealed class DashSegmentRegistry : IDashSegmentRegistryWriter
{
    private readonly object _gate = new();
    // Live SegmentBuffers keyed by (repId, segmentNumber); removed on Close.
    private readonly Dictionary<(string Rep, long Seg), SegmentBuffer> _live = new();
    // Per-rep current open segment number — tells OpenSegment which prior entry to close.
    private readonly Dictionary<string, long> _currentByRep = new(StringComparer.Ordinal);
    // Per-rep max segment ever opened this session — caps how far ahead a long-poll waits.
    private readonly Dictionary<string, long> _maxSegmentByRep = new(StringComparer.Ordinal);
    // Rep IDs registered this session — path resolution returns null for unknown reps
    // rather than bogus paths with no file behind them.
    private readonly HashSet<string> _repIds = new(StringComparer.Ordinal);
    // Pending long-poll waiters keyed by (rep, segNum); completed when OpenSegment fires.
    private readonly Dictionary<(string Rep, long Seg), TaskCompletionSource<SegmentBuffer>> _pendingWaiters = new();

    private string? _sessionId;
    // Derived once in BeginSession; cached so hot-path path getters don't reconstruct it.
    private string? _sessionRoot;

    public string? CurrentManifestPath
    {
        get
        {
            lock (_gate)
            {
                return _sessionRoot is null ? null : DashStorageLayout.GetManifestPath(_sessionRoot);
            }
        }
    }

    public string? CurrentSessionId
    {
        get { lock (_gate) return _sessionId; }
    }

    public string? GetSegmentFilePath(string repId, long segmentNumber)
    {
        ArgumentNullException.ThrowIfNull(repId);
        lock (_gate)
        {
            if (_sessionRoot is null || !_repIds.Contains(repId)) return null;
            return DashStorageLayout.GetSegmentPath(_sessionRoot, repId, segmentNumber);
        }
    }

    public string? GetInitFilePath(string repId)
    {
        ArgumentNullException.ThrowIfNull(repId);
        lock (_gate)
        {
            if (_sessionRoot is null || !_repIds.Contains(repId)) return null;
            return DashStorageLayout.GetInitPath(_sessionRoot, repId);
        }
    }

    public SegmentBuffer? TryGetLive(string repId, long segmentNumber)
    {
        lock (_gate)
        {
            return _live.TryGetValue((repId, segmentNumber), out var buf) ? buf : null;
        }
    }

    public async Task<SegmentBuffer?> WaitForSegmentAsync(string repId, long segmentNumber, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repId);

        TaskCompletionSource<SegmentBuffer> tcs;
        lock (_gate)
        {
            // Fast path: segment already live.
            if (_live.TryGetValue((repId, segmentNumber), out var existing))
            {
                return existing;
            }

            // Too-far-future cap: max+1 is the legitimate LL prefetch (the segment about to
            // open). Beyond max+2 = player gone-rogue (likely wall-clock mismatch) → 404
            // immediately so dash.js's retry-with-backoff recovers, instead of holding `timeout`.
            var max = _maxSegmentByRep.TryGetValue(repId, out var m) ? m : 0;
            if (segmentNumber > max + 2)
            {
                return null;
            }

            // Register a waiter, coalescing if another reader already waits the same
            // (rep, seg) — both resolve when OpenSegment fires.
            if (!_pendingWaiters.TryGetValue((repId, segmentNumber), out var existingTcs))
            {
                existingTcs = new TaskCompletionSource<SegmentBuffer>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingWaiters[(repId, segmentNumber)] = existingTcs;
            }
            tcs = existingTcs;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            return await tcs.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Timeout/cancellation: best-effort cleanup so a long-running session doesn't
            // accumulate dead TCSes (EndSession would clear them anyway).
            lock (_gate)
            {
                if (_pendingWaiters.TryGetValue((repId, segmentNumber), out var current) && ReferenceEquals(current, tcs))
                {
                    _pendingWaiters.Remove((repId, segmentNumber));
                }
            }
            return null;
        }
    }

    public void BeginSession(string sessionId, string dashRootAbsolute)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentException.ThrowIfNullOrEmpty(dashRootAbsolute);
        if (!DashStorageLayout.IsValidSessionId(sessionId))
        {
            // Defend in depth: a malformed session ID could escape the session root via
            // path traversal at the disk-path layer.
            throw new ArgumentException(
                $"sessionId '{sessionId}' does not satisfy DashStorageLayout.IsValidSessionId — refusing to begin session.",
                nameof(sessionId));
        }
        lock (_gate)
        {
            foreach (var (_, buf) in _live) buf.Close();
            _live.Clear();
            _currentByRep.Clear();
            _maxSegmentByRep.Clear();
            _repIds.Clear();
            // Resolve prior-session waiters with a null sentinel ("session ended") → endpoint 404s.
            foreach (var (_, t) in _pendingWaiters) t.TrySetResult(null!);
            _pendingWaiters.Clear();
            _sessionId = sessionId;
            _sessionRoot = DashStorageLayout.GetSessionRoot(dashRootAbsolute, sessionId);
        }
    }

    public void EndSession()
    {
        lock (_gate)
        {
            foreach (var (_, buf) in _live) buf.Close();
            _live.Clear();
            _currentByRep.Clear();
            _maxSegmentByRep.Clear();
            _repIds.Clear();
            foreach (var (_, t) in _pendingWaiters) t.TrySetResult(null!);
            _pendingWaiters.Clear();
            _sessionId = null;
            _sessionRoot = null;
        }
    }

    public void RegisterRep(string repId)
    {
        ArgumentException.ThrowIfNullOrEmpty(repId);
        lock (_gate)
        {
            _repIds.Add(repId);
        }
    }

    public SegmentBuffer OpenSegment(string repId, long segmentNumber)
    {
        ArgumentNullException.ThrowIfNull(repId);
        var fresh = new SegmentBuffer();
        SegmentBuffer? toClose = null;
        TaskCompletionSource<SegmentBuffer>? toSignal = null;
        lock (_gate)
        {
            // Close the previously-open segment for this rep.
            if (_currentByRep.TryGetValue(repId, out var prevSeg))
            {
                if (_live.TryGetValue((repId, prevSeg), out var prevBuf))
                {
                    toClose = prevBuf;
                    _live.Remove((repId, prevSeg));
                }
            }
            _live[(repId, segmentNumber)] = fresh;
            _currentByRep[repId] = segmentNumber;
            var prevMax = _maxSegmentByRep.TryGetValue(repId, out var m) ? m : 0;
            if (segmentNumber > prevMax)
            {
                _maxSegmentByRep[repId] = segmentNumber;
            }

            // Wake any long-poll waiter for this exact (rep, seg).
            if (_pendingWaiters.TryGetValue((repId, segmentNumber), out var tcs))
            {
                toSignal = tcs;
                _pendingWaiters.Remove((repId, segmentNumber));
            }
        }
        toClose?.Close();
        toSignal?.TrySetResult(fresh);
        return fresh;
    }

    public void CloseCurrentSegment(string repId)
    {
        ArgumentNullException.ThrowIfNull(repId);
        SegmentBuffer? toClose = null;
        lock (_gate)
        {
            if (_currentByRep.TryGetValue(repId, out var prevSeg))
            {
                if (_live.TryGetValue((repId, prevSeg), out var prevBuf))
                {
                    toClose = prevBuf;
                    _live.Remove((repId, prevSeg));
                }
                _currentByRep.Remove(repId);
            }
        }
        toClose?.Close();
    }
}
