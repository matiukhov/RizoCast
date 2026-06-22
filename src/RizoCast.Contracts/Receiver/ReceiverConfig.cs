using System.Globalization;
using System.Text.Json.Serialization;
using RizoCast.Contracts.Source;

namespace RizoCast.Contracts.Receiver;

/// <summary>
/// Top-level persisted configuration for <c>Receiver.Host</c>. Mirrors the on-disk
/// <c>receiver.config.json</c> shape introduced in Phase 2 (see
/// <see href="../../../docs/contracts.md">contracts.md §Receiver</see>).
///
/// <para>
/// Reuses the shared Source-slice records <see cref="ListenerConfig"/>,
/// <see cref="AuthConfig"/>, and <see cref="RtspCredentials"/> so the cross-process
/// terminology stays uniform — operator-visible field names in the Source-side and
/// Receiver-side configs match wherever the semantic is identical (HTTP listener,
/// anonymous/basic auth toggle, RTSP credential block).
/// </para>
///
/// <para>
/// No save-time validation per
/// <see href="../../../docs/adr/0010-no-config-validation-trust-operator.md">ADR-0010</see>;
/// out-of-range or placeholder values persist successfully. Runtime preflight at
/// <c>runtime/start</c> is responsible for surfacing
/// <see cref="Errors.ErrorCodes.SourceUnreachable"/>/<see cref="Errors.ErrorCodes.NoUsableBranch"/>/etc.
/// </para>
/// </summary>
public sealed record ReceiverConfig
{
    public required ListenerConfig Listener { get; init; }

    public required AuthConfig Auth { get; init; }

    /// <summary>
    /// TLS configuration for this host's HTTP/WS surface. <c>null</c> ⇒ plaintext HTTP/WS
    /// (default, Phase 2 behaviour); non-null ⇒ HTTPS-only + WSS with the operator-provisioned
    /// cert. Reuses the shared Source-slice <see cref="TlsConfig"/> record (the Receiver has no
    /// RTSP <i>server</i>, so the cert covers Kestrel only). See
    /// <see href="../../../docs/adr/0037-tls-for-http-ws-rtsp-surfaces.md">ADR-0037</see>
    /// (TLS decoupled from auth; certs operator-provisioned; boot-only; fail-fast).
    /// </summary>
    public required TlsConfig? Tls { get; init; }

    /// <summary>Source-side link — structured host/port + credentials. Scheme of the built API/RTSP URLs derives from <see cref="Tls"/> (secure-mode), ADR-0055.</summary>
    public required SourceLinkConfig Source { get; init; }

    /// <summary>Local recording branch options. Enable flag is independent from <see cref="Dash"/>; at least one must be enabled before <c>runtime/start</c> succeeds.</summary>
    public required RecordingConfig Recording { get; init; }

    /// <summary>LL-DASH (cmafmux + managed MpdWriter, see ADR-0025) branch options. Symmetric to <see cref="Recording"/>.</summary>
    public required DashConfig Dash { get; init; }
}

/// <summary>
/// Source-side link descriptor. The Receiver consumes Source via two distinct surfaces:
/// (a) control plane over HTTP[S] for typed config/status/proxy calls, and (b) media plane
/// over RTSP[S] for the actual A/V stream. Per CLAUDE.md §Architectural invariants, media
/// facts (codec/channel count/payload type) MUST be derived from RTSP DESCRIBE/SETUP/PLAY
/// responses — the HTTP surface is forbidden as a media-facts source. The credentials apply
/// to the RTSP connection only; the HTTP surface is anonymous per Phase 2 auth invariant.
///
/// <para>
/// <b>Host/port — NOT full URLs (<see href="../../../docs/adr/0055-unified-secure-mode-receiver-toggle-and-sourcelink-redesign.md">ADR-0055</see>).</b>
/// The link is stored as structured <see cref="Host"/> + <see cref="ApiPort"/> /
/// <see cref="RtspPort"/>; the <i>scheme</i> is deliberately absent
/// from config. Effective URLs are BUILT at runtime by <see cref="BuildApiBaseUrl"/> /
/// <see cref="BuildRtspUrl"/> with the scheme derived from the host's unified secure-mode flag
/// (<see cref="ReceiverConfig.Tls"/> <c>!= null</c>): on ⇒ <c>https</c>/<c>rtsps</c>, off ⇒
/// <c>http</c>/<c>rtsp</c>. This replaces the prior hand-typed full-URL fields whose scheme the
/// operator had to flip manually when Source went TLS — the exact <c>source_unreachable</c>
/// failure ADR-0055 eliminates. No silent scheme negotiation: a secure-mode/Source-scheme
/// mismatch surfaces loudly as <see cref="Errors.ErrorCodes.SourceUnreachable"/> /
/// <see cref="Errors.ErrorCodes.RtspConnectFailed"/> (fail-fast, ADR-0037).
/// </para>
/// </summary>
public sealed record SourceLinkConfig
{
    /// <summary>Source host / bind address (e.g. <c>127.0.0.1</c>). Scheme is NOT here — derived from secure-mode (<see cref="ReceiverConfig.Tls"/> <c>!= null</c>), ADR-0055.</summary>
    public required string Host { get; init; }

