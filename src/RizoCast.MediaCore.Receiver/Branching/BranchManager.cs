using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Gst;
using Gst.App;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Receiver;
using RizoCast.MediaCore.Receiver.Dash;
using RizoCast.MediaCore.Receiver.Ingest;
using RizoCast.MediaCore.Receiver.Recording;
using Task = System.Threading.Tasks.Task;
using TaskCompletionSource = System.Threading.Tasks.TaskCompletionSource;
using TaskCreationOptions = System.Threading.Tasks.TaskCreationOptions;

namespace RizoCast.MediaCore.Receiver.Branching;

// Type aliases bind the unqualified `Task` / `TaskCompletionSource` names to the BCL
// types — `using Gst` would otherwise surface `Gst.Task` and the C# resolver would refuse
// the unqualified name as ambiguous. Generic forms (`Task<T>`, `TaskCompletionSource<T>`)
// resolve through the namespace import; only the non-generic names need the alias.

/// <summary>
/// Per-session tee fan-out + startup-gate owner downstream of <c>RtspIngestPipeline</c>.
/// Builds <c>identity → tee → [queue → RecordingBranch, queue → DashBranch]</c> per
/// elementary stream and coordinates branch lifecycle (start, EOS-then-NULL stop).
///
/// <para>
/// <b>Startup gate (ADR-0033).</b> The parser.src probe atomically drops pre-keyframe video AND
/// captures the rebase latch on the first keyframe, so cmafmux's first input is always the keyframe
/// with rebased PTS = 0 (a cmafmux-confirmation-latch variant regressed by starving appsink with raw
/// non-zero PTS). Codec-specific detection:
/// <list type="bullet">
///   <item><description><b>Video (H.264/AV1).</b> One-shot BUFFER probe on <c>parser.src</c>: drop
///     until <c>!HasFlags(BufferFlags.DeltaUnit)</c> (h264parse marks IDR). AV1 TODO content-based OBU
///     parsing — <c>av1parse</c> may flag a sequence-header-only TU as non-delta-unit, opening the
///     gate early, so AV1+DASH currently shows audio-leads-video drift; H.264 unaffected. Also gated
///     on <see cref="_allPadsKnown"/>: hold the first keyframe until <c>rtspsrc</c> emits no-more-pads
///     so <c>matroskamux</c>'s <c>start_file</c> sees every audio track — else late audio pads land
///     ~10–50 ms after the keyframe, producing <c>Invalid track number 0</c> + bogus TrackUID tags in
///     the MKV. On pass: CAS-capture <see cref="_rebaseOffsetNs"/> from <c>buf.Pts</c>, remove probe.</description></item>
///   <item><description><b>Audio.</b> One-shot probe drops while <see cref="_rebaseOffsetNs"/> &lt; 0
///     (video probe captures the latch in mixed sessions; in audio-only sessions
///     <see cref="NotifyAllPadsAttachedAsync"/> widens the predicate so the next audio buffer
///     self-captures).</description></item>
/// </list>
/// All drop probes are one-shot (remove themselves on first pass).
/// </para>
///
/// <para>
/// <b>PTS rebase.</b> <see cref="InstallPtsRebaseProbe"/> on each <c>identity.src</c> subtracts
/// <see cref="_rebaseOffsetNs"/> from PTS/DTS. The parser.src gate guarantees the latch is captured
/// before any buffer reaches identity.src, so muxers see a zero-anchored timeline (matroskamux
/// <c>start_time=0</c> without <c>offset-to-zero</c>; cmafmux <c>tfdt=0</c>; mp4mux <c>edts</c> correct).
/// </para>
///
/// <para>
/// <b>Keyframe-confirmation timeout.</b> <see cref="KeyframeConfirmationTimeout"/> = 30 s;
/// <see cref="Faulted"/> fires <see cref="ErrorCodes.BranchStartupTimeout"/> if no buffer passes the
/// parser.src gate within budget; the bridge auto-stops the ingest pipeline on a media-plane fault.
/// </para>
/// </summary>
internal sealed class BranchManager : IBranchManager
{
    /// <summary>Event-ID range 7300–7399 reserved for branch-manager diagnostics.</summary>
    private static readonly EventId BranchSessionResetEvent = new(7301, "Branch-session-reset");
    private static readonly EventId BranchAttachedEvent = new(7302, "Branch-attached");
    private static readonly EventId BranchGateOpenedEvent = new(7303, "Branch-gate-opened");
    private static readonly EventId BranchAllPadsSignalEvent = new(7304, "Branch-all-pads");
    private static readonly EventId BranchTeardownEvent = new(7305, "Branch-teardown");
    private static readonly EventId BranchKeyframeTimeoutEvent = new(7306, "Branch-keyframe-timeout");
    private static readonly EventId BranchDashOverrunEvent = new(7307, "Branch-dash-overrun");

    /// <summary>
    /// Budget for the DASH-enabled video stream to confirm its first keyframe after the video pad
    /// attaches. 30 s covers software AV1 cold-start on consumer CPUs (rav1enc ~7 s first-keyframe +
    /// ~5 s rtspsrc handshake + 2× margin) while still failing fast on stuck encoders. Not applicable
    /// to the recording-only path (no analogous gate; ADR-0033 §Consequences).
    /// </summary>
    private static readonly TimeSpan KeyframeConfirmationTimeout = TimeSpan.FromSeconds(30);

