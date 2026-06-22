using System;
using System.Text.Json.Serialization;

namespace RizoCast.Contracts.Receiver;

/// <summary>
/// Snapshot returned by <c>GET /api/runtime/status</c> (Receiver) and broadcast over the
/// runtime-status WebSocket. State semantics + step ordering in
/// <see href="../../../docs/runtime-states.md">runtime-states.md §Receiver</see>. Mirrors Source's
/// <see cref="Runtime.RuntimeStatus"/> but with Receiver-specific pipeline steps
/// (<see cref="ReceiverPipelineStep"/>), media-facts derived from RTSP, and per-branch sub-statuses
/// for recording + LL-DASH. <see cref="SourceLink"/> surfaces the Receiver's view of Source
/// reachability — distinct from the actual RTSP ingest state.
/// </summary>
public sealed record ReceiverRuntimeStatus
{
    public required ReceiverRuntimeStateValue State { get; init; }

    /// <summary>UTC timestamp the current state was entered. Drives the "running for N seconds" badge in the WebClient header.</summary>
    public required DateTimeOffset Since { get; init; }

    /// <summary>Current pipeline step inside <c>starting</c>/<c>stopping</c>. Null while in steady states (<c>idle</c>/<c>running</c>/<c>failed</c>).</summary>
    public required ReceiverPipelineStep? PipelineStep { get; init; }

    /// <summary>Populated when state is <c>failed</c> or as a sticky breadcrumb after a transient error. Cleared on entering <c>idle</c>.</summary>
    public required ReceiverLastError? LastError { get; init; }

    /// <summary>
    /// Media facts derived from RTSP <c>DESCRIBE</c>/<c>SETUP</c>/<c>PLAY</c> + actual RTP
    /// caps (per CLAUDE.md §Control vs media plane invariant). <c>null</c> while RTSP
    /// ingest has not yet resolved pads — i.e. before
    /// <see cref="ReceiverPipelineStep.DeriveMediaFacts"/> completes.
    /// </summary>
    public required MediaFactsSnapshot? MediaFacts { get; init; }

    public required RecordingBranchStatus Recording { get; init; }

    public required DashBranchStatus Dash { get; init; }

    public required SourceLinkStatus SourceLink { get; init; }
}

/// <summary>Top-level Receiver runtime states. Same five-state machine as Source.</summary>
public enum ReceiverRuntimeStateValue
{
    [JsonStringEnumMemberName("idle")] Idle,
    [JsonStringEnumMemberName("starting")] Starting,
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("stopping")] Stopping,
    [JsonStringEnumMemberName("failed")] Failed,
}

/// <summary>
/// Ordered pipeline steps inside the Receiver's <c>starting</c>/<c>stopping</c> states; member
/// order is the canonical sequence so a switch reads top-to-bottom.
/// </summary>
public enum ReceiverPipelineStep
{
    [JsonStringEnumMemberName("validate-config")] ValidateConfig,
    [JsonStringEnumMemberName("connect-source")] ConnectSource,
    [JsonStringEnumMemberName("start-source-runtime")] StartSourceRuntime,
    [JsonStringEnumMemberName("rtsp-discover")] RtspDiscover,
    [JsonStringEnumMemberName("derive-media-facts")] DeriveMediaFacts,
    [JsonStringEnumMemberName("start-branches")] StartBranches,
    [JsonStringEnumMemberName("verify-branches")] VerifyBranches,
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("stop-branches")] StopBranches,
    [JsonStringEnumMemberName("teardown-rtsp")] TeardownRtsp,
}

/// <summary>
/// Frozen snapshot of the most recent failure on the Receiver. Shape parallels
/// <see cref="Runtime.RuntimeLastError"/> (Source slice) — duplicated rather than reused
/// so the Receiver's pipeline-step enum cleanly references its own steps.
/// </summary>
public sealed record ReceiverLastError
{
    /// <summary>Error code from <see cref="Errors.ErrorCodes"/>.</summary>
    public required string Code { get; init; }

    public required string Message { get; init; }

    public required DateTimeOffset OccurredAt { get; init; }

    /// <summary>Pipeline step the failure happened on. Null for non-pipeline errors (e.g. config rejected before <c>starting</c>).</summary>
    public required ReceiverPipelineStep? PipelineStep { get; init; }
}

/// <summary>
/// Media-plane facts derived from the live RTSP session — codec/payload/clock/size for
/// each track. Per ADR-0003 + CLAUDE.md §Control vs media plane these MUST come from
/// RTSP <c>DESCRIBE</c>/<c>SETUP</c>/<c>PLAY</c> responses + actual RTP caps; the Source
/// HTTP API is NOT a sanctioned source for media facts even when reachable.
/// </summary>
public sealed record MediaFactsSnapshot
{
    /// <summary>Video pad facts. <c>null</c> if the RTSP session resolved no video pad (audio-only configurations are possible per the layout enum but not yet wired in Phase 2).</summary>
    public required VideoMediaFacts? Video { get; init; }

    /// <summary>One entry per resolved audio pad. Empty array if no audio pad resolved.</summary>
    public required AudioMediaFacts[] Audio { get; init; }
}

/// <summary>Video track facts. <see cref="EncodingName"/> values come from RTP caps (<c>"H264"</c> / <c>"AV1"</c>); width/height become non-null after the first complete IDR (H.264) or sequence header (AV1) is parsed.</summary>
public sealed record VideoMediaFacts
{
    public required string EncodingName { get; init; }

