using System;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Media;

namespace RizoCast.Hosting.Logging;

/// <summary>
/// Formats whitelisted <see cref="LogRecord"/>s as <c>[HH:MM:SS LVL] message</c> on the
/// process stdout. Multi-line content (stack traces, raw JSON) is dropped before write
/// so the terminal stays single-line per logging.md §Terminal output.
/// </summary>
internal sealed class TerminalSink
{
    private static readonly object SyncRoot = new();
    private readonly TextWriter _writer;

    public TerminalSink(TextWriter writer)
    {
        _writer = writer;
    }

    public void Write(LogRecord record)
    {
        var level = MapLevelShort(record.Level);
        var time = record.Ts.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var message = OneLine(record.Message);

        var sb = new StringBuilder(message.Length + 24);
        sb.Append('[').Append(time).Append(' ').Append(level).Append("] ").Append(message);

        if (record.ErrorCode is { Length: > 0 } code)
        {
            sb.Append(" (code=").Append(code).Append(')');
        }

        if (record.TraceId is { Length: > 0 } trace)
        {
            sb.Append(" (trace=").Append(trace).Append(')');
        }

        lock (SyncRoot)
        {
            _writer.WriteLine(sb.ToString());
        }
    }

    private static string MapLevelShort(string level) => level switch
    {
        nameof(LogLevel.Trace) => "TRC",
        nameof(LogLevel.Debug) => "DBG",
        nameof(LogLevel.Information) => "INF",
        nameof(LogLevel.Warning) => "WRN",
        nameof(LogLevel.Error) => "ERR",
        nameof(LogLevel.Critical) => "CRT",
        _ => "???",
    };

    private static string OneLine(string text)
    {
        var idx = text.IndexOfAny(['\r', '\n']);
        return idx < 0 ? text : text[..idx];
    }
}
