using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RizoCast.Contracts.Source;

/// <summary>
/// Lifecycle state of the shared Source capture pipeline. Exposed via
/// <c>GET /api/capture/status</c>'s <c>lifecycle</c> field per
/// <see href="../../docs/adr/0011-shared-source-capture-refcount.md">ADR-0011</see>.
/// Demand-driven: first consumer opens hardware (Closed → Open); last consumer leaving
/// enters Grace for a fixed 15 s — a re-acquire in that window cancels the timer, expiry
/// closes hardware.
/// </summary>
public sealed record CaptureLifecycleStatus
{
    /// <summary>Current pipeline state. Closed = no consumers, hardware released; open = at least one consumer, hardware active; grace = no consumers but timer still running, hardware held open.</summary>
    public required LifecycleStateValue Pipeline { get; init; }

    /// <summary>Total number of active consumer slots. Sum of <see cref="Consumers"/> values.</summary>
    public required int ConsumerCount { get; init; }

    /// <summary>Per-kind breakdown of active consumer slots. Keys are <c>"rtsp"</c>, <c>"preview"</c>, or <c>"manual"</c> per ADR-0011 §Consumer kinds. Kinds with zero slots are omitted (no zero-valued entries).</summary>
    public required IReadOnlyDictionary<string, int> Consumers { get; init; }

    /// <summary>UTC instant when the current grace window ends. <c>null</c> outside of <see cref="LifecycleStateValue.Grace"/>; UI compares this against the wall clock to render a countdown.</summary>
    public DateTimeOffset? GraceUntil { get; init; }

    /// <summary>UTC instant when the pipeline most recently opened (transitioned 0 → 1 consumer). <c>null</c> while closed. Diagnostic — surfaces "how long has the pipeline been up" without subscribing to events.</summary>
    public DateTimeOffset? OpenedAt { get; init; }
}

/// <summary>
/// Closed enum for <see cref="CaptureLifecycleStatus.Pipeline"/> — three states mapping
/// onto ADR-0011's refcount transitions. No other wire values are valid.
/// </summary>
public enum LifecycleStateValue
{
    /// <summary>Refcount is 0 and no grace timer is pending. Hardware is released; the next acquire reopens it.</summary>
    [JsonStringEnumMemberName("closed")]
    Closed,

    /// <summary>Refcount ≥ 1. Hardware is open and the shared pipeline is in <c>PLAYING</c>.</summary>
    [JsonStringEnumMemberName("open")]
    Open,

    /// <summary>Refcount is 0 but the 15-second grace timer is still running. Hardware is still open in case a new consumer arrives before <see cref="CaptureLifecycleStatus.GraceUntil"/>.</summary>
    [JsonStringEnumMemberName("grace")]
    Grace,
}
