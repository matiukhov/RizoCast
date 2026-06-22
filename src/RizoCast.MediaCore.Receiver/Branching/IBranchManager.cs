using System;
using System.Threading;
using Gst;
using RizoCast.Contracts.Receiver;
using RizoCast.MediaCore.Receiver.Ingest;
using Task = System.Threading.Tasks.Task;

namespace RizoCast.MediaCore.Receiver.Branching;

// `using Task = ...` alias above: `using System.Threading.Tasks` AND `using Gst` together
// surface BOTH `System.Threading.Tasks.Task` and `Gst.Task` (the gstreamer-sharp task
// subsystem wrapper) as `Task`, which is ambiguous. The alias pins the non-generic name to
// the BCL Task we mean every time we type `Task` in this file. Same workaround Source uses
// in its Rtsp namespace files.

/// <summary>
/// Owns the per-stream tee + queue fan-out and startup gates downstream of the RTSP ingest
/// pipeline. Recording branch = <c>RecordingBranch</c> (matroska / mp4-fragmented per
/// <see cref="RecordingConfig.Container"/>); LL-DASH = <c>cmafmux</c> per Representation + managed
/// <c>MpdWriter</c> (ADR-0025).
///
/// <para>
/// <b>Topology (per elementary stream).</b>
/// <code>
/// parser.src → identity (single-segment=true) → tee allow-not-linked=true
///                                                ├──→ queue → RecordingBranch.mux  (if recording.enabled)
///                                                └──→ queue → cmafmux + appsink     (if dash.enabled)
/// </code>
/// <list type="bullet">
///   <item><description><c>identity single-segment=true</c> rebases PTS/DTS to zero per
///     ADR-0003 (Accepted buffers rebased to zero-based PTS/DTS).</description></item>
///   <item><description><c>allow-not-linked=true</c> on the tee lets one branch be disabled
///     in config (ADR-0007 independent-enable) without faulting upstream.</description></item>
///   <item><description>Startup gate: audio buffers are dropped at <c>parser.src</c> until a
///     unified rebase-offset latch is captured. In the DASH-enabled path this happens when
///     <c>cmafmux_video</c> emits its first <c>styp</c> fragment via
///     <see cref="NotifyVideoKeyframeConfirmed"/> (codec-agnostic; see
///     <see href="../../docs/adr/0033-defer-dash-audio-until-video-keyframe.md">ADR-0033</see>).
///     In the DASH-disabled / recording-only path the legacy buffer-flag detection at
///     <c>parser.src</c> still applies: H.264/AV1 wait for a non-delta-unit buffer (first IDR /
///     sequence header) and audio waits on the resulting video latch. Audio-only sessions
///     short-circuit the audio drop predicate via <see cref="NotifyAllPadsAttachedAsync"/>.</description></item>
/// </list>
/// </para>
///
/// <para>
/// <b>Lifecycle.</b> <see cref="BeginSessionAsync"/> resets state and constructs the
/// <c>RecordingBranch</c> (mux + filesink at PLAYING) when recording is enabled.
/// <see cref="AttachStreamAsync"/> (from the <c>pad-added</c> handler) adds the tee + identity +
/// queues, links the recording queue into the mux, and installs the gate probe.
/// <see cref="StartBranchesAsync"/> is a no-op hook (branches reach PLAYING via SyncStateWithParent).
/// <see cref="StopBranchesAsync"/> does atomic EOS-then-NULL teardown so the mux drains and finalises.
/// </para>
/// </summary>
public interface IBranchManager
{
    /// <summary>
    /// Wwwroot-relative path of the active recording file, or <c>null</c> when no recording branch
    /// exists for the current session. Surfaced into <see cref="RecordingBranchStatus.ActivePath"/>.
    /// </summary>
    string? RecordingActivePath { get; }

    /// <summary>
    /// Wwwroot-relative path of the LL-DASH MPD, or <c>null</c> when no DASH branch exists for the
    /// current session. Surfaced into <see cref="DashBranchStatus.ManifestPath"/>.
    /// </summary>
    string? DashManifestPath { get; }

    /// <summary>
    /// Reset per-session state (video-gate latch, attached-streams ledger) and adopt
    /// <paramref name="pipeline"/> as the parent for the elements about to be added in
    /// <see cref="AttachStreamAsync"/>. Called from the ingest pipeline before it begins
    /// transitioning to <c>PLAYING</c>.
    /// </summary>
    Task BeginSessionAsync(Pipeline pipeline, ReceiverConfig config, CancellationToken cancellationToken);

