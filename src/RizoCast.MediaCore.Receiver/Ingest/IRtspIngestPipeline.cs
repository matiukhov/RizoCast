using System;
using System.Threading;
using System.Threading.Tasks;
using RizoCast.Contracts.Receiver;

namespace RizoCast.MediaCore.Receiver.Ingest;

/// <summary>
/// Shared <c>rtspsrc</c> ingest pipeline owner. One GStreamer pipeline per Receiver session;
/// pulls from the RTSP URL built from <c>SourceLinkConfig</c> host/port (scheme from secure-mode,
/// ADR-0055), resolves per-stream depay+parse on <c>pad-added</c>, and publishes the derived
/// <see cref="MediaFactsSnapshot"/> via <see cref="MediaFactsResolved"/> once <c>no-more-pads</c> fires.
///
/// <para>
/// <b>Invariants (§Architectural invariants).</b>
/// <list type="bullet">
///   <item><description>Single <c>rtspsrc</c> per Receiver — recording + LL-DASH fan out via
///     <see cref="Branching.IBranchManager"/>'s tee+queue; no second RTSP session.</description></item>
///   <item><description>Media facts come only from RTSP <c>DESCRIBE</c>/<c>SETUP</c>/<c>PLAY</c>
///     + actual RTP caps. Source API is NEVER a media-facts source (ADR-0003).</description></item>
///   <item><description>Fail-fast: bus error / <c>GstRTSPSrcTimeout</c> / unexpected EOS surface
///     through <see cref="Faulted"/> → runtime <c>failed</c>. No silent reconnect loops.</description></item>
/// </list>
/// </para>
/// </summary>
public interface IRtspIngestPipeline
{
    /// <summary>Lifecycle state. Read by the runtime orchestrator and debug endpoints.</summary>
    IngestState State { get; }

    /// <summary>Media facts from the live RTSP session. <c>null</c> until <see cref="MediaFactsResolved"/> has fired for the current session; cleared on <see cref="StopAsync"/>.</summary>
    MediaFactsSnapshot? CurrentFacts { get; }

    /// <summary>Last fault that flipped the state to <see cref="IngestState.Faulted"/>. Cleared when <see cref="StartAsync"/> begins a new session.</summary>
    IngestFault? LastFault { get; }

    /// <summary>
    /// Build the pipeline and bring it to <c>PLAYING</c>. Returns when <c>rtspsrc</c> reports
    /// <c>no-more-pads</c> (all pads linked + <see cref="MediaFactsResolved"/> fired), or throws on
    /// a startup-phase fault. Calling while <see cref="IngestState.Running"/> returns immediately;
    /// while <see cref="IngestState.Starting"/>/<see cref="IngestState.Stopping"/> throws
    /// <see cref="InvalidOperationException"/>.
    /// </summary>
    /// <param name="mountPath">The <c>/devices/&lt;name&gt;</c> mount resolved per-start from Source by
    /// device name (ADR-0044). The URL is built from <c>SourceLinkConfig</c> host/port + this mount.</param>
    /// <param name="credentials">RTSP credentials resolved live from Source's <c>GET /api/config</c>
    /// server-side at start (control plane, ADR-0044/0071) — never persisted on the Receiver, never
    /// browser-exposed. <see cref="RizoCast.Contracts.Source.CredentialsMode.Basic"/> forwards
    /// <c>user-id</c>/<c>user-pw</c> to <c>rtspsrc</c> via element properties (not the URL);
    /// <see cref="RizoCast.Contracts.Source.CredentialsMode.Anonymous"/> skips the handshake.</param>
    Task StartAsync(string mountPath, RizoCast.Contracts.Source.RtspCredentials credentials, CancellationToken cancellationToken = default);

    /// <summary>
    /// Bring the pipeline to <c>NULL</c> and dispose native handles. Returns when the bus
    /// worker has stopped and the pipeline has reached <c>NULL</c> state. Safe to call from
    /// any state; a no-op when already <see cref="IngestState.Idle"/>.
    /// </summary>
    Task StopAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Fires once per session after <c>no-more-pads</c> + all pads linked. Raised on the bus
    /// worker thread (NOT the caller's); handlers must be cheap or marshal off-thread.
    /// </summary>
    event EventHandler<MediaFactsSnapshot>? MediaFactsResolved;

    /// <summary>
    /// Fires on the first session-fatal fault. State flips to <see cref="IngestState.Faulted"/>
    /// before the event; <see cref="LastFault"/> carries the same payload for pull-based readers.
    /// </summary>
    event EventHandler<IngestFault>? Faulted;
}

/// <summary>
/// Lifecycle state of the RTSP ingest pipeline. The outer Receiver runtime state machine maps
/// these onto its own <see cref="ReceiverRuntimeStateValue"/>.
/// </summary>
public enum IngestState
{
    /// <summary>Pipeline not yet built (or torn down). Default after construction and after <see cref="IRtspIngestPipeline.StopAsync"/>.</summary>
    Idle,

    /// <summary>Pipeline created, transitioning <c>NULL → READY → PAUSED → PLAYING</c>. Pads being negotiated.</summary>
    Starting,

    /// <summary>Pipeline in <c>PLAYING</c>; <c>no-more-pads</c> has fired and <see cref="IRtspIngestPipeline.CurrentFacts"/> is populated.</summary>
    Running,

    /// <summary><see cref="IRtspIngestPipeline.StopAsync"/> in flight.</summary>
    Stopping,

    /// <summary>Session-fatal fault observed; pipeline left in <c>NULL</c>. Operator-triggered restart required.</summary>
    Faulted,
}

/// <summary>
/// Frozen description of a session-fatal fault. Source of error codes is
/// <see cref="RizoCast.Contracts.Errors.ErrorCodes"/> (Phase 2 Receiver slice).
/// </summary>
public sealed record IngestFault
{
    /// <summary>Stable error code (snake_case). See <see href="../../../docs/error-catalog.md">error-catalog.md §Receiver</see>.</summary>
    public required string Code { get; init; }

    /// <summary>Operator-readable description; includes the offending GStreamer element name and the upstream debug string when available.</summary>
    public required string Message { get; init; }

    /// <summary>UTC moment the fault was observed.</summary>
    public required DateTimeOffset OccurredAt { get; init; }
}