    public event EventHandler<IngestFault>? Faulted;

    private readonly ILogger<BranchManager> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IDashSegmentRegistryWriter _dashRegistry;
    private readonly object _gate = new();

    private Pipeline? _pipeline;
    private ReceiverConfig? _config;
    private readonly List<AttachedStream> _attached = new();
    private bool _videoStreamAttached;
    private bool _allPadsKnown;
    /// <summary>
    /// LL-DASH backpressure telemetry. Each LL-DASH queue (<c>q_dash_*</c>, <c>leaky=2</c>) emits the
    /// GstQueue <c>overrun</c> signal when full = dropping the oldest buffer. The signal can fire
    /// per-buffer on a streaming thread, so logging is rate-limited to 1 Hz:
    /// <see cref="_dashOverrunsSinceLog"/> accumulates and <see cref="_dashOverrunLastLogTick"/> gates
    /// the next emit. Both touched only via Interlocked — no lock.
    /// </summary>
    private long _dashOverrunsSinceLog;
    private long _dashOverrunLastLogTick = long.MinValue;
    /// <summary>
    /// Per-session CTS that gates the keyframe-confirmation timeout task.
    /// <list type="bullet">
    ///   <item><description>Created in <see cref="AttachStreamAsync"/> when the video
    ///     stream attaches and DASH is enabled.</description></item>
    ///   <item><description>Cancelled by <see cref="NotifyVideoKeyframeConfirmed"/> on
    ///     successful CAS, suppressing the timeout fire.</description></item>
    ///   <item><description>Cancelled + disposed in <see cref="StopBranchesAsync"/> so
    ///     a graceful stop in-flight cannot raise a spurious fault.</description></item>
    /// </list>
    /// </summary>
    private CancellationTokenSource? _keyframeTimeoutCts;
    /// <summary>
    /// Session-wide PTS rebase offset in GST nanoseconds. Sentinel <c>-1L</c> = closed (no keyframe
    /// yet). Set atomically via <c>Interlocked.CompareExchange</c> from the parser.src video gate when
    /// the first keyframe passes. Used by:
    /// <list type="bullet">
    ///   <item><description>The audio drop probe at parser.src: drops audio while
    ///     latch &lt; 0.</description></item>
    ///   <item><description><see cref="InstallPtsRebaseProbe"/> at identity.src:
    ///     subtracts the offset from buffer PTS/DTS so downstream muxers
    ///     (matroskamux, cmafmux, mp4mux) see a buffer timeline starting at 0.</description></item>
    ///   <item><description><see cref="ArmKeyframeConfirmationTimeout"/>: the
    ///     timeout fault fires if the latch stays at <c>-1</c> for 30 s after a
    ///     video pad attaches (encoder-hang detection).</description></item>
    /// </list>
    /// </summary>
    private long _rebaseOffsetNs = -1L;

    // Recording branch built in BeginSessionAsync when Recording.Enabled (else null); fresh per
    // session, torn down in StopBranchesAsync (EOS-then-NULL).
    private RecordingBranch? _recordingBranch;
    // LL-DASH branch (cmafmux per Representation + managed MpdWriter); same lifecycle as recording.
    private DashBranch? _dashBranch;