    /// <summary>Source HTTP/HTTPS API port. Default <c>5444</c> (Source listener default).</summary>
    public required int ApiPort { get; init; }

    /// <summary>Source RTSP/RTSPS port. Default <c>8554</c>.</summary>
    public required int RtspPort { get; init; }

    /// <summary>RTSP credential block for the built RTSP URL. Phase 2 only exercises <see cref="CredentialsMode.Anonymous"/>; <see cref="CredentialsMode.Basic"/> surfaces <see cref="Errors.ErrorCodes.AuthNotSupported"/> at preflight (mirrors Source-side behavior).</summary>
    public required RtspCredentials Credentials { get; init; }

    /// <summary>
    /// Effective Source API base URL. Scheme = <c>https</c> iff <paramref name="secure"/>
    /// (secure-mode on, i.e. <see cref="ReceiverConfig.Tls"/> <c>!= null</c>); else <c>http</c>.
    /// ADR-0055.
    /// </summary>
    public string BuildApiBaseUrl(bool secure)
        => $"{(secure ? "https" : "http")}://{Host}:{ApiPort.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Effective Source RTSP URL for an explicit mount path resolved per-start from Source by device
    /// name (ADR-0044) — the mount is NOT stored in config. Scheme = <c>rtsps</c> iff
    /// <paramref name="secure"/>; else <c>rtsp</c>. Mount normalized to a leading slash.
    /// </summary>
    public string BuildRtspUrl(bool secure, string mountPath)
    {
        var mp = mountPath.StartsWith('/') ? mountPath : "/" + mountPath;
        return $"{(secure ? "rtsps" : "rtsp")}://{Host}:{RtspPort.ToString(CultureInfo.InvariantCulture)}{mp}";
    }
}

/// <summary>
/// Recording branch options. <c>matroska</c> (<see cref="RecordingContainer.Matroska"/>) is
/// the default container because its variable-cluster format is crash-resilient without a
/// finalize step (kernel-flushed prefix replays cleanly); <c>mp4-fragmented</c> is offered
/// for downstream Adobe-ecosystem tooling that requires ISOBMFF — see phase-2-plan §OQ4.
/// Files are written under <c>wwwroot/&lt;Root&gt;/recording-&lt;UTC&gt;.&lt;ext&gt;</c>; the
/// extension follows the container.
/// </summary>
public sealed record RecordingConfig
{
    /// <summary>When <c>true</c>, the recording branch participates in <c>runtime/start</c>. Independent from <see cref="DashConfig.Enabled"/>; at least one of the two must be true.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Relative path under <c>wwwroot/</c> where finalized recordings land (e.g. <c>"recordings"</c>). Existence is verified at preflight (<see cref="Errors.ErrorCodes.RecordingRootMissing"/>).</summary>
    public required string Root { get; init; }

    /// <summary>Container picker. <see cref="RecordingContainer.Matroska"/> default per phase-2-plan §OQ4.</summary>
    public required RecordingContainer Container { get; init; }
}

/// <summary>
/// LL-DASH branch options. The packager is <c>cmafmux</c> (gst-plugins-rs Rust muxer)
/// per Representation + a managed <c>MpdWriter</c> in <c>RizoCast.MediaCore.Receiver.Dash</c> —
/// see ADR-0025. <c>dashsink2</c> was rejected during phase-2-plan §OQ2.
/// </summary>
public sealed record DashConfig
{
    /// <summary>When <c>true</c>, the LL-DASH branch participates in <c>runtime/start</c>. Symmetric to <see cref="RecordingConfig.Enabled"/>.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Relative path under <c>wwwroot/</c> where MPD + segments are served from (e.g. <c>"dash"</c>). Existence verified at preflight (<see cref="Errors.ErrorCodes.DashRootMissing"/>).</summary>
    public required string Root { get; init; }

