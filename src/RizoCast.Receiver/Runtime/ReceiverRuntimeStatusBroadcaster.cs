using System;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Receiver;

namespace RizoCast.Receiver.Runtime;

/// <summary>
/// Fans every <see cref="IReceiverRuntimeStateProvider.StateChanged"/> snapshot out to all
/// open <c>/api/runtime/status/ws</c> clients. Each connection owns a bounded
/// <see cref="Channel"/>; under back-pressure the oldest snapshot is dropped (always
/// replaceable by a newer one). Port of Source's <c>RuntimeStatusBroadcaster</c>.
/// </summary>
public sealed class ReceiverRuntimeStatusBroadcaster : IDisposable
{
    private const int ChannelCapacity = 32;
    private static readonly EventId BroadcastFailedEvent = new(3101, nameof(PumpAsync) + "-broadcastFailed");
    private static readonly JsonWriterOptions WriterOptions = new() { SkipValidation = true };

    private readonly IReceiverRuntimeStateProvider _runtime;
    private readonly ILogger<ReceiverRuntimeStatusBroadcaster> _logger;
    private readonly ConcurrentDictionary<Guid, Channel<ReceiverRuntimeStatus>> _channels = new();
    private bool _disposed;

    public ReceiverRuntimeStatusBroadcaster(
        IReceiverRuntimeStateProvider runtimeStateProvider,
        ILogger<ReceiverRuntimeStatusBroadcaster> logger)
    {
        _runtime = runtimeStateProvider;
        _logger = logger;
        _runtime.StateChanged += OnRuntimeStateChanged;
    }

    /// <summary>
    /// Drives one WebSocket connection: emits the current snapshot, then forwards every
    /// subsequent snapshot until the socket closes or <paramref name="cancellationToken"/>
    /// fires. Blocks until the socket is fully closed.
    /// </summary>
    public async Task PumpAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<ReceiverRuntimeStatus>(new BoundedChannelOptions(ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        _channels[id] = channel;

        try
        {
            // Send the current snapshot immediately so a connecting client learns the
            // current value without waiting for the next state change.
            await SendAsync(socket, _runtime.Current, cancellationToken).ConfigureAwait(false);

            var receiveTask = WaitForCloseAsync(socket, cancellationToken);
            var sendTask = ForwardChannelAsync(socket, channel, cancellationToken);

            await Task.WhenAny(receiveTask, sendTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal cancellation path — fall through to cleanup.
        }
        catch (WebSocketException ex)
        {
            _logger.Log(LogLevel.Warning, BroadcastFailedEvent,
                exception: ex,
                state: ex,
                formatter: (_, e) => $"Receiver WebSocket closed unexpectedly: {e?.Message}");
        }
        finally
        {
            _channels.TryRemove(id, out _);
            channel.Writer.TryComplete();

            if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
            {
                try
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (WebSocketException)
                {
                    // Best-effort close.
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _runtime.StateChanged -= OnRuntimeStateChanged;

        foreach (var (_, channel) in _channels)
        {
            channel.Writer.TryComplete();
        }
        _channels.Clear();
    }

    private void OnRuntimeStateChanged(object? sender, ReceiverRuntimeStatus status)
    {
        foreach (var (_, channel) in _channels)
        {
            channel.Writer.TryWrite(status);
        }
    }

    private static async Task ForwardChannelAsync(
        WebSocket socket,
        Channel<ReceiverRuntimeStatus> channel,
        CancellationToken cancellationToken)
    {
        while (await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (channel.Reader.TryRead(out var status))
            {
                await SendAsync(socket, status, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task SendAsync(WebSocket socket, ReceiverRuntimeStatus status, CancellationToken cancellationToken)
    {
        using var buffer = new System.IO.MemoryStream();
        await using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            // Envelope (type+data) matches Source's broadcaster so the WebClient's shared
            // ws hook dispatches on `type`. Discriminator "receiver-runtime-status" avoids
            // colliding with Source's "runtime-status" if one consumer observes both sockets.
            writer.WriteStartObject();
            writer.WriteString("type", "receiver-runtime-status");
            writer.WritePropertyName("data");
            JsonSerializer.Serialize(writer, status, RizoCastJsonContext.Default.ReceiverRuntimeStatus);
            writer.WriteEndObject();
        }

        var segment = new ArraySegment<byte>(buffer.GetBuffer(), 0, (int)buffer.Length);
        await socket.SendAsync(segment, WebSocketMessageType.Text, endOfMessage: true, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task WaitForCloseAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[256];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when cancellationToken fires.
        }
    }
}