    public BranchManager(ILogger<BranchManager> logger, ILoggerFactory loggerFactory, IDashSegmentRegistryWriter dashRegistry)
    {
        _logger = logger;
        _loggerFactory = loggerFactory;
        _dashRegistry = dashRegistry;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Derives the wwwroot-relative path from the branch's absolute <c>FilePath</c> +
    /// <see cref="RecordingConfig.Root"/>, so the WebClient can hand it straight to Kestrel's static
    /// handler (<c>/recordings/...</c>).
    /// </remarks>
    public string? RecordingActivePath
    {
        get
        {
            RecordingBranch? branch;
            ReceiverConfig? config;
            lock (_gate)
            {
                branch = _recordingBranch;
                config = _config;
            }
            if (branch is null || config is null) return null;
            return $"{config.Recording.Root}/{Path.GetFileName(branch.FilePath)}";
        }
    }

    /// <inheritdoc />
    public string? DashManifestPath
    {
        get
        {
            DashBranch? branch;
            lock (_gate)
            {
                branch = _dashBranch;
            }
            return branch?.ManifestRelativePath;
        }
    }

    public Task BeginSessionAsync(Pipeline pipeline, ReceiverConfig config, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(config);

        lock (_gate)
        {
            _pipeline = pipeline;
            _config = config;
            _attached.Clear();
            _videoStreamAttached = false;
            _allPadsKnown = false;
            _recordingBranch = null;
            _dashBranch = null;
            // Reset the rebase latch — else a second session inherits the first run's offset and
            // double-rebases (subtracting a stale absolute timestamp from fresh-SDP buffers).
            Interlocked.Exchange(ref _rebaseOffsetNs, -1L);

            // Cancel any leftover keyframe-timeout task from a prior session (defensive — Stop should
            // already have cancelled, but back-to-back BeginSession without Stop is possible).
            _keyframeTimeoutCts?.Cancel();
            _keyframeTimeoutCts?.Dispose();
            _keyframeTimeoutCts = null;
        }

        // Build the recording branch up-front when enabled — the mux + filesink must be at PLAYING
        // before the first per-stream queue arrives or the stream's front edge is lost. Build also
        // does the path resolution + disk-space pre-check (RecordingRootMissing / RecordingDiskFull).
        if (config.Recording.Enabled)
        {
            var branchLogger = _loggerFactory.CreateLogger<RecordingBranch>();
            var branch = RecordingBranch.Build(branchLogger, pipeline, config);
            lock (_gate)
            {
                _recordingBranch = branch;
            }
        }

        // Build the LL-DASH branch when enabled. Unlike recording, no muxer yet — DashBranch lazily
        // creates a cmafmux+appsink per Representation in AttachStream. Build resolves
        // wwwroot/<dash.root>/ + constructs the MpdWriter holding per-Rep timeline state. The
        // onVideoKeyframeConfirmed callback is passed but no longer invoked (parser.src gate owns the
        // latch now — see NotifyVideoKeyframeConfirmed).
        if (config.Dash.Enabled)
        {
            var dashLogger = _loggerFactory.CreateLogger<DashBranch>();
            var dashBranch = DashBranch.Build(dashLogger, _loggerFactory, pipeline, config, _dashRegistry, NotifyVideoKeyframeConfirmed);
            lock (_gate)
            {
                _dashBranch = dashBranch;
            }
        }

        _logger.Log(LogLevel.Information, BranchSessionResetEvent,
            exception: null,
            state: (config.Recording.Enabled, config.Dash.Enabled),
            formatter: (s, _) => $"branch-session-reset · recording.enabled={s.Item1} dash.enabled={s.Item2}");

        return Task.CompletedTask;
    }

    public Task AttachStreamAsync(string media, string encodingName, Pad parserSrc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parserSrc);

        Pipeline? pipeline;
        lock (_gate)
        {
            pipeline = _pipeline;
            if (pipeline is null)
            {
                throw new InvalidOperationException(
                    "BranchManager.AttachStreamAsync called before BeginSessionAsync — ingest ordering bug.");
            }
            if (string.Equals(media, "video", StringComparison.Ordinal))
            {
                _videoStreamAttached = true;
            }
        }

        // Build the per-stream topology documented on IBranchManager:
        //   parser.src → identity (single-segment=true) → tee allow-not-linked=true
        //                ├──→ qRec → RecordingBranch.mux (if recording.enabled, else fakesink)
        //                └──→ qDash → cmafmux+appsink     (if dash.enabled, else fakesink)
        //
        // identity single-segment=true coalesces upstream segments into one non-flushing segment
        // (ADR-0003). Branches build conditionally on their enable flags (ADR-0007); a disabled branch
        // still gets a queue + fakesink so the tee src is never left dangling (back-pressuring upstream)
        // even though allow-not-linked=true tolerates an unlinked pad.
        var recordingEnabled = _config?.Recording.Enabled ?? false;
        var dashEnabled = _config?.Dash.Enabled ?? false;
        var streamLabel = $"{media}_{encodingName.ToLowerInvariant()}_{_attached.Count}";

        var identity = ElementFactory.Make("identity", $"identity_{streamLabel}")
            ?? throw new InvalidOperationException("ElementFactory.Make('identity') returned null — gst-plugins-base missing.");
        identity.Prop("single-segment", true);
        // sync=false: muxers don't need clock-sync at this boundary (timestamps drive downstream).
        // identity's default is already false; explicit set guards against a future default flip.
        identity.Prop("sync", false);

        var tee = ElementFactory.Make("tee", $"tee_{streamLabel}")
            ?? throw new InvalidOperationException("ElementFactory.Make('tee') returned null.");
        // allow-not-linked=true: a branch can be disabled (ADR-0007), so tee must not error on a
        // missing/unlinked src pad. gst-level safety net alongside the explicit fakesinks below.
        tee.Prop("allow-not-linked", true);

        // Recording queue: time-only 10 s window, leaky=0 (BLOCK, NOT drop) because recording MUST NOT
        // drop buffers (CLAUDE.md §Startup gates — overflow → fail-fast). Created regardless of enable
        // (paired with a fakesink when disabled).
        var qRec = ElementFactory.Make("queue", $"q_rec_{streamLabel}")
            ?? throw new InvalidOperationException("ElementFactory.Make('queue') returned null.");
        qRec.Prop("max-size-buffers", (uint)0);
        qRec.Prop("max-size-bytes", (uint)0);
        qRec.Prop("max-size-time", 10_000_000_000UL);   // 10 s — nanosecond units.
        qRec.Prop("leaky", 0);
        // fakeRec only when recording disabled — when enabled the qRec.src is linked
        // directly into the mux's request sink by RecordingBranch.AttachStream below.
        Element? fakeRec = null;
        if (!recordingEnabled)
        {
            fakeRec = ElementFactory.Make("fakesink", $"fake_rec_{streamLabel}")
                ?? throw new InvalidOperationException("ElementFactory.Make('fakesink') returned null.");
            fakeRec.Prop("sync", false);
            fakeRec.Prop("async", false);
        }

        // LL-DASH queue: 600-buffer cap, 3 s time cap, leaky=2 (drop OLDEST) — LL-DASH may drop oldest
        // live buffers under pressure (CLAUDE.md §Startup gates). Built regardless of enable
        // (fakesink-terminated when disabled).
        var qDash = ElementFactory.Make("queue", $"q_dash_{streamLabel}")
            ?? throw new InvalidOperationException("ElementFactory.Make('queue') returned null.");
        qDash.Prop("max-size-buffers", (uint)600);
        qDash.Prop("max-size-bytes", (uint)0);
        qDash.Prop("max-size-time", 3_000_000_000UL);   // 3 s.
        qDash.Prop("leaky", 2);
        if (dashEnabled)
        {
            // Surface LL-DASH backpressure. The GstQueue "overrun" signal fires at a max level; with
            // leaky=2 that's when it drops the oldest buffer. No typed Gst.Queue wrapper in the in-repo
            // fork (ADR-0022), so connect generically via AddSignalHandler; handler rate-limits to 1 Hz.
            qDash.AddSignalHandler("overrun", new EventHandler((_, _) => OnDashQueueOverrun(streamLabel)));
        }
        // fakeDash only when dash disabled — when enabled the qDash.src is linked into
        // cmafmux.sink by DashBranch.AttachStream below.
        Element? fakeDash = null;
        if (!dashEnabled)
        {
            fakeDash = ElementFactory.Make("fakesink", $"fake_dash_{streamLabel}")
                ?? throw new InvalidOperationException("ElementFactory.Make('fakesink') returned null.");
            fakeDash.Prop("sync", false);
            fakeDash.Prop("async", false);
        }

        // Install the startup gate BEFORE adding/linking so the first observed buffer hits the probe
        // (probes are sticky across state changes, so a detached pad is safe). The video gate uses the
        // buffer-flag keyframe predicate (ADR-0033); audio uses the unified rebase-latch predicate.
        InstallStartupGate(parserSrc, media, encodingName, dashEnabled);
        // NOTE: AAC ASC trim is DASH-only (DashBranch.InstallAacAscTrimProbe before cmafmux). Recording
        // paths keep the original ASC bytes: Matroska/ISOBMFF tolerate the SBR backwards-compat sync
        // extension, Chrome MSE doesn't. Trimming on parser.src would needlessly alter the recording.

        // Add elements to the pipeline. Combinations:
        //   - recording disabled + dash disabled : identity, tee, qRec, fakeRec, qDash, fakeDash
        //   - recording disabled + dash enabled  : identity, tee, qRec, fakeRec, qDash
        //   - recording enabled  + dash disabled : identity, tee, qRec, qDash, fakeDash
        //   - recording enabled  + dash enabled  : identity, tee, qRec, qDash
        var elementsToAdd = new List<Element> { identity, tee, qRec };
        if (fakeRec is not null) elementsToAdd.Add(fakeRec);
        elementsToAdd.Add(qDash);
        if (fakeDash is not null) elementsToAdd.Add(fakeDash);
        pipeline.Add(elementsToAdd.ToArray());

        // Per-stream PTS rebase probe on identity.src. The parser.src gate captures the latch
        // atomically on the first keyframe, so by the time any buffer reaches identity.src the offset
        // is set (no race). matroskamux writes start_time=0 without offset-to-zero; cmafmux/mp4mux too.
        var identitySrc = identity.GetStaticPad("src")
            ?? throw new InvalidOperationException($"identity_{streamLabel} has no 'src' pad.");
        InstallPtsRebaseProbe(identitySrc, streamLabel);

        // Static link chain: identity.src → tee.sink, then tee request pads → queues →
        // (fakesink | real branch). The request pads are created on demand by tee from
        // its "src_%u" template — gst handles the naming.
        if (!identity.Link(tee))
        {
            throw new InvalidOperationException($"Link failed: identity_{streamLabel} → tee_{streamLabel}.");
        }
        LinkTeeToBranch(tee, qRec, $"rec_{streamLabel}");
        if (recordingEnabled)
        {
            var qRecSrc = qRec.GetStaticPad("src")
                ?? throw new InvalidOperationException($"q_rec_{streamLabel} has no 'src' pad.");
            // RecordingBranch was built in BeginSessionAsync; AttachStream requests a mux
            // request pad and links qRec.src into it.
            RecordingBranch? rec;
            lock (_gate) rec = _recordingBranch;
            if (rec is null)
            {
                throw new InvalidOperationException(
                    "Recording.Enabled=true but _recordingBranch is null — BeginSessionAsync ordering bug.");
            }
            rec.AttachStream(media, encodingName, qRecSrc);
        }
        else
        {
            if (!qRec.Link(fakeRec!))
            {
                throw new InvalidOperationException($"Link failed: q_rec_{streamLabel} → fake_rec.");
            }
        }
        LinkTeeToBranch(tee, qDash, $"dash_{streamLabel}");
        if (dashEnabled)
        {
            var qDashSrc = qDash.GetStaticPad("src")
                ?? throw new InvalidOperationException($"q_dash_{streamLabel} has no 'src' pad.");
            DashBranch? dash;
            lock (_gate) dash = _dashBranch;
            if (dash is null)
            {
                throw new InvalidOperationException(
                    "Dash.Enabled=true but _dashBranch is null — BeginSessionAsync ordering bug.");
            }
            // Can't pass MediaFactsSnapshot here — rtspsrc hasn't emitted no-more-pads, so the snapshot
            // is incomplete. The descriptor's optional fields are null and refined later in
            // NotifyAllPadsAttachedAsync via ApplyMediaFacts, before any MPD emission.
            dash.AttachStream(media, encodingName, qDashSrc);
        }
        else
        {
            if (!qDash.Link(fakeDash!))
            {
                throw new InvalidOperationException($"Link failed: q_dash_{streamLabel} → fake_dash.");
            }
        }

        // Finally link the upstream dynamic pad (parser.src) into the static chain. The
        // gate probe is already armed — buffers arriving on parserSrc are dropped until
        // the gate opens.
        var identitySink = identity.GetStaticPad("sink")
            ?? throw new InvalidOperationException($"identity_{streamLabel} has no 'sink' pad.");
        var linkResult = parserSrc.Link(identitySink);
        if (linkResult != PadLinkReturn.Ok)
        {
            throw new InvalidOperationException(
                $"Link failed: parser.src → identity_{streamLabel}.sink · result={linkResult}");
        }

        // SyncStateWithParent each new element to catch up to the pipeline's state (PLAYING by now).
        // Recording mux/filesink and dash cmafmux/appsink were already sync'd by their branches; only
        // identity/tee + queues + fakesinks need it here.
        var elementsToSync = new List<Element> { identity, tee, qRec };
        if (fakeRec is not null) elementsToSync.Add(fakeRec);
        elementsToSync.Add(qDash);
        if (fakeDash is not null) elementsToSync.Add(fakeDash);
        foreach (var el in elementsToSync)
        {
            if (!el.SyncStateWithParent())
            {
                throw new InvalidOperationException($"SyncStateWithParent failed: {el.Name}");
            }
        }

        lock (_gate)
        {
            _attached.Add(new AttachedStream(media, encodingName, streamLabel));
        }

        // Arm the keyframe-confirmation timeout on each video pad attach (fires Faulted with
        // BranchStartupTimeout if no buffer passes the parser.src gate in 30 s — encoder-hang
        // detection). Cancelled on first keyframe pass / graceful stop / audio-only fallback.
        if (string.Equals(media, "video", StringComparison.Ordinal))
        {
            ArmKeyframeConfirmationTimeout();
        }

        _logger.Log(LogLevel.Information, BranchAttachedEvent,
            exception: null,
            state: (media, encodingName, streamLabel),
            formatter: (s, _) => $"branch-attached · media={s.Item1} encoding={s.Item2} label={s.Item3}");

        return Task.CompletedTask;
    }

