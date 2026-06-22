using System;
using System.Threading;
using System.Threading.Tasks;

namespace RizoCast.MediaCore.Source.Preview;

/// <summary>
/// Single-frame latch backing an MJPEG stream. Per ADR-0057 (d) each <c>DevicePreviewHost</c> (one per
/// <c>GET /api/devices/{name}/preview</c> connection) owns a private instance — its appsink writes the latest
/// JPEG frame here, the endpoint pulls via <see cref="WaitForUpdateAsync"/>. Single writer / concurrent readers
/// coordinate via <c>Volatile</c> on the byte buffer plus a single-shot
/// <see cref="TaskCompletionSource{TResult}"/> pulsed on every <see cref="Set"/>/<see cref="Clear"/>.
///
/// <para>
/// <b>Latch + notification, not a queue.</b> Preview never needs frame N if N+1 exists — the latch drops frames
/// a slow client can't keep up with (no backpressure on the producer), and the notification pushes the freshest
/// frame as it lands instead of polling.
/// </para>
///
/// <para>
/// <b>Shared TCS.</b> All concurrent connections await the same in-flight TCS; <see cref="Set"/> swaps it out and
/// completes it, waking every awaiter at once. No per-client allocation or subscription bookkeeping.
/// </para>
/// </summary>
public sealed class PreviewFrameStore
{
    private byte[]? _latest;
    private long _latestAtTicks;

    // Shared "next-frame" promise: completed by Set (new bytes) or Clear (null = "stream ended").
    // Lazily created on first wait; swapped out atomically on every pulse.
    private TaskCompletionSource<byte[]?>? _pending;

    /// <summary>
    /// Read the latest frame WITHOUT waiting. <c>bytes == null</c> = no frame yet, or pipeline closed. Lets the
    /// MJPEG endpoint's first iteration push the most recent latched frame immediately (no one-tick wait).
    /// </summary>
    public (byte[]? Bytes, DateTimeOffset At) TryGet()
    {
        var bytes = Volatile.Read(ref _latest);
        var ticks = Interlocked.Read(ref _latestAtTicks);
        var at = ticks == 0 ? DateTimeOffset.MinValue : new DateTimeOffset(ticks, TimeSpan.Zero);
        return (bytes, at);
    }

    /// <summary>
    /// Await the next <see cref="Set"/>/<see cref="Clear"/> pulse. Returns the freshly latched bytes, or
    /// <c>null</c> when <see cref="Clear"/> fired ("stream ended"). Cancellable via
    /// <paramref name="cancellationToken"/> (typically <c>RequestAborted</c>); cancellation throws
    /// <see cref="OperationCanceledException"/> so the streaming loop's <c>try</c>/<c>using</c> disposes cleanly.
    /// </summary>
    public Task<byte[]?> WaitForUpdateAsync(CancellationToken cancellationToken)
    {
        var tcs = Volatile.Read(ref _pending);
        if (tcs is null)
        {
            // RunContinuationsAsynchronously so the AppSink writer thread doesn't run the endpoint's
            // serialisation inline — that would back-pressure the appsink and starve the producer.
            var fresh = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs = Interlocked.CompareExchange(ref _pending, fresh, null) ?? fresh;
        }
        return tcs.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Replace the latched frame and wake every awaiter. <paramref name="bytes"/> must be a fresh, caller-owned
    /// array (the AppSink handler materialises it out of the GStreamer buffer first).
    /// </summary>
    public void Set(byte[] bytes)
    {
        // Single writer (AppSink); readers see the previous or new array, never a partial buffer. Interlocked
        // timestamp keeps the (bytes, ticks) pair monotonic.
        Volatile.Write(ref _latest, bytes);
        Interlocked.Exchange(ref _latestAtTicks, DateTimeOffset.UtcNow.UtcTicks);

        // Yank the pending TCS so the next waiter creates a fresh one. TrySetResult tolerates no awaiter.
        var tcs = Interlocked.Exchange(ref _pending, null);
        tcs?.TrySetResult(bytes);
    }

    /// <summary>
    /// Drop the latched frame and signal every awaiter that the stream ended. Invoked by <c>DevicePreviewHost</c>
    /// on fault/teardown — the endpoint sees <c>null</c>, exits, and disposes the preview host (releasing the
    /// compose refcounts → 15 s grace per source, ADR-0011).
    /// </summary>
    public void Clear()
    {
        Volatile.Write(ref _latest, null);
        Interlocked.Exchange(ref _latestAtTicks, 0L);

        // null result = "stream ended"; endpoints break out and dispose their lifecycle handle.
        var tcs = Interlocked.Exchange(ref _pending, null);
        tcs?.TrySetResult(null);
    }
}
