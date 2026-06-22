using System;
using System.Collections.Generic;

namespace RizoCast.Contracts.Media;

/// <summary>
/// Persisted shape of a single JSON Lines record in <c>data/logs/logs-*.log</c> /
/// <c>data/logs/rtsp/runtime-*.log</c>. Mirrors the schema in
/// <see href="../../docs/logging.md#file-record-schema-json-lines">logging.md §File record schema</see>.
/// Lives in <see cref="RizoCast.Contracts.Media"/> because RTSP-runtime correlation will
/// add fields here in Phase 1b without disturbing Source DTOs.
/// </summary>
public sealed record LogRecord
{
    /// <summary>UTC ISO 8601 with millisecond precision.</summary>
    public required DateTimeOffset Ts { get; init; }

    /// <summary>String form of <c>Microsoft.Extensions.Logging.LogLevel</c> — Trace/Debug/Information/Warning/Error/Critical.</summary>
    public required string Level { get; init; }

    /// <summary>Logger category — usually the <c>ILogger&lt;T&gt;</c> type name.</summary>
    public required string Category { get; init; }

    /// <summary>Stable id inside <see cref="Category"/>. Zero means unspecified.</summary>
    public required int EventId { get; init; }

    /// <summary>Single-line message. Must not embed stack traces or secrets.</summary>
    public required string Message { get; init; }

    /// <summary>Structured fields lifted out of <c>state</c> at log time. Always present, possibly empty.</summary>
    public required IReadOnlyDictionary<string, object?> Props { get; init; }

    /// <summary>ASP.NET Core <c>Activity.TraceId</c> when an HTTP request is on the stack; <c>null</c> for pipeline events.</summary>
    public string? TraceId { get; init; }

    /// <summary>One of <see cref="RizoCast.Contracts.Errors.ErrorCodes"/> when the record is an error emission, otherwise <c>null</c>.</summary>
    public string? ErrorCode { get; init; }

    public ExceptionInfo? Exception { get; init; }
}

public sealed record ExceptionInfo
{
    public required string Type { get; init; }
    public required string Message { get; init; }
    public required string Stack { get; init; }
}