    public Task NotifyAllPadsAttachedAsync(MediaFactsSnapshot facts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(facts);

        bool hadVideo;
        DashBranch? dash;
        lock (_gate)
        {
            _allPadsKnown = true;
            hadVideo = _videoStreamAttached;
            dash = _dashBranch;
        }

        // Refine DASH Representation descriptors BEFORE the video init segment is produced (which
        // flips MpdWriter's all-inits-ready latch → first MPD emission). dash null on audio-only /
        // pure-recording — skip silently.
        dash?.ApplyMediaFacts(facts);

        if (!hadVideo)
        {
            // Audio-only — no video keyframe to wait for. The audio probe's predicate widens via
            // (_allPadsKnown && !_videoStreamAttached) and the first audio buffer self-captures the
            // offset. Timeout was never armed (no video pad), but defensively cancel any stale CTS.
            CancellationTokenSource? cts;
            lock (_gate) cts = _keyframeTimeoutCts;
            cts?.Cancel();
        }

        _logger.Log(LogLevel.Information, BranchAllPadsSignalEvent,
            exception: null,
            state: hadVideo ? "with-video" : "audio-only",
            formatter: (s, _) => hadVideo
                ? $"branch-all-pads · session={s} · audio gate driven by cmafmux video keyframe"
                : $"branch-all-pads · session={s} · audio gate force-released (no video stream)");
        return Task.CompletedTask;
    }