    public required int PayloadType { get; init; }

    /// <summary>RTP clock rate (Hz). Always 90000 for H.264/AV1.</summary>
    public required int ClockRate { get; init; }

    /// <summary>Resolved frame width, or <c>null</c> while the first IDR / sequence header has not yet been parsed.</summary>
    public required int? Width { get; init; }

    /// <summary>Resolved frame height. Same null-ness rule as <see cref="Width"/>.</summary>
    public required int? Height { get; init; }
}

/// <summary>Audio track facts. <see cref="EncodingName"/> values: <c>"OPUS"</c> / <c>"MPEG4-GENERIC"</c> (AAC carried over RTP via MP4G mode — never <c>"MP4A-LATM"</c> in our stack).</summary>
public sealed record AudioMediaFacts
{
    public required string EncodingName { get; init; }

    public required int PayloadType { get; init; }

    /// <summary>RTP clock rate (Hz). Equals the audio sample rate (48000 for our Opus + AAC outputs).</summary>
    public required int ClockRate { get; init; }

    /// <summary>
    /// Channel count of the elementary audio stream, derived EXCLUSIVELY from RTSP-side facts
    /// (CLAUDE.md §Control vs media plane): MPEG4-GENERIC from SDP <c>fmtp config=</c> hex
    /// (AudioSpecificConfig channelConfiguration, ISO/IEC 14496-3 §1.6.2.1); Opus from SDP
    /// <c>encoding-params</c> (RFC 7587 §6.1); RTP caps <c>encoding-params</c>/<c>channels</c> as
    /// last resort. <see langword="null"/> = SDP carried no count and no fallback succeeded; the
    /// receiver refines it later via <c>notify::caps</c> on <c>aacparse.src</c>/<c>opusparse.src</c>.
    /// Consumers must treat null as "unknown — refine in progress", NOT a magic stereo default (the
    /// prior <c>= 2</c> fallback misadvertised every multichannel source).
    /// </summary>
    public required int? ChannelCount { get; init; }

    /// <summary>SDP <c>fmtp config=</c> hex string for AAC streams (carries the audio specific config / AudioSpecificConfig). <c>null</c> for Opus and any non-AAC payload.</summary>
    public required string? AacConfig { get; init; }
}

/// <summary>Recording branch sub-status. <see cref="ActivePath"/> is the in-progress file under <c>wwwroot/&lt;Root&gt;/</c>; populated only while branch <see cref="ReceiverBranchStateValue.Running"/>.</summary>
public sealed record RecordingBranchStatus
{
    /// <summary>Whether the branch is enabled in config. Independent from <see cref="State"/> — a disabled branch is always <see cref="ReceiverBranchStateValue.Idle"/>.</summary>
    public required bool Enabled { get; init; }

    public required ReceiverBranchStateValue State { get; init; }

    /// <summary>Absolute or wwwroot-relative path of the currently-open recording file. <c>null</c> when idle/failed.</summary>
    public required string? ActivePath { get; init; }

    /// <summary>UTC timestamp the recording branch entered its current state. Drives the "recording for N seconds" UI element when running.</summary>
    public required DateTimeOffset? Since { get; init; }
}

/// <summary>LL-DASH branch sub-status. <see cref="ManifestPath"/> is the static URL path under <c>wwwroot/</c> (e.g. <c>"dash/manifest.mpd"</c>); populated only while branch <see cref="ReceiverBranchStateValue.Running"/>.</summary>
public sealed record DashBranchStatus
{
    public required bool Enabled { get; init; }

    public required ReceiverBranchStateValue State { get; init; }

    /// <summary>Wwwroot-relative MPD path. <c>null</c> when idle/failed.</summary>
    public required string? ManifestPath { get; init; }

    /// <summary>UTC timestamp of the most recently emitted CMAF segment. Drives the "live" / "stale" indicator in the WebClient.</summary>
    public required DateTimeOffset? LastSegmentAt { get; init; }
}

/// <summary>Per-branch state. Branches gate together synchronously (ADR-0007); transitions driven by the outer runtime state machine.</summary>
public enum ReceiverBranchStateValue
{
    [JsonStringEnumMemberName("idle")] Idle,
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("failed")] Failed,
}

/// <summary>
/// Status of the Receiver's view of the Source's HTTP control surface. Updated by
/// <c>SourceApiProxyClient</c> on every call — <see cref="Reachable"/> flips false on
/// the first failed call, true on the next successful call. Decoupled from RTSP ingest
/// (which has its own failure paths in <see cref="MediaFactsSnapshot"/>); a Source can be
/// HTTP-reachable while its RTSP server is down and vice versa.
/// </summary>
public sealed record SourceLinkStatus
{
    /// <summary>True if the most recent call to Source's <c>/api/*</c> succeeded.</summary>
    public required bool Reachable { get; init; }

    /// <summary>UTC timestamp of the most recent successful call. <c>null</c> if never reached.</summary>
    public required DateTimeOffset? LastReachableAt { get; init; }

    /// <summary>Effective HTTP[S] base URL the Receiver is targeting — the BUILT URL from <see cref="SourceLinkConfig.BuildApiBaseUrl"/> (scheme from secure-mode, ADR-0055). Surfaces the real http/https endpoint in the UI so operators see what the Receiver actually points at without round-tripping through config.</summary>
    public required string ApiBaseUrl { get; init; }
}
