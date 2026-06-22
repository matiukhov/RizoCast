using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Runtime;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Lifecycle;
using RizoCast.MediaCore.Source.Pipeline;
using RizoCast.MediaCore.Source.Rtsp;
using RizoCast.Source.Capture;
using RizoCast.Source.Config;
using RizoCast.Source.Runtime;

namespace RizoCast.Source.Api;

/// <summary>
/// The single host-wide admin state feed at <c>GET /api/state/ws</c> (ADR-0065). On connect it sends a
/// full <see cref="StateSnapshot"/>; thereafter it pushes one targeted message per subsystem change
/// (config / catalog / monitors / detection / runtime / capture) to every connection, plus a
/// per-connection <c>levels</c> stream gated by <c>subscribe-levels</c>. REST GET endpoints stay.
/// Snapshot/update payloads come from <see cref="StateProjections"/> and the same builders the REST
/// endpoints use, so the wire shape cannot diverge. Each socket gets a bounded <see cref="Channel{T}"/>
/// with <c>DropOldest</c>; one task forwards frames, one reads client messages, one pumps levels.
/// </summary>
internal sealed class StateFeedBroadcaster : IDisposable
{
    private const int ChannelCapacity = 64;
    private static readonly JsonWriterOptions WriterOptions = new() { SkipValidation = true };
    private static readonly TimeSpan LevelsInterval = TimeSpan.FromMilliseconds(100); // ~10 Hz

    private readonly ISourceConfigStore _configStore;
    private readonly ISourcePoolRegistry _pool;
    private readonly ICaptureLifecycle _lifecycle;
    private readonly IRuntimeStateProvider _runtime;
    private readonly IHardwareDetectionService _detection;
    private readonly IDeviceEnumerator _enumerator;
    private readonly DeviceLevelsSnapshotStore _levels;
    private readonly IRtspViewerCount _viewers;
    private readonly IDeviceRuntimeProvider _deviceRuntime;
    private readonly ILogger<StateFeedBroadcaster> _logger;

    private readonly ConcurrentDictionary<Guid, Channel<byte[]>> _channels = new();
    private bool _disposed;

    public StateFeedBroadcaster(
        ISourceConfigStore configStore,
        ISourcePoolRegistry pool,
        ICaptureLifecycle lifecycle,
        IRuntimeStateProvider runtime,
        IHardwareDetectionService detection,
        IDeviceEnumerator enumerator,
        DeviceLevelsSnapshotStore levels,
        IRtspViewerCount viewers,
        IDeviceRuntimeProvider deviceRuntime,
        ILogger<StateFeedBroadcaster> logger)
    {
        _configStore = configStore;
        _pool = pool;
        _lifecycle = lifecycle;
        _runtime = runtime;
        _detection = detection;
        _enumerator = enumerator;
        _levels = levels;
        _viewers = viewers;
        _deviceRuntime = deviceRuntime;
        _logger = logger;

        // Subscribe once for the singleton's lifetime; Dispose unhooks.
        _configStore.ConfigChanged += OnConfigChanged;
        _lifecycle.Changed += OnLifecycleChanged;
        _runtime.StateChanged += OnRuntimeChanged;
        _detection.StatusChanged += OnDetectionChanged;
        _detection.CatalogUpdated += OnCatalogUpdated;
        _viewers.ActiveClientCountChanged += OnViewerCountChanged;
        _deviceRuntime.DeviceRuntimeChanged += OnDeviceRuntimeChanged;
    }