    public Task StartBranchesAsync(CancellationToken cancellationToken)
    {
        // No-op — branches attach eagerly in AttachStreamAsync and reach PLAYING via
        // SyncStateWithParent. Kept as the orchestrator's "verify branches" hook (ADR-0007).
        return Task.CompletedTask;
    }

    public async Task StopBranchesAsync(CancellationToken cancellationToken)
    {
        // Drive both branches through EOS-then-NULL so matroskamux/mp4mux writes its trailer and each
        // cmafmux finalises its CMAF chunks + a final type=static MPD. The pipeline NULL transition is
        // the caller's responsibility (RtspIngestPipeline.TeardownAsync).
        RecordingBranch? rec;
        DashBranch? dash;
        CancellationTokenSource? keyframeCts;
        lock (_gate)
        {
            rec = _recordingBranch;
            dash = _dashBranch;
            _recordingBranch = null;
            _dashBranch = null;
            // Snapshot + clear the keyframe-timeout CTS so a Stop in the wait window
            // cannot raise a spurious Faulted event (operator just asked us to stop).
            keyframeCts = _keyframeTimeoutCts;
            _keyframeTimeoutCts = null;
        }

        keyframeCts?.Cancel();
        keyframeCts?.Dispose();

        // Run both branch stops concurrently — the 5 s EOS-drain budgets are independent
        // and waiting serially would double the total stop latency.
        var stops = new List<Task>(2);
        if (rec is not null) stops.Add(StopBranchSafely(rec, "recording", cancellationToken));
        if (dash is not null) stops.Add(StopBranchSafely(dash, "dash", cancellationToken));
        if (stops.Count > 0)
        {
            await Task.WhenAll(stops).ConfigureAwait(false);
        }

        if (rec is not null) await rec.DisposeAsync().ConfigureAwait(false);
        if (dash is not null) await dash.DisposeAsync().ConfigureAwait(false);

        lock (_gate)
        {
            _attached.Clear();
            _pipeline = null;
            _config = null;
        }
        _logger.Log(LogLevel.Information, BranchTeardownEvent,
            exception: null,
            state: (rec is not null, dash is not null),
            formatter: (s, _) => $"branch-teardown · recording={s.Item1} dash={s.Item2}");
    }

