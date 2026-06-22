using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using Microsoft.Extensions.Logging;
using RizoCast.MediaCore.Source.Rtsp;

namespace RizoCast.Source.Logging;

/// <summary>
/// File-backed <see cref="IRtspSessionLog"/>. Writes JSON Lines to
/// <c>data/logs/rtsp/runtime-&lt;sessionId&gt;.log</c>, one record per <see cref="Log"/> call.
///
/// <para>
/// <b>Durability.</b> <see cref="FileOptions.WriteThrough"/> + per-write
/// <see cref="FileStream.Flush(bool)"/> (<c>flushToDisk: true</c>), so a hard kill loses at most
/// the in-flight record. Cost (~150 µs/write on SSD) is below the session-event rate.
/// </para>
///
/// <para>
/// <b>Thread safety.</b> <see cref="Log"/> is called from multiple GStreamer signal-callback
/// threads; a single <see cref="System.Threading.Lock"/> serialises writes so concurrent callers
/// queue rather than tear records.
/// </para>
/// </summary>
internal sealed class RtspSessionLog : IRtspSessionLog
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        // Indented=false: one record per line for tail-friendly grep.
        Indented = false,
        SkipValidation = false,
    };

    private readonly string _path;
    private readonly string _sessionId;
    private readonly Lock _writeLock = new();
    private readonly ILogger _logger;
    private FileStream? _stream;
    private bool _disposed;

    public RtspSessionLog(string path, string sessionId, ILogger logger)
    {
        _path = path;
        _sessionId = sessionId;
        _logger = logger;
        // WriteThrough = FILE_FLAG_WRITE_THROUGH: each write commits to disk + updates the
        // directory entry, so a tail sees real-time growth and a hard kill preserves logged data.
        // FileShare.Read lets the operator `Get-Content -Wait` the active file.
        _stream = new FileStream(
            _path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 4096,
            FileOptions.WriteThrough);

        // "session open" breadcrumb so the file appears with a connect-time even if no later
        // events arrive.
        Log("session-open", new Dictionary<string, object?>
        {
            ["sessionId"] = sessionId,
        });
    }

    public void Log(string @event, IReadOnlyDictionary<string, object?>? props = null)
    {
        if (_disposed) return;
        lock (_writeLock)
        {
            if (_disposed) return;
            try
            {
                using var writer = new Utf8JsonWriter(_stream!, WriterOptions);
                writer.WriteStartObject();
                writer.WriteString("ts", DateTimeOffset.UtcNow.ToString("O"));
                writer.WriteString("sessionId", _sessionId);
                writer.WriteString("event", @event);
                if (props is not null)
                {
                    writer.WriteStartObject("props");
                    foreach (var kvp in props)
                    {
                        WriteValue(writer, kvp.Key, kvp.Value);
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
                writer.Flush();
                _stream!.WriteByte((byte)'\n');
                _stream.Flush(flushToDisk: true);
            }
            catch (Exception ex)
            {
                // Best-effort — never throw from a signal callback; surface in the main log.
                _logger.LogWarning(ex, "rtsp-session-log write failed · sessionId={SessionId} · event={Event}", _sessionId, @event);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        lock (_writeLock)
        {
            if (_disposed) return;
            try
            {
                Log("session-close", null);
            }
            catch
            {
                // Ignore — we're tearing down.
            }
            _disposed = true;
            _stream?.Dispose();
            _stream = null;
        }
    }

    /// <summary>
    /// Write one property value with a type-appropriate JSON representation, falling back to
    /// <see cref="object.ToString"/> for unknown types — non-throwing, no reflection serialization.
    /// </summary>
    private static void WriteValue(Utf8JsonWriter writer, string key, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNull(key);
                break;
            case bool b:
                writer.WriteBoolean(key, b);
                break;
            case string s:
                writer.WriteString(key, s);
                break;
            case int i:
                writer.WriteNumber(key, i);
                break;
            case long l:
                writer.WriteNumber(key, l);
                break;
            case double d:
                writer.WriteNumber(key, d);
                break;
            case DateTimeOffset dto:
                writer.WriteString(key, dto.ToString("O"));
                break;
            default:
                writer.WriteString(key, value.ToString() ?? string.Empty);
                break;
        }
    }
}

/// <summary>
/// DI factory for <see cref="IRtspSessionLog"/>; owns the <c>data/logs/rtsp/</c> directory.
/// Constructed once at host start with the resolved <c>--data-dir</c>.
/// </summary>
internal sealed class RtspSessionLogFactory : IRtspSessionLogFactory
{
    private readonly string _rtspLogDir;
    private readonly ILogger<RtspSessionLog> _logger;

    public RtspSessionLogFactory(string dataDir, ILogger<RtspSessionLog> logger)
    {
        _rtspLogDir = Path.Combine(dataDir, "logs", "rtsp");
        _logger = logger;
        // Create eagerly so the first session doesn't pay the cost on its connect path. Idempotent.
        Directory.CreateDirectory(_rtspLogDir);
    }

    public IRtspSessionLog Create(string sessionId)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        // Filename uses the rtsp- prefix already in the sessionId (e.g. rtsp-0f7718d1).
        var path = Path.Combine(_rtspLogDir, $"runtime-{sessionId}.log");
        return new RtspSessionLog(path, sessionId, _logger);
    }
}
