using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace RizoCast.MediaCore.Receiver.Dash;

/// <summary>
/// Per-segment live byte queue, single-writer (cmafmux appsink thread) / multi-reader (HTTP
/// threads), for LL-DASH chunked CMAF delivery. Each <see cref="Append"/> is one CMAF chunk
/// (<c>moof+mdat</c>, or <c>styp+moof+mdat</c> for the fragment's first); <see cref="Close"/>
/// finalises so pending readers observe EOS.
///
/// <para>
/// Late-joiner safety: a mid-segment reader must get already-buffered bytes (else dash.js sees
/// a truncated <c>moof</c> and rejects with <c>QUOTA_EXCEEDED</c>). <see cref="ReadAllAsync"/>
/// snapshots the backlog AND subscribes under one lock, eliminating the append-between race.
/// </para>
///
/// <para>
/// Unbounded channel per subscriber so the writer never blocks on a slow reader and slow readers
/// are isolated (shared queue would back-pressure all). Memory bounded by segment duration ×
/// bitrate (~500 KB/reader/rep), fine for localhost. Bounded <c>DropOldest</c> is NOT viable —
/// dropping bytes mid-segment corrupts CMAF; drop the slow READER instead.
/// </para>
/// </summary>
public sealed class SegmentBuffer
{
    private readonly object _gate = new();
    private readonly List<ReadOnlyMemory<byte>> _chunks = new();
    private readonly List<ChannelWriter<ReadOnlyMemory<byte>>> _subscribers = new();
    private bool _closed;

    /// <summary>Total bytes appended so far. Diagnostics + Content-Length on the rare wait-for-full-segment path.</summary>
    public long ByteCount { get; private set; }

    // Diagnostic counters — populated on the cmafmux appsink thread (cheap: int + timestamp,
    // no copy). Read by the serve-trace to correlate server tail-chunk push against client
    // buffered-gaps by segment number.
    private int _chunkCount;
    public int ChunkCount => Volatile.Read(ref _chunkCount);
    private DateTimeOffset? _firstChunkAtUtc;
    private DateTimeOffset? _closedAtUtc;
    // Lock-guarded: a torn read of Nullable<DateTimeOffset> could surface a bogus 0001-01-01
    // sentinel. Reads are on the post-streaming serve-trace path, so the uncontended lock is free.
    public DateTimeOffset? FirstChunkAtUtc { get { lock (_gate) return _firstChunkAtUtc; } }
    public DateTimeOffset? ClosedAtUtc { get { lock (_gate) return _closedAtUtc; } }

    /// <summary>True once <see cref="Close"/> has been called. Subsequent readers will receive the full backlog then immediately observe channel completion.</summary>
    public bool IsClosed { get { lock (_gate) return _closed; } }

    /// <summary>
    /// Append one CMAF chunk to the segment (cmafmux appsink thread). Fans out to every
    /// subscriber via <see cref="ChannelWriter{T}.TryWrite"/>; unbounded channels make it non-blocking.
    /// </summary>
    /// <remarks>
    /// <paramref name="chunk"/> memory MUST outlive every subscriber's drain — DashBranch passes a
    /// freshly-allocated <c>byte[]</c> copy, so this buffer owns it until the channels complete.
    /// </remarks>
    public void Append(ReadOnlyMemory<byte> chunk)
    {
        if (chunk.IsEmpty) return;

        ChannelWriter<ReadOnlyMemory<byte>>[] snapshot;
        lock (_gate)
        {
            if (_closed)
            {
                // Append-after-Close is misuse; drop silently rather than throw on the
                // streaming thread (shows up as truncated segments in dash.js logs).
                return;
            }
            _chunks.Add(chunk);
            ByteCount += chunk.Length;
            // Serve-trace correlation: count chunks + latch first-chunk wall-clock.
            _chunkCount++;
            _firstChunkAtUtc ??= DateTimeOffset.UtcNow;
            snapshot = _subscribers.ToArray();
        }
        foreach (var w in snapshot)
        {
            // Unbounded channel: TryWrite never blocks or fails on an open channel — the
            // right fire-and-forget primitive (WriteAsync would fault if closed mid-write).
            w.TryWrite(chunk);
        }
    }

    /// <summary>
    /// Finalise the segment — no further <see cref="Append"/> calls accepted; every
    /// active subscriber's channel is completed so their <c>ReadAllAsync</c> drains
    /// remaining bytes then terminates. Idempotent.
    /// </summary>
    public void Close()
    {
        ChannelWriter<ReadOnlyMemory<byte>>[] snapshot;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            // Latch finalisation wall-clock — bounds the live-production window
            // (FirstChunkAtUtc..ClosedAtUtc) for the serve-trace correlation join.
            _closedAtUtc = DateTimeOffset.UtcNow;
            snapshot = _subscribers.ToArray();
            _subscribers.Clear();
        }
        foreach (var w in snapshot)
        {
            w.TryComplete();
        }
    }

    /// <summary>
    /// Subscribe + drain. Yields the backlog snapshot first, then live chunks as they
    /// arrive, until the segment is closed or <paramref name="ct"/> fires. Exiting via
    /// cancellation (or normal completion) unsubscribes the channel.
    /// </summary>
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        // Atomic snapshot+subscribe under _gate — else a chunk Appended between "read backlog"
        // and "register subscriber" is lost. SingleWriter=false because Close's TryComplete also
        // "writes" the completion signal alongside Append.
        var channel = Channel.CreateUnbounded<ReadOnlyMemory<byte>>(
            new UnboundedChannelOptions { SingleWriter = false, SingleReader = true });

        ReadOnlyMemory<byte>[] backlog;
        bool closedNow;
        lock (_gate)
        {
            backlog = _chunks.ToArray();
            closedNow = _closed;
            if (!closedNow)
            {
                _subscribers.Add(channel.Writer);
            }
        }

        // Yield backlog before awaiting the channel — late joiners see history immediately.
        foreach (var b in backlog)
        {
            ct.ThrowIfCancellationRequested();
            yield return b;
        }

        if (closedNow)
        {
            yield break;
        }

        try
        {
            await foreach (var c in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return c;
            }
        }
        finally
        {
            // Unsubscribe so a disconnecting reader doesn't leak channel slots. Under the gate
            // to avoid racing Append's snapshot; harmless if Close already removed us.
            lock (_gate)
            {
                _subscribers.Remove(channel.Writer);
            }
            channel.Writer.TryComplete();
        }
    }
}