    /// <summary>Drives one WebSocket: sends the snapshot, then forwards pushes + reads client messages
    /// + pumps levels until the socket closes or <paramref name="ct"/> fires.</summary>
    public async Task PumpAsync(WebSocket socket, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        _channels[id] = channel;
        var subscriptions = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        _logger.LogInformation("state-feed connected · connectionId={ConnectionId}", id);

        try
        {
            // Snapshot first in this client's channel (count already includes it), then broadcast the
            // updated count to ALL channels so existing tabs see the new total without reconnecting.
            channel.Writer.TryWrite(await BuildSnapshotEnvelopeAsync(ct).ConfigureAwait(false));
            Broadcast(BuildAdminConnectionsEnvelope());

            var send = ForwardChannelAsync(socket, channel, ct);
            var receive = ReceiveLoopAsync(socket, subscriptions, ct);
            var levels = PumpLevelsAsync(channel, subscriptions, ct);
            await Task.WhenAny(send, receive, levels).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* normal */ }
        catch (WebSocketException ex)
        {
            _logger.LogInformation(ex, "state-feed WS failed (likely disconnect) · connectionId={ConnectionId}", id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "state-feed loop failed · connectionId={ConnectionId}", id);
        }
        finally
        {
            _channels.TryRemove(id, out _);
            Broadcast(BuildAdminConnectionsEnvelope());
            channel.Writer.TryComplete();
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false); }
                catch (WebSocketException) { /* best-effort */ }
            }
            _logger.LogInformation("state-feed disconnected · connectionId={ConnectionId}", id);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _configStore.ConfigChanged -= OnConfigChanged;
        _lifecycle.Changed -= OnLifecycleChanged;
        _runtime.StateChanged -= OnRuntimeChanged;
        _detection.StatusChanged -= OnDetectionChanged;
        _detection.CatalogUpdated -= OnCatalogUpdated;
        _viewers.ActiveClientCountChanged -= OnViewerCountChanged;
        _deviceRuntime.DeviceRuntimeChanged -= OnDeviceRuntimeChanged;
        foreach (var (_, ch) in _channels) ch.Writer.TryComplete();
        _channels.Clear();
    }

    // ── Event handlers → targeted broadcasts ────────────────────────────────────
    private void OnConfigChanged(object? sender, SourceConfig cfg) => Broadcast(BuildConfigEnvelope(cfg));
    private void OnLifecycleChanged(object? sender, CaptureLifecycleStatus s) => Broadcast(BuildCaptureEnvelope(s));
    private void OnViewerCountChanged(object? sender, EventArgs e) => Broadcast(BuildCaptureEnvelope(_lifecycle.GetStatus()));
    private void OnRuntimeChanged(object? sender, RuntimeStatus s) => Broadcast(WrapEnvelope("runtime", Serialize(s, RizoCastJsonContext.Default.RuntimeStatus)));
    private void OnDetectionChanged(object? sender, HardwareDetectionStatus s) => Broadcast(WrapEnvelope("detection", Serialize(s, RizoCastJsonContext.Default.HardwareDetectionStatus)));
    private void OnDeviceRuntimeChanged(object? sender, EventArgs e)
        => Broadcast(WrapEnvelope("device-runtime", Serialize(_deviceRuntime.SnapshotDeviceRuntime().ToArray(), RizoCastJsonContext.Default.DeviceRuntimeEntryArray)));
    private void OnCatalogUpdated(object? sender, CaptureCatalog c)
    {
        Broadcast(WrapEnvelope("catalog", Serialize(c, RizoCastJsonContext.Default.CaptureCatalog)));
        // Re-enumerate monitors alongside the catalog so a hot-plugged display refreshes in every tab
        // without reconnect. Fire-and-forget: this fires on the detection worker thread, enumeration
        // is async + best-effort.
        _ = BroadcastMonitorsAsync();
    }

    private async Task BroadcastMonitorsAsync()
    {
        var monitors = await EnumerateMonitorsSafeAsync(CancellationToken.None).ConfigureAwait(false);
        Broadcast(WrapEnvelope("monitors", Serialize(monitors, RizoCastJsonContext.Default.CaptureCatalogMonitors)));
    }

    private void Broadcast(byte[] envelope)
    {
        if (_disposed) return;
        foreach (var (_, ch) in _channels) ch.Writer.TryWrite(envelope);
    }

    // ── Envelope builders (reuse StateProjections + the REST status builders) ────
    private async Task<byte[]> BuildSnapshotEnvelopeAsync(CancellationToken ct)
    {
        var cfg = _configStore.Current;
        var snapshot = new StateSnapshot
        {
            Config = cfg,
            Sources = StateProjections.BuildSourceList(_pool),
            Devices = StateProjections.BuildDeviceList(cfg),
            Catalog = _detection.LatestCatalog ?? StateProjections.EmptyCatalog(),
            Monitors = await EnumerateMonitorsSafeAsync(ct).ConfigureAwait(false),
            Detection = _detection.GetStatus(),
            Runtime = _runtime.Current,
            Capture = StateProjections.BuildCaptureStatus(cfg, _lifecycle.GetStatus(), _viewers.ActiveClientCount),
            // _channels already includes the just-connected client at this point (added above).
            AdminConnections = _channels.Count,
            DeviceRuntime = _deviceRuntime.SnapshotDeviceRuntime(),
        };
        return WrapEnvelope("snapshot", Serialize(snapshot, RizoCastJsonContext.Default.StateSnapshot));
    }

    private byte[] BuildConfigEnvelope(SourceConfig cfg)
    {
        var update = new ConfigUpdate
        {
            Config = cfg,
            Sources = StateProjections.BuildSourceList(_pool),
            Devices = StateProjections.BuildDeviceList(cfg),
        };
        return WrapEnvelope("config", Serialize(update, RizoCastJsonContext.Default.ConfigUpdate));
    }

    private byte[] BuildCaptureEnvelope(CaptureLifecycleStatus lifecycle)
        => WrapEnvelope("capture", Serialize(StateProjections.BuildCaptureStatus(_configStore.Current, lifecycle, _viewers.ActiveClientCount), RizoCastJsonContext.Default.CaptureStatus));

    private byte[] BuildAdminConnectionsEnvelope()
        => WrapEnvelope("admin-connections", Serialize(new AdminConnections { Count = _channels.Count }, RizoCastJsonContext.Default.AdminConnections));

    private async Task<CaptureCatalogMonitors> EnumerateMonitorsSafeAsync(CancellationToken ct)
    {
        // Monitor enumeration can throw on a headless box; the snapshot must still go out, so fall
        // back to an empty list (the UI shows "no monitors", same as the REST endpoint's error path).
        try { return await _enumerator.EnumerateMonitorsAsync(ct).ConfigureAwait(false); }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "state-feed monitor enumeration failed; sending empty list");
            return new CaptureCatalogMonitors { Devices = Array.Empty<DesktopMonitor>() };
        }
    }

    // ── Client→server receive loop: subscribe/unsubscribe levels ─────────────────
    private async Task ReceiveLoopAsync(WebSocket socket, ConcurrentDictionary<string, byte> subs, CancellationToken ct)
    {
        var buffer = new byte[1024];
        while (socket.State == WebSocketState.Open)
        {
            var result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return;
            if (result.MessageType != WebSocketMessageType.Text || result.Count == 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(buffer, 0, result.Count));
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                var name = root.TryGetProperty("data", out var d) && d.TryGetProperty("deviceName", out var n) ? n.GetString() : null;
                if (string.IsNullOrEmpty(name)) continue;
                if (type == "subscribe-levels") subs[name] = 0;
                else if (type == "unsubscribe-levels") subs.TryRemove(name, out _);
            }
            catch (JsonException) { /* ignore malformed client frame */ }
        }
    }

    // ── Per-connection levels pump (~10 Hz while subscriptions exist) ────────────
    private async Task PumpLevelsAsync(Channel<byte[]> channel, ConcurrentDictionary<string, byte> subs, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(LevelsInterval);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            if (subs.IsEmpty) continue;
            foreach (var name in subs.Keys)
            {
                var dto = StateProjections.BuildLevels(_levels.TryRead(name));
                var msg = new DeviceLevelsMessage { DeviceName = name, Levels = dto };
                channel.Writer.TryWrite(WrapEnvelope("levels", Serialize(msg, RizoCastJsonContext.Default.DeviceLevelsMessage)));
            }
        }
    }

    // ── Wire helpers (mirror CaptureFeedBroadcaster) ─────────────────────────────
    private static byte[] Serialize<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
        => JsonSerializer.SerializeToUtf8Bytes(value, info);

    private static byte[] WrapEnvelope(string type, byte[] dataBytes)
    {
        using var buffer = new MemoryStream(dataBytes.Length + 32);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("type", type);
            writer.WritePropertyName("data");
            writer.WriteRawValue(dataBytes, skipInputValidation: true);
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }

    private static async Task ForwardChannelAsync(WebSocket socket, Channel<byte[]> channel, CancellationToken ct)
    {
        while (await channel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            while (channel.Reader.TryRead(out var bytes))
            {
                if (socket.State != WebSocketState.Open) return;
                await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
    }
}
