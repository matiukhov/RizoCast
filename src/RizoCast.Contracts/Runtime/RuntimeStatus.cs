using System;
using System.Text.Json.Serialization;
using RizoCast.Contracts.Source;

namespace RizoCast.Contracts.Runtime;

/// <summary>
/// Snapshot returned by <c>GET /api/runtime/status</c> and broadcast over the
/// <c>/api/runtime/status/ws</c> WebSocket. State semantics + step ordering in
/// <see href="../../docs/runtime-states.md">runtime-states.md</see>. Every field except
/// <see cref="State"/> and <see cref="Hardware"/> is nullable (the snapshot is meaningful when
/// <c>idle</c>); <see cref="Hardware"/> is always present because it gates whether the UI's
/// Hardware tab is interactive.
/// </summary>
public sealed record RuntimeStatus
{
    public required SourceRuntimeStateValue State { get; init; }

    /// <summary>UTC timestamp the current state was entered. Drives the "running for N seconds" header in the UI.</summary>
    public DateTimeOffset? Since { get; init; }

    /// <summary>Current pipeline step inside <c>starting</c>/<c>stopping</c>. Null while in steady states (<c>idle</c>/<c>running</c>/<c>failed</c>) other than terminal <see cref="RuntimePipelineStep.RtspOutput"/>.</summary>
    public RuntimePipelineStep? PipelineStep { get; init; }

    /// <summary>Populated when state is <c>failed</c> or as a sticky breadcrumb after a transient error. Cleared on entering <c>idle</c>.</summary>
    public RuntimeLastError? LastError { get; init; }

    /// <summary>Encoder element details once a pipeline is active. <c>EncoderPreset</c> deleted per
    /// ADR-0057 (f) — codecs are per-device, elements node-global.</summary>
    public RuntimeEncoderInfo? Encoder { get; init; }

    /// <summary>RTSP publication URL + client count. Null in Phase 1a (no RTSP server yet).</summary>
    public RuntimeRtspInfo? Rtsp { get; init; }

    /// <summary>Hardware-detection sub-state. Always present — the UI Hardware tab depends on it from day one.</summary>
    public required RuntimeHardwareInfo Hardware { get; init; }
}

/// <summary>Top-level runtime states. Transitions diagram lives in <see href="../../docs/runtime-states.md#transitions">runtime-states.md §Transitions</see>.</summary>
public enum SourceRuntimeStateValue
{
    [JsonStringEnumMemberName("idle")] Idle,
    [JsonStringEnumMemberName("starting")] Starting,
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("stopping")] Stopping,
    [JsonStringEnumMemberName("failed")] Failed,
}

/// <summary>
/// Ordered pipeline steps inside the <c>starting</c>/<c>stopping</c> states
/// (<see href="../../docs/runtime-states.md#pipeline-steps">runtime-states.md §Pipeline steps</see>);
/// member order is the canonical sequence so a switch reads top-to-bottom.
/// </summary>
public enum RuntimePipelineStep
{
    [JsonStringEnumMemberName("validate-config")] ValidateConfig,
    [JsonStringEnumMemberName("resolve-hardware")] ResolveHardware,
    [JsonStringEnumMemberName("open-capture")] OpenCapture,
    [JsonStringEnumMemberName("build-pipeline")] BuildPipeline,
    [JsonStringEnumMemberName("start-rtsp-server")] StartRtspServer,
    [JsonStringEnumMemberName("pipeline-playing")] PipelinePlaying,

    /// <summary>Terminal "informational" step for <c>running</c> — not a transient state, just a label so the UI can show "RTSP output active".</summary>
    [JsonStringEnumMemberName("rtsp-output")] RtspOutput,

    [JsonStringEnumMemberName("stop-rtsp-server")] StopRtspServer,
    [JsonStringEnumMemberName("teardown-pipeline")] TeardownPipeline,
    [JsonStringEnumMemberName("close-capture")] CloseCapture,
}

/// <summary>Encoder slice of the runtime snapshot — what's actually wired into the pipeline (vs what
/// <c>source.config.json</c> requests). Element names only; <c>EncoderPreset</c> died with the
/// per-device codec rework (ADR-0057 (f)) — codecs per-device, elements node-global.</summary>
public sealed record RuntimeEncoderInfo
{
    public required string Video { get; init; }
    public required string Audio { get; init; }
}

/// <summary>RTSP slice of the runtime snapshot. Populated only when the RTSP server is up (Phase 1b+).</summary>
public sealed record RuntimeRtspInfo
{
    /// <summary>Absolute RTSP URL the server is publishing on. Shape is <c>rtsp://&lt;bindAddress&gt;:&lt;rtsp.port&gt;&lt;mountPoint&gt;</c>; the port is now operator-configurable (<see cref="Source.RtspConfig.Port"/>, default 8554).</summary>
    public required string Url { get; init; }

    /// <summary>Current count of connected RTSP clients. Drives the "viewers" badge in the UI.</summary>
    public required int Clients { get; init; }
}

/// <summary>Hardware-detection slice of the runtime snapshot.</summary>
public sealed record RuntimeHardwareInfo
{
    public required HardwareDetectionStateValue Detection { get; init; }

    /// <summary>UTC timestamp of the most recent successful detection. Drives the "last refreshed" line in the Hardware tab.</summary>
    public DateTimeOffset? LastDetectionAt { get; init; }
}

/// <summary>Frozen snapshot of the most recent failure. The shape duplicates <see cref="Errors.ErrorResponse"/> minus the trace field because runtime failures aren't always tied to an HTTP request.</summary>
public sealed record RuntimeLastError
{
    /// <summary>Error code from <see cref="Errors.ErrorCodes"/>.</summary>
    public required string Code { get; init; }

    public required string Message { get; init; }
    public required DateTimeOffset OccurredAt { get; init; }

    /// <summary>Pipeline step the failure happened on. Null for non-pipeline errors (e.g. config rejected before <c>starting</c>).</summary>
    public RuntimePipelineStep? PipelineStep { get; init; }
}