    /// <summary>
    /// Target CMAF segment duration in milliseconds. <c>1600</c> default per
    /// <see href="../../../docs/adr/0029-ll-dash-setpoint-tuning.md">ADR-0029</see>
    /// (2026-05-26 sample-grid alignment revision — supersedes the original 2000 default
    /// from phase-2-plan §OQ1/§OQ2 and the interim 1000 setpoint from the 2026-05-23
    /// tuning). The integer-millisecond field shape stays compatible (1.6 s = 1600 ms is
    /// representable without changing the schema).
    /// <para>
    /// 1.6 s was chosen so that AAC LC at 48 kHz fits a whole number of 1024-sample
    /// frames per fragment (75 frames × 1024 / 48000 = 1.6 s exactly) AND common video
    /// fps options fit whole video frames per fragment (5 / 10 / 12.5 / 15 / 20 / 25 /
    /// 30 / 50 / 60 fps all produce integer frame counts at 1.6 s). The prior 1.0 s
    /// default produced a monotonically growing accounting drift in the dash-rep-drift
    /// (7510) detector because audio fragments rounded up to ~1.00267 s (47 AAC frames)
    /// while video fragments stayed at exactly 1.0 s.
    /// </para>
    /// <para>
    /// Operators may set values other than 1600 — ADR-0010 trust-the-operator — but
    /// non-aligning combinations of <c>(SegmentDurationMs, encoder.audio.sampleRate,
    /// capture.video.format.frameRate)</c> resurrect the accounting drift. The
    /// SourceAdminClient Settings page surfaces an attention badge on the audio/video
    /// controls when the operator picks a non-aligning value at the default 1.6 s. See
    /// ADR-0029 validation matrix.
    /// </para>
    /// </summary>
    public required int SegmentDurationMs { get; init; }

    /// <summary>
    /// LL-DASH live-edge target latency in milliseconds — drives the MPD's
    /// <c>suggestedPresentationDelay</c> + <c>ServiceDescription/Latency.target</c>, which dash.js
    /// (WebClient) now follows directly (single source of truth — the client no longer hardcodes it).
    /// Default <c>3200</c> (3.2 s) — two segments (2× <c>SegmentDurationMs</c> = 3.2 s) of live-edge
    /// margin, robust across local-encode and the multi-source / passthrough sources operators run in
    /// practice. RAISE it further (e.g. 3500–4000) for very high-jitter passthrough where chunk-mode=2
    /// monolithic segment delivery needs more buffer margin. Must exceed the keyframe-aligned segment
    /// duration (= camera GOP in passthrough) or dash.js rebuffers. ADR-0010 trust-the-operator.
    /// </summary>
    public int LiveDelayMs { get; init; } = 3200;

    /// <summary>
    /// <c>cmafmux</c> chunk-mode (<c>GstFMP4MuxChunkMode</c> enum, verified via
    /// <c>gst-inspect</c> on bundled isobmff 0.16.0-alpha): <c>0</c>=none, <c>1</c>=duration
    /// (sub-fragment chunks streamed live = true-LL), <c>2</c>=keyframe (one monolithic
    /// video moof per segment, served whole after finalize).
    /// <para>
    /// <b>Default <c>1</c> (flipped from <c>2</c> 2026-06-18, ADR-0062 amends 0025/0029).</b>
    /// Mode=2 starves the dash.js buffer at every segment boundary → on <b>H.264</b>
    /// (the first-run default codec) a visible per-segment video freeze out-of-box;
    /// mode=1 streams chunks live and plays smooth. Hardware AV1 masked the defect
    /// (both modes smooth). <b>Caveat:</b> passthrough IP-camera was not retested — if a
    /// passthrough deployment regresses, set this to <c>2</c> for that Receiver (ADR-0010
    /// trust-the-operator). Field-less existing configs inherit this default → also fixed.
    /// </para>
    /// </summary>
    public int ChunkMode { get; init; } = 1;

    /// <summary>How many seconds of segments to keep available in the MPD timeline. Older segments are pruned by <c>MpdWriter</c> + filesystem cleanup. <c>86400</c> (24 h) default per <see cref="RizoCast.Receiver.Config.ReceiverConfigDefaults"/> — operator request 2026-05-19 after the original 30 s proved too short for typical viewing sessions. Also feeds <c>minimumUpdatePeriod</c> in the MPD (2026-05-20 revision: MPD body is stable after AST latch, so a long MUP eliminates redundant manifest refetches — was 380 GET/session at PT2S, now 1).</summary>
    public required int TimeShiftBufferDepthSeconds { get; init; }
}

/// <summary>
/// Recording container picker. Closed enum: silent substitution between matroska and
/// fragmented MP4 is forbidden (different downstream tooling, different crash-recovery
/// stories — see phase-2-plan §OQ4).
/// </summary>
public enum RecordingContainer
{
    /// <summary>Matroska / MKV via <c>matroskamux streamable=true</c>. Crash-resilient without finalize. AV1 (<c>V_AV1</c>) + Opus (<c>A_OPUS</c>) first-class. Default.</summary>
    [JsonStringEnumMemberName("matroska")]
    Matroska,

    /// <summary>Fragmented MP4 via <c>mp4mux fragment-mode=first-moov-then-finalise</c>. Universal downstream tooling support; needs <c>mp4recover</c> on truncated files.</summary>
    [JsonStringEnumMemberName("mp4-fragmented")]
    Mp4Fragmented,
}