    /// <summary>
    /// Add the tee + identity + placeholder branches downstream of a parser's <c>src</c>
    /// pad. <paramref name="parserSrc"/> is the static <c>src</c> pad of the
    /// <c>h264parse</c>/<c>av1parse</c>/<c>opusparse</c>/<c>aacparse</c> element the ingest
    /// pipeline created in response to <c>pad-added</c>.
    /// </summary>
    Task AttachStreamAsync(string media, string encodingName, Pad parserSrc, CancellationToken cancellationToken);

    /// <summary>
    /// Called by the ingest pipeline once <c>rtspsrc</c> has emitted <c>no-more-pads</c>
    /// and the final <see cref="MediaFactsSnapshot"/> is built. Lets the branch manager
    /// finalise per-session state:
    /// <list type="bullet">
    ///   <item><description>Widen the audio drop predicate for audio-only sessions (no
    ///     video pad ever attached → audio probes would drop forever) so the next audio
    ///     buffer captures the rebase offset itself and passes.</description></item>
    ///   <item><description>Refine the LL-DASH Representation descriptors with the
    ///     resolved <paramref name="facts"/> (width/height/sample rate/channel count) so
    ///     the MPD advertises real values rather than the AttachStream-time placeholders.
    ///     Must happen before <see cref="Dash.MpdWriter"/> emits its first manifest —
    ///     that emission is gated on every Representation's init segment being written,
    ///     and the video init segment lands strictly after no-more-pads.</description></item>
    /// </list>
    /// </summary>
    /// <param name="facts">Final snapshot of resolved RTSP track facts. Per-pad fields
    /// (encoding-name, clock-rate, channel-count) are always populated; width/height fill
    /// in once the first IDR / sequence header is parsed and may still be <see langword="null"/>
    /// at this call.</param>
    Task NotifyAllPadsAttachedAsync(MediaFactsSnapshot facts, CancellationToken cancellationToken);

    /// <summary>
    /// Called the first time a video Representation's <c>cmafmux</c> emits a <c>styp</c>-prefixed
    /// sample (true keyframe accepted, first CMAF fragment on the wire). Releases the audio drop
    /// predicate so audio begins flowing into downstream muxers (ADR-0033 — fixes audio-leads-video
    /// drift on AV1+Opus from buffer-flag keyframe detection).
    /// <para>
    /// A pure boolean, no PTS payload — muxers self-anchor (<c>cmafmux start-time-selection=first</c>,
    /// <c>matroskamux offset-to-zero=true</c>, <c>mp4mux</c> edit list), avoiding the race the prior
    /// PTS-value latch suffered. Idempotent (latch via <c>Interlocked.CompareExchange</c>).
    /// </para>
    /// </summary>
    void NotifyVideoKeyframeConfirmed();

    /// <summary>
    /// Fires when the DASH-enabled video stream attached but no first keyframe was confirmed by
    /// <see cref="NotifyVideoKeyframeConfirmed"/> within the per-session budget (30 s — covers
    /// software AV1 cold start). Carries <see cref="RizoCast.Contracts.Errors.ErrorCodes.BranchStartupTimeout"/>
    /// via the reused <see cref="IngestFault"/>; the bridge records it on
    /// <see cref="ReceiverRuntimeStatus.LastError"/> and drives <c>Running → Failed</c> so the WS-driven
    /// WebClient reacts. Covers failure modes not caught by <see cref="IRtspIngestPipeline.Faulted"/>
    /// (encoder hang, only-non-keyframe production, RTSP-flowing-but-no-keyframe; ADR-0033 §Consequences).
    /// <para>
    /// At most once per session. Listener runs on a background task; handlers must be cheap or marshal
    /// off-thread. <see cref="StopBranchesAsync"/> cancels the timeout task, so a graceful stop in the
    /// window is safe.
    /// </para>
    /// </summary>
    event EventHandler<IngestFault>? Faulted;

    /// <summary>
    /// Bring the recording + LL-DASH branches to <c>PLAYING</c> atomically (ADR-0007). No-op today —
    /// branches attach eagerly in <see cref="AttachStreamAsync"/> (recording mux at PLAYING after
    /// <see cref="BeginSessionAsync"/>; queues catch up via <c>SyncStateWithParent</c>). Kept as an
    /// explicit "verify branches" hook for the orchestrator.
    /// </summary>
    Task StartBranchesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Atomic EOS-then-NULL finalisation for recording + LL-DASH. Sends EOS into each per-stream
    /// queue.src so matroskamux/mp4mux drains and writes its trailer before the pipeline goes
    /// <c>NULL</c>. EOS-drain bounded at 5 s; on timeout the file is recoverable up to the last
    /// completed cluster (matroska) or moof (mp4-fragmented).
    /// </summary>
    Task StopBranchesAsync(CancellationToken cancellationToken);
}