    /// <summary>
    /// Stop one branch and swallow exceptions to a log line — failures during teardown
    /// must not block the symmetric branch's stop or the eventual pipeline-NULL
    /// transition (the file is still recoverable up to the last completed cluster /
    /// fragment / chunk per the per-branch contracts).
    /// </summary>
    private async Task StopBranchSafely(IAsyncDisposable branch, string label, CancellationToken cancellationToken)
    {
        try
        {
            // Dispatch to the typed StopAsync. Both branches implement IAsyncDisposable
            // and their own StopAsync; we call StopAsync explicitly first (it does the
            // EOS-drain), then DisposeAsync (idempotent — guarded by Interlocked).
            switch (branch)
            {
                case RecordingBranch r:
                    await r.StopAsync(cancellationToken).ConfigureAwait(false);
                    break;
                case DashBranch d:
                    await d.StopAsync(cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{Label} branch StopAsync failed during teardown; artefact may need recovery.", label);
        }
    }

    /// <summary>
    /// Install a one-shot BUFFER probe on <paramref name="parserSrc"/> implementing the startup gate
    /// (ADR-0033). Video: drop until first keyframe, atomically capture <see cref="_rebaseOffsetNs"/>,
    /// remove probe. Audio: drop until the latch is captured (by the video probe, or the audio-only
    /// fallback in <see cref="NotifyAllPadsAttachedAsync"/>).
    /// </summary>
    private void InstallStartupGate(Pad parserSrc, string media, string encodingName, bool dashEnabled)
    {
        _ = dashEnabled; // retained for signature symmetry; no DASH-specific behaviour
        var isVideo = string.Equals(media, "video", StringComparison.Ordinal);

        parserSrc.AddProbe(PadProbeType.Buffer, (pad, info) =>
        {
            var buf = info.Buffer;
            if (buf is null)
            {
                return PadProbeReturn.Ok;
            }

            bool pass;
            bool canCapture;
            switch (encodingName)
            {
                case "H264":
                case "AV1":
                    // Video keyframe predicate. h264parse reliably marks IDR with !DeltaUnit. av1parse
                    // may flag a sequence-header-only TU as non-delta-unit, opening the gate before the
                    // real keyframe (TODO content-based OBU parsing); until then AV1+DASH drifts, H.264
                    // is fine.
                    //
                    // The extra `_allPadsKnown` gate fixes multi-audio recording: matroskamux.start_file
                    // writes Tracks on its first input buffer, so the video keyframe reaching it ~10–50 ms
                    // before late audio pads' RequestPadSimple calls produced `Invalid track number 0` +
                    // bogus TrackUIDs. Holding the first keyframe until no-more-pads ensures all tracks
                    // are registered before start_file. One-shot, so only the first keyframe pays the
                    // latency. No effect on cmafmux (one mux per Rep, no shared start_file).
                    bool allPadsKnown;
                    lock (_gate)
                    {
                        allPadsKnown = _allPadsKnown;
                    }
                    pass = !buf.HasFlags(BufferFlags.DeltaUnit) && allPadsKnown;
                    canCapture = true;
                    break;
                case "OPUS":
                case "MULTIOPUS":
                case "MPEG4-GENERIC":
                    // Audio waits for the video latch (captured by the video probe in mixed sessions;
                    // NotifyAllPadsAttachedAsync widens the predicate for audio-only).
                    var captured = Interlocked.Read(ref _rebaseOffsetNs);
                    if (captured >= 0)
                    {
                        // Drop any audio buffer whose PTS is BEFORE the video-keyframe latch. Otherwise
                        // the identity.src rebase probe passes it unchanged (won't subtract a negative
                        // offset) → audio enters cmafmux at audio_pts while video starts at 0, giving a
                        // non-zero audio tfdt; Chrome MSE then sees different audio/video origins and
                        // stalls in kSeeking. Dropping pre-latch audio keeps rebased audio_pts >= 0 so
                        // both reps share tfdt origin = 0.
                        if (buf.Pts != ulong.MaxValue && (long)buf.Pts < captured)
                        {
                            pass = false;
                        }
                        else
                        {
                            pass = true;
                        }
                        canCapture = false;
                    }
                    else
                    {
                        bool audioOnly;
                        lock (_gate)
                        {
                            audioOnly = _allPadsKnown && !_videoStreamAttached;
                        }
                        pass = audioOnly;
                        canCapture = audioOnly;
                    }
                    break;
                default:
                    pass = true;
                    canCapture = false;
                    break;
            }

            if (!pass)
            {
                return PadProbeReturn.Drop;
            }

            // CAS-capture rebase offset — first writer per session wins (race is theoretical; video
            // gate fires first by design in mixed sessions).
            if (canCapture && buf.Pts != ulong.MaxValue)
            {
                var prev = Interlocked.CompareExchange(ref _rebaseOffsetNs, (long)buf.Pts, -1L);
                if (prev == -1L)
                {
                    _logger.Log(LogLevel.Information, BranchGateOpenedEvent,
                        exception: null,
                        state: (encodingName, buf.Pts),
                        formatter: (s, _) => $"rebase-offset-captured · stream={s.Item1} offset={s.Item2}ns ({s.Item2 / 1_000_000.0:F3}ms)");
                }
            }

            // Cancel keyframe-confirmation timeout on first video pass (latch is now set).
            if (isVideo)
            {
                CancellationTokenSource? cts;
                lock (_gate) cts = _keyframeTimeoutCts;
                cts?.Cancel();
            }

            _logger.Log(LogLevel.Information, BranchGateOpenedEvent,
                exception: null,
                state: (isVideo ? "video" : "audio", encodingName),
                formatter: (s, _) => $"branch-gate-opened ({s.Item1}) · encoding={s.Item2}");

            // One-shot — remove probe to make steady-state traffic zero-overhead.
            return PadProbeReturn.Remove;
        });
    }

    /// <summary>
    /// Install a permanent buffer probe on <paramref name="identitySrc"/> that zero-anchors PTS/DTS by
    /// subtracting <see cref="_rebaseOffsetNs"/>. Required because <c>matroskamux</c> writes cluster
    /// timecodes verbatim from PTS (no EBML <c>edts</c>/<c>elst</c>); without rebase the MKV has
    /// <c>start_time</c> &gt; 0. cmafmux/mp4mux also benefit from zero-anchored input.
    /// <para>
    /// Also SYNTHESIZES a missing DTS (<c>= rebased PTS</c>) for video buffers with <c>DTS=NONE</c>:
    /// constrained-baseline H.264 has no B-frames, so h264parse emits DTS=NONE, which both cmafmux
    /// ("Require DTS for video streams") and matroskamux reject. The fill must live here (pre-tee,
    /// writable buffer) to reach every branch — a post-tee fill on a shared buffer doesn't persist.
    /// </para>
    /// <para>Permanent probe; steady-state cost ≈ 2 compares + 2 subtracts per buffer.</para>
    /// </summary>
    private void InstallPtsRebaseProbe(Pad identitySrc, string streamLabel)
    {
        var firstBufferSeen = 0;

        identitySrc.AddProbe(PadProbeType.Buffer, (pad, info) =>
        {
            var buf = info.Buffer;
            if (buf is null)
            {
                return PadProbeReturn.Ok;
            }

            var captured = Interlocked.Read(ref _rebaseOffsetNs);
            if (captured < 0)
            {
                // Latch not yet captured — unreachable in practice (both gates ensure it's set before
                // any buffer reaches here). Defensive pass-through.
                return PadProbeReturn.Ok;
            }
            var offsetNs = (ulong)captured;

            var ptsBefore = buf.Pts;
            if (ptsBefore != ulong.MaxValue && ptsBefore >= offsetNs)
            {
                buf.Pts = ptsBefore - offsetNs;
            }

            // DTS: (a) present → rebase by the same offset as PTS; (b) absent (CLOCK_TIME_NONE) →
            // SYNTHESIZE DTS = rebased PTS. Constrained-baseline H.264 (no B-frames) has no reordering,
            // so h264parse emits DTS=NONE, which cmafmux ("Require DTS for video streams") and
            // matroskamux ("Invalid buffer timestamp") both reject, killing device-mount ingest.
            // DTS=PTS is exact for a non-reordered stream. Must be pre-tee (writable buffer) to persist.
            var dtsBefore = buf.Dts;
            if (dtsBefore != ulong.MaxValue && dtsBefore >= offsetNs)
            {
                buf.Dts = dtsBefore - offsetNs;
            }
            else if (dtsBefore == ulong.MaxValue && ptsBefore != ulong.MaxValue)
            {
                // buf.Pts already holds the rebased value (set above), so DTS tracks it.
                buf.Dts = buf.Pts;
            }

            // First-rebased-buffer diagnostic — confirms the rebase chain works end-to-end.
            if (Interlocked.CompareExchange(ref firstBufferSeen, 1, 0) == 0)
            {
                var ptsAfter = buf.Pts;
                _logger.Log(LogLevel.Information, BranchGateOpenedEvent,
                    exception: null,
                    state: (streamLabel, offsetNs, ptsBefore, ptsAfter),
                    formatter: (s, _) =>
                        $"rebase-probe-fired · stream={s.Item1} offset={s.Item2}ns ptsBefore={s.Item3}ns ptsAfter={s.Item4}ns " +
                        $"({(s.Item3 == ulong.MaxValue ? "none" : (s.Item3 / 1_000_000.0).ToString("F3") + "ms")} → " +
                        $"{(s.Item4 == ulong.MaxValue ? "none" : (s.Item4 / 1_000_000.0).ToString("F3") + "ms")})");
            }

            return PadProbeReturn.Ok;
        });
    }

    /// <summary>
    /// Background timeout task for the keyframe wait (budget: <see cref="KeyframeConfirmationTimeout"/>;
    /// failure semantics: <see cref="Faulted"/>). One per session — caller guarantees a single call
    /// per session (from <see cref="AttachStreamAsync"/> on video-pad attach).
    /// </summary>
    private void ArmKeyframeConfirmationTimeout()
    {
        var cts = new CancellationTokenSource();
        lock (_gate)
        {
            // Defensive: dispose any pre-existing CTS first so a contract-breaking double-arm doesn't
            // leak a Task.Delay timer.
            _keyframeTimeoutCts?.Cancel();
            _keyframeTimeoutCts?.Dispose();
            _keyframeTimeoutCts = cts;
        }

        var budget = KeyframeConfirmationTimeout;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(budget, cts.Token).ConfigureAwait(false);
                // Delay completed uncancelled = timeout. Verify the latch is still closed (suppress if
                // InstallStartupGate captured it in the race between Delay-completion and here).
                if (Interlocked.Read(ref _rebaseOffsetNs) >= 0)
                {
                    return;
                }

                var fault = new IngestFault
                {
                    Code = ErrorCodes.BranchStartupTimeout,
                    Message =
                        $"DASH video stream attached but cmafmux did not confirm a keyframe within {budget.TotalSeconds:F0}s. " +
                        "Likely causes: Source encoder hung / crashed, encoder producing only non-key frames, " +
                        "or sub-realtime software AV1 cold-start exceeding the budget. Operator action: " +
                        "stop runtime, inspect Source-side logs (data/logs/logs-*.log + rtsp/runtime-rtsp-*.log), " +
                        "verify hardware encoder selection in Source config.",
                    OccurredAt = DateTimeOffset.UtcNow,
                };

                _logger.Log(LogLevel.Warning, BranchKeyframeTimeoutEvent,
                    exception: null,
                    state: budget.TotalSeconds,
                    formatter: (s, _) => $"keyframe-timeout · budget={s:F0}s · raising Faulted with code={ErrorCodes.BranchStartupTimeout}");

                Faulted?.Invoke(this, fault);
            }
            catch (OperationCanceledException)
            {
                // NotifyVideoKeyframeConfirmed or StopBranchesAsync cancelled us — normal path.
            }
            catch (Exception ex)
            {
                // Surface an unexpected timeout-task exception as a warning; don't raise Faulted (the
                // timeout condition wasn't actually observed).
                _logger.LogWarning(ex, "keyframe-timeout-task · unexpected exception (not raising Faulted)");
            }
        }, CancellationToken.None);
    }

    /// <inheritdoc />
    /// <remarks>
    /// No-op: the parser.src gate captures the latch atomically on the first video keyframe, so an
    /// external confirmation signal is no longer required. <see cref="DashBranch"/> still receives the
    /// callback delegate on construction but never invokes it.
    /// </remarks>
    public void NotifyVideoKeyframeConfirmed()
    {
        // No-op — see remarks. Kept idempotent so any leftover caller does no harm.
    }

    /// <summary>
    /// Request a tee src_%u pad and link it to <paramref name="branchEntry"/>'s static sink. Duplicated
    /// from Source's <c>CapturePipelineHost.LinkTeeToBranch</c> so MediaCore.Receiver doesn't reverse
    /// the project arrow into MediaCore.Source.
    /// </summary>
    private static void LinkTeeToBranch(Element tee, Element branchEntry, string label)
    {
        var teePad = tee.RequestPadSimple("src_%u")
            ?? throw new InvalidOperationException($"tee refused src_%u request pad for branch '{label}'.");
        var sinkPad = branchEntry.GetStaticPad("sink")
            ?? throw new InvalidOperationException($"branch entry '{label}' has no static 'sink' pad.");
        var ret = teePad.Link(sinkPad);
        if (ret != PadLinkReturn.Ok)
        {
            throw new InvalidOperationException($"tee → '{label}' link failed: {ret}");
        }
    }

    /// <summary>
    /// GstQueue <c>overrun</c> handler for an LL-DASH branch queue. Records a drop and emits a
    /// rate-limited (1 Hz) Warning so backpressure is visible without flooding (the signal can fire
    /// per-buffer). The first thread past the 1 s window CAS-claims the log slot, resets the count, and
    /// emits; others just increment. Telemetry, not a fault — the runtime stays <c>running</c> (LL-DASH
    /// may drop oldest under pressure, CLAUDE.md §Startup gates).
    /// </summary>
    /// <param name="streamLabel">The elementary-stream label (e.g. <c>video_h264_0</c>) whose <c>q_dash_*</c> queue overran.</param>
    private void OnDashQueueOverrun(string streamLabel)
    {
        Interlocked.Increment(ref _dashOverrunsSinceLog);

        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _dashOverrunLastLogTick);
        if (now - last < 1000) return; // 1 Hz rate-limit.

        // Claim the log slot for this window; loser threads just keep accumulating.
        if (Interlocked.CompareExchange(ref _dashOverrunLastLogTick, now, last) != last) return;

        var dropped = Interlocked.Exchange(ref _dashOverrunsSinceLog, 0);
        _logger.Log(LogLevel.Warning, BranchDashOverrunEvent,
            exception: null,
            state: (streamLabel, dropped),
            formatter: (s, _) =>
                $"dash-segment-dropped · stream={s.Item1} · {s.Item2} LL-DASH queue overrun(s) in last ~1 s — queue full, dropping oldest (leaky=2). Runtime stays running.");
    }

    /// <summary>Per-stream record. Persisted in <see cref="_attached"/> for diagnostics; the actual GStreamer ownership lives in the pipeline.</summary>
    private readonly record struct AttachedStream(string Media, string EncodingName, string Label);
}
