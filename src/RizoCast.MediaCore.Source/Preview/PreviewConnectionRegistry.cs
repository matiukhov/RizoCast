using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace RizoCast.MediaCore.Source.Preview;

/// <summary>
/// Active MJPEG connection bookkeeping (device-scoped, ADR-0057 (d)). Each
/// <c>GET /api/devices/{name}/preview</c> stream registers its <see cref="CancellationTokenSource"/> while its
/// <c>DevicePreviewHost</c> holds <c>"compose"</c> refcounts; <c>POST /api/runtime/stop</c> and
/// <c>RtspServerHost.OnConfigChanged</c> call <see cref="CancelAllAsync"/> to force-close every connection so
/// preview hosts dispose deterministically before <see cref="Lifecycle.ICaptureLifecycle.ForceCloseAsync"/>.
///
/// <para>
/// <b>Why a registry, not just ForceCloseAsync.</b> Per-stream refcount handles outlive producer teardown and
/// release only when the streaming loop's <c>finally</c> runs — but without an external cancel each loop blocks
/// forever in <see cref="PreviewFrameStore.WaitForUpdateAsync"/>. Cancelling each connection's token drives the
/// loops to <see cref="OperationCanceledException"/>, so the preview host disposes.
/// </para>
///
/// <para>
/// <b>Threading.</b> <see cref="ConcurrentDictionary{TKey,TValue}"/> bounds concurrent register/unregister;
/// <see cref="CancelAllAsync"/> snapshots and clears in one shot so a racing <see cref="Register"/> can't see a
/// half-cleared dict.
/// </para>
/// </summary>
public sealed class PreviewConnectionRegistry
{
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _connections =
        new(StringComparer.Ordinal);
    private readonly ILogger<PreviewConnectionRegistry> _logger;

    public PreviewConnectionRegistry(ILogger<PreviewConnectionRegistry> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Track <paramref name="cts"/> under <paramref name="connectionId"/> for an MJPEG stream's duration. Returns
    /// an <see cref="IDisposable"/> that removes the entry (disposed in the endpoint's <c>finally</c> so stale
    /// entries don't accumulate). The disposer does NOT cancel <paramref name="cts"/> — cancellation comes from
    /// the request's aborted token or <see cref="CancelAllAsync"/>.
    /// </summary>
    public IDisposable Register(string connectionId, CancellationTokenSource cts)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionId);
        ArgumentNullException.ThrowIfNull(cts);

        if (!_connections.TryAdd(connectionId, cts))
        {
            throw new InvalidOperationException(
                $"Preview connection id '{connectionId}' is already registered. " +
                "Connection ids must be unique per active stream.");
        }
        return new Releaser(this, connectionId);
    }

    /// <summary>
    /// Cancel every registered connection's token. Streaming endpoints unblock from
    /// <see cref="PreviewFrameStore.WaitForUpdateAsync"/>, dispose, and release their lifecycle handle. The dict
    /// is empty on return; later connections start fresh against the post-close lifecycle.
    /// </summary>
    public Task CancelAllAsync()
    {
        var snapshot = _connections.ToArray();
        _connections.Clear();
        if (snapshot.Length == 0) return Task.CompletedTask;

        _logger.LogInformation("preview-connections-cancel-all · count={Count}", snapshot.Length);
        foreach (var (id, cts) in snapshot)
        {
            try
            {
                cts.Cancel();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "preview-connection-cancel failed · connectionId={ConnectionId}", id);
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>Diagnostic count for status endpoints / operator log breadcrumbs. Read is racy but suitable for monitoring.</summary>
    public int ActiveConnectionCount => _connections.Count;

    private sealed class Releaser : IDisposable
    {
        private readonly PreviewConnectionRegistry _owner;
        private readonly string _id;
        private int _disposed;

        public Releaser(PreviewConnectionRegistry owner, string id)
        {
            _owner = owner;
            _id = id;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _owner._connections.TryRemove(_id, out _);
        }
    }
}
