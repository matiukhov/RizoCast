using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Media;

namespace RizoCast.Hosting.Logging;

/// <summary>
/// Backing logger for every <c>ILogger&lt;T&gt;</c> instance. Composes a
/// <see cref="LogRecord"/> on each invocation and hands it to
/// <see cref="RizoCastLoggerProvider"/> for fan-out to file + terminal.
/// </summary>
internal sealed class RizoCastLogger : ILogger
{
    private readonly string _category;
    private readonly RizoCastLoggerProvider _provider;

    public RizoCastLogger(string category, RizoCastLoggerProvider provider)
    {
        _category = category;
        _provider = provider;
    }

    public IDisposable BeginScope<TState>(TState state) where TState : notnull =>
        _provider.ScopeProvider?.Push(state) ?? NullScope.Instance;

    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(formatter);

        var props = new Dictionary<string, object?>();
        string? errorCode = null;
        CollectProps(state, props, ref errorCode);
        AddScopeProps(props);

        var record = new LogRecord
        {
            Ts = DateTimeOffset.UtcNow,
            Level = logLevel.ToString(),
            Category = _category,
            EventId = eventId.Id,
            Message = formatter(state, exception),
            Props = props,
            TraceId = Activity.Current?.TraceId.ToString(),
            ErrorCode = errorCode,
            Exception = exception is null ? null : Map(exception),
        };

        _provider.Write(record, ShouldTerminal(record));
    }

    /// <summary>
    /// Lifts structured key/value pairs out of the logger <c>state</c> into the record's
    /// <c>props</c> bag. Microsoft's logging APIs encode structured state as
    /// <see cref="IReadOnlyList{T}"/> of <see cref="KeyValuePair{TKey,TValue}"/>; the
    /// <c>{OriginalFormat}</c> entry is the template string itself — we skip it because
    /// the formatter already produced the rendered message.
    /// </summary>
    /// <remarks>
    /// A property named <c>errorCode</c> is mirrored into <see cref="LogRecord.ErrorCode"/>
    /// so the file schema's top-level <c>errorCode</c> field (logging.md) is populated
    /// without callers having to thread it separately.
    /// </remarks>
    private static void CollectProps<TState>(TState state, IDictionary<string, object?> props, ref string? errorCode)
    {
        if (state is IReadOnlyList<KeyValuePair<string, object?>> kvs)
        {
            foreach (var kv in kvs)
            {
                // {OriginalFormat} is Microsoft.Extensions.Logging's marker for the raw
                // template string; the rendered message already lives in record.Message,
                // so re-emitting the template just doubles file size.
                if (string.Equals(kv.Key, "{OriginalFormat}", StringComparison.Ordinal))
                {
                    continue;
                }

                props[kv.Key] = kv.Value;

                // Promote the first errorCode prop to the record's top-level field. Later
                // duplicates are kept in props but don't override — the call site closest
                // to the failure wins.
                if (errorCode is null
                    && string.Equals(kv.Key, "errorCode", StringComparison.Ordinal)
                    && kv.Value is string code)
                {
                    errorCode = code;
                }
            }
        }
    }

    /// <summary>
    /// Folds active <see cref="ILogger.BeginScope{TState}"/> values into the props bag, following the
    /// same {OriginalFormat}-skip rule as <see cref="CollectProps"/>. Per-RTSP logging writes to a
    /// separate file via Source-side <c>IRtspSessionLog</c>; callers wanting the session id in the
    /// main log pass it explicitly as a structured prop.
    /// </summary>
    private void AddScopeProps(IDictionary<string, object?> props)
    {
        _provider.ScopeProvider?.ForEachScope((scope, target) =>
        {
            if (scope is IReadOnlyList<KeyValuePair<string, object?>> list)
            {
                foreach (var kv in list)
                {
                    if (!string.Equals(kv.Key, "{OriginalFormat}", StringComparison.Ordinal))
                    {
                        target[kv.Key] = kv.Value;
                    }
                }
            }
        }, props);
    }

    /// <summary>
    /// Snapshots the exception into <see cref="ExceptionInfo"/>. We capture the fully
    /// qualified type name (so log readers can grep <c>"type":"System.IO.IOException"</c>),
    /// the message, and the rendered stack — but never the inner exception tree, because
    /// <see cref="System.Exception.StackTrace"/> already concatenates inner frames via
    /// "  ---&gt; ..." separators.
    /// </summary>
    private static ExceptionInfo Map(Exception ex) => new()
    {
        Type = ex.GetType().FullName ?? ex.GetType().Name,
        Message = ex.Message,
        Stack = ex.StackTrace ?? string.Empty,
    };

    /// <summary>
    /// Terminal whitelist (logging.md §Terminal output): every Error/Critical record hits the
    /// terminal unconditionally, plus Warning/Information records whose category starts with one of
    /// the host-supplied prefixes (each host supplies its own list, keeping this class
    /// domain-agnostic). Debug/Trace only land in the JSON-Lines file.
    /// </summary>
    private bool ShouldTerminal(LogRecord record)
    {
        if (string.Equals(record.Level, nameof(LogLevel.Error), StringComparison.Ordinal)
            || string.Equals(record.Level, nameof(LogLevel.Critical), StringComparison.Ordinal))
        {
            return true;
        }

        // Host-marked file-only EventIds never reach the terminal (checked AFTER Error/Critical
        // so a genuine error is never silenced). Lets a high-frequency diagnostic stay in the
        // JSON-Lines file without spamming the console — used for the path-latency heartbeat.
        if (_provider.TerminalSuppressedEventIds.Contains(record.EventId))
        {
            return false;
        }

        if (string.Equals(record.Level, nameof(LogLevel.Warning), StringComparison.Ordinal)
            || string.Equals(record.Level, nameof(LogLevel.Information), StringComparison.Ordinal))
        {
            // Linear scan is fine — prefix lists are small (~5 entries per host) and
            // logging is not a hot path. Allocating a HashSet would not pay back.
            var prefixes = _provider.TerminalCategoryPrefixes;
            for (var i = 0; i < prefixes.Count; i++)
            {
                if (record.Category.StartsWith(prefixes[i], StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Singleton scope handle returned by <see cref="BeginScope"/> when the host hasn't
    /// installed an <see cref="IExternalScopeProvider"/>. Disposing it is a no-op — the
    /// alternative (returning <c>null</c>) violates the <see cref="ILogger"/> contract
    /// and makes callers wrap every <c>BeginScope</c> in a null check.
    /// </summary>
    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        public void Dispose() { }
    }
}
