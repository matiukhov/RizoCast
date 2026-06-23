using System;
using System.Collections.Generic;
using System.Threading;
using Gst;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Receiver;
using RizoCast.Contracts.Source; // CredentialsMode — RtspCredentials lives in the Source contract namespace.
using RizoCast.MediaCore.Receiver.Branching;
using Task = System.Threading.Tasks.Task;
using TaskCompletionSource = System.Threading.Tasks.TaskCompletionSource;
using TaskCreationOptions = System.Threading.Tasks.TaskCreationOptions;
using ValueTask = System.Threading.Tasks.ValueTask;

namespace RizoCast.MediaCore.Receiver.Ingest;

// Type aliases — `using Gst` would shadow BCL Task / TaskCompletionSource; aliases pin the
// unqualified names. Generic forms (`Task<T>`, `TaskCompletionSource<T>`) flow through the import.

/// <summary>
/// Single shared <c>rtspsrc</c>-based ingest pipeline owner (Phase 2 W2.2 C1). Mirror of
/// Source's <c>CapturePipelineHost</c> lifecycle shape, inverted role: consumes RTP from the
/// Source via <c>rtsp[s]://…/devices/&lt;name&gt;</c> — scheme from secure-mode
/// (<c>ReceiverConfig.Tls != null</c> ⇒ <c>rtsps</c>), URL from <c>SourceLinkConfig</c> host/port
/// + per-start mount resolved by device name (ADR-0044; ADR-0055; ADR-0037 RTSPS/TLS trust).
///
/// <para>
/// <b>Build outline.</b> One <see cref="Pipeline"/> with <c>rtspsrc name=src</c>. On
/// <c>pad-added</c> per <c>recv_rtp_src_*</c> pad, <see cref="OnRtspsrcPadAdded"/> resolves the
/// encoding via <see cref="MediaFactsDetector"/>, builds the <c>rtpXdepay → Xparse</c> pair,
/// links it, and hands the parser <c>src</c> pad to <see cref="IBranchManager.AttachStreamAsync"/>
/// for tee fan-out + startup-gate install. After <c>no-more-pads</c> the snapshot publishes via
/// <see cref="MediaFactsResolved"/> and <see cref="State"/> moves to <see cref="IngestState.Running"/>.
/// </para>
///
/// <para>
/// <b>Bus worker.</b> A dedicated <see cref="Task"/> polls the bus for Error/Eos/StateChanged/
/// Element messages. <c>rtspsrc</c> posts <c>GstRTSPSrcTimeout</c> as Element; everything else
/// fault-classifies into a Receiver error code (<c>rtsp_connect_failed</c>/<c>rtsp_stream_timeout</c>/
/// <c>rtsp_unexpected_eos</c>). Per ADR-0003 no auto-reconnect; <see cref="Faulted"/> fires once.
/// </para>
/// </summary>
internal sealed class RtspIngestPipeline : IRtspIngestPipeline, IAsyncDisposable
{
    /// <summary>Event-ID range 7200–7299 reserved for Receiver ingest diagnostics.</summary>
    private static readonly EventId IngestStartBeginEvent = new(7201, "Ingest-start-begin");
    private static readonly EventId IngestStartDoneEvent = new(7202, "Ingest-start-done");
    private static readonly EventId IngestStartFailedEvent = new(7203, "Ingest-start-failed");
    private static readonly EventId IngestStopEvent = new(7204, "Ingest-stop");
    private static readonly EventId PadAddedEvent = new(7210, "Ingest-pad-added");
    private static readonly EventId PadIgnoredEvent = new(7211, "Ingest-pad-ignored");
    private static readonly EventId NoMorePadsEvent = new(7212, "Ingest-no-more-pads");
    private static readonly EventId BusErrorEvent = new(7220, "Ingest-bus-error");
    private static readonly EventId BusEosEvent = new(7221, "Ingest-bus-eos");
    private static readonly EventId BusElementEvent = new(7222, "Ingest-bus-element");

    /// <summary>
    /// 15 s budget for <c>rtspsrc</c> to negotiate transport + emit its first pad. Sized for
    /// slow Source hardware boot; short enough that a stuck Source surfaces as a timeout.
    /// </summary>
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 250 ms bus-poll window — sized so a quiet pipeline still notices cancellation sub-second.
    /// Same value as Source's <c>LevelsCollector</c>.
    /// </summary>
    private const ulong BusPollNs = 250UL * 1_000_000UL;

    /// <summary>
    /// Stop-teardown budget. Accommodates <see cref="Branching.BranchManager.StopBranchesAsync"/>
    /// (5 s EOS drain, branches concurrent) + bus-worker join + pipeline NULL transition.
    /// </summary>
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// rtspsrc <c>tcp-timeout</c> (µs) lowered just before NULL in <see cref="TeardownAsync"/>
    /// (ADR-0047). The startup 15 s value (for slow encoder cold-start) would otherwise block a
    /// dead-connection TEARDOWN wait for ~15 s ("UI doesn't stop"); 1 s is ample for a live
    /// localhost TEARDOWN round-trip and caps the dead-source hang.
    /// </summary>
    private const ulong TeardownTcpTimeoutUs = 1_000_000UL;

    private readonly IReceiverConfigReader _config;
    private readonly IBranchManager _branchManager;
    private readonly ILogger<RtspIngestPipeline> _logger;
    private readonly object _gate = new();

    // Serialises the body of OnRtspsrcPadAdded across rtspsrc's per-stream streaming threads.
    // rtspsrc spawns ONE streaming thread per RTP session and emits pad-added concurrently;
    // without serialisation the handler races on shared non-thread-safe state — BranchManager's
    // `_attached.Count` label index, DashBranch's `_audioIndex` request-pad counter, and most
    // fatally `pipeline.Add(...)`: on a label collision `gst_bin_add` silently returns FALSE
    // (the gstreamer-sharp wrapper discards it), leaving a queue orphaned outside the pipeline
    // → later `Link(mux.audio_1)` throws WrongHierarchy. Cheap fix (2-3 attaches/session,
    // gate held ~10-15 ms while buffers stall harmlessly at the jitterbuffer).
    private readonly object _padAddedGate = new();

    // Volatile state — set inside _gate, read both inside and outside (status surface).
    private Pipeline? _pipeline;
    private Element? _rtspsrc;
    private CancellationTokenSource? _busCts;
    private Task? _busWorker;
    private MediaFactsDetector? _detector;
    private TaskCompletionSource<MediaFactsSnapshot>? _noMorePadsTcs;

    private IngestState _state = IngestState.Idle;
    private MediaFactsSnapshot? _facts;
    private IngestFault? _lastFault;

    /// <summary>
    /// Pinned managed delegates for the <c>rtspsrc</c> pad-added/no-more-pads signals — stable
    /// reference for dump inspection and clean detach across StopAsync/StartAsync re-entry
    /// (recreated each StartAsync since the rtspsrc element is also recreated).
    /// </summary>
    private PadAddedHandler? _padAddedHandler;
    private EventHandler? _noMorePadsHandler;

    public RtspIngestPipeline(
        IReceiverConfigReader config,
        IBranchManager branchManager,
        ILogger<RtspIngestPipeline> logger)
    {
        _config = config;
        _branchManager = branchManager;
        _logger = logger;
    }

    public IngestState State { get { lock (_gate) return _state; } }

    public MediaFactsSnapshot? CurrentFacts { get { lock (_gate) return _facts; } }

    public IngestFault? LastFault { get { lock (_gate) return _lastFault; } }

    public event EventHandler<MediaFactsSnapshot>? MediaFactsResolved;

    public event EventHandler<IngestFault>? Faulted;

    public async Task StartAsync(string mountPath, RtspCredentials credentials, CancellationToken cancellationToken = default)
    {
        Pipeline pipeline;
        Element rtspsrc;
        TaskCompletionSource<MediaFactsSnapshot> tcs;

        lock (_gate)
        {
            switch (_state)
            {
                case IngestState.Running:
                    // Idempotent fast-path — caller hit the debug endpoint twice; nothing to do.
                    return;
                case IngestState.Starting:
                case IngestState.Stopping:
                    throw new InvalidOperationException(
                        $"RtspIngestPipeline.StartAsync called while state={_state}; serialise calls or wait for completion.");
                case IngestState.Faulted:
                    // Recovery requires an explicit stop first so the caller acknowledges the
                    // prior failure (matches Source's "failed → idle on stop, not auto-recover").
                    throw new InvalidOperationException(
                        "RtspIngestPipeline is in Faulted state. Call StopAsync first, then StartAsync.");
            }

            _state = IngestState.Starting;
            _facts = null;
            _lastFault = null;
            _detector = new MediaFactsDetector();
            _noMorePadsTcs = new TaskCompletionSource<MediaFactsSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs = _noMorePadsTcs;
        }

        try
        {
            var cfg = _config.Current;
            // Built RTSP URL — scheme derives from secure-mode (Tls != null ⇒ rtsps), ADR-0055.
            _logger.Log(LogLevel.Information, IngestStartBeginEvent,
                exception: null,
                state: cfg.Source.BuildRtspUrl(cfg.Tls != null, mountPath),
                formatter: (s, _) => $"rtsp-ingest-start-begin · url={s}");

            // BranchManager session prep BEFORE rtspsrc construction so its hooks are clean
            // when pad-added starts firing. Pipeline passed so it can add tee/queue/fakesink
            // elements to the same parent as rtspsrc.
            pipeline = new Pipeline("rtsp-ingest");
            await _branchManager.BeginSessionAsync(pipeline, cfg, cancellationToken).ConfigureAwait(false);

            // -------- Build rtspsrc --------
            rtspsrc = ElementFactory.Make("rtspsrc", "src")
                ?? throw new InvalidOperationException("ElementFactory.Make('rtspsrc') returned null — gst-plugins-good missing or rtspsrc not registered.");
            ConfigureRtspsrc(rtspsrc, cfg, mountPath, credentials);
            pipeline.Add(rtspsrc);

            // Wire pad-added BEFORE state change — rtspsrc may emit pads from PAUSED → PLAYING,
            // so subscribing at NULL is the only safe moment.
            _padAddedHandler = OnRtspsrcPadAdded;
            _noMorePadsHandler = OnRtspsrcNoMorePads;
            rtspsrc.PadAdded += _padAddedHandler;
            rtspsrc.NoMorePadsEvent += _noMorePadsHandler;

            // -------- Bus worker --------
            // Runs BEFORE SetState(PLAYING) so it observes the state-change sequence and any
            // early error (e.g. connection refused, posted before PAUSED-async completes).
            _busCts = new CancellationTokenSource();
            _busWorker = Task.Run(() => BusWorkerLoop(pipeline, _busCts.Token));

            // -------- Transition to PLAYING --------
            // Fully qualify Gst.State: this file also declares `IngestState`, which has no
            // Playing/Null members and would shadow the lookup. Same for State.Null in TeardownAsync.
            var setRet = pipeline.SetState(Gst.State.Playing);
            if (setRet == StateChangeReturn.Failure)
            {
                throw new InvalidOperationException("rtspsrc pipeline SetState(Playing) returned Failure — see bus error.");
            }

            // Publish handles only after state-change dispatched so a fault-on-start path
            // doesn't leak a half-published _pipeline. _busWorker already runs off captured handles.
            lock (_gate)
            {
                _pipeline = pipeline;
                _rtspsrc = rtspsrc;
            }

            // Await no-more-pads with timeout. The bus worker also fails this TCS on any
            // session-fatal Error/Eos, so one await covers both happy path and startup faults.
            // Caller cancellation integrates via WaitAsync — teardown happens in the catch below.
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                cts.CancelAfter(StartupTimeout);
                MediaFactsSnapshot snapshot;
                try
                {
                    snapshot = await tcs.Task.WaitAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Linked-token timeout: rtspsrc did not negotiate within StartupTimeout.
                    throw new TimeoutException(
                        $"rtspsrc did not emit no-more-pads within {StartupTimeout.TotalSeconds:F0}s — Source may be unreachable or RTSP server down.");
                }

                lock (_gate)
                {
                    _facts = snapshot;
                    _state = IngestState.Running;
                }

                _logger.Log(LogLevel.Information, IngestStartDoneEvent,
                    exception: null,
                    state: (snapshot.Video?.EncodingName ?? "<none>", snapshot.Audio.Length),
                    formatter: (s, _) => $"rtsp-ingest-start-done · video={s.Item1} audioPads={s.Item2}");

                MediaFactsResolved?.Invoke(this, snapshot);
            }
        }
        catch (Exception ex)
        {
            _logger.Log(LogLevel.Error, IngestStartFailedEvent,
                exception: ex,
                state: 0,
                formatter: (_, _) => "rtsp-ingest-start-failed");

            // Tear down before flipping state. Classify: TimeoutException → rtsp_stream_timeout,
            // else rtsp_connect_failed (PLAYING never reached). Post-PLAYING faults get their
            // own codes from the bus worker.
            var fault = new IngestFault
            {
                Code = ex is TimeoutException ? ErrorCodes.RtspStreamTimeout : ErrorCodes.RtspConnectFailed,
                Message = $"{ex.GetType().Name}: {ex.Message}",
                OccurredAt = DateTimeOffset.UtcNow,
            };

            await TeardownAsync().ConfigureAwait(false);

            lock (_gate)
            {
                _lastFault = fault;
                _state = IngestState.Faulted;
            }
            Faulted?.Invoke(this, fault);
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_state == IngestState.Idle)
            {
                return;
            }
            if (_state == IngestState.Stopping)
            {
                // Concurrent stop — return idempotently. A second StopAsync is expected when a
                // fault arrives mid-stop via the auto-disconnect-on-fault path (ADR-0033);
                // suppressing re-entry keeps the bridge handler clean and the in-flight stop finalises.
                _logger.LogInformation(
                    "rtsp-ingest-stop · re-entered while Stopping; returning idempotently");
                return;
            }
            _state = IngestState.Stopping;
        }

        _logger.Log(LogLevel.Information, IngestStopEvent,
            exception: null,
            state: 0,
            formatter: (_, _) => "rtsp-ingest-stop");

        await TeardownAsync().ConfigureAwait(false);

        lock (_gate)
        {
            _state = IngestState.Idle;
            _facts = null;
        }
    }

    /// <summary>
    /// Configure <c>rtspsrc</c> per <c>phase-2-plan.md §C1</c> plus RTSPS trust
    /// (<c>tls-validation-flags=0</c> on <c>rtsps://</c>, ADR-0037). Location URL built from
    /// <c>SourceLinkConfig</c> host/port; <c>rtsp</c>/<c>rtsps</c> scheme from secure-mode
    /// (<c>cfg.Tls != null</c>, ADR-0055). <paramref name="credentials"/> are resolved live from
    /// Source's <c>GET /api/config</c> server-side per-start (control plane, ADR-0044/0071) — NOT
    /// from Receiver config (no longer stored) — and applied as element properties, never the URL.
    /// </summary>
    private static void ConfigureRtspsrc(Element rtspsrc, ReceiverConfig cfg, string mountPath, RtspCredentials credentials)
    {
        // Secure-mode flag (ADR-0055) drives BOTH the URL scheme and the TLS trust below —
        // one denominator, so scheme and trust can never disagree.
        var secure = cfg.Tls != null;
        rtspsrc.Prop("location", cfg.Source.BuildRtspUrl(secure, mountPath));

        // protocols=0x4 → TCP only (ADR-0019): match Source's TCP-only listener + skip UDP probing.
        rtspsrc.Prop("protocols", 0x4);

        // RTSPS (ADR-0037): accept the server cert unconditionally — certs are self-signed
        // (ADR-0010) over same-host loopback. tls-validation-flags=0 (G_TLS_CERTIFICATE_NO_FLAGS);
        // tighter pinning via tls-database is a documented future option, out of scope for Phase 7.
        if (secure)
        {
            rtspsrc.Prop("tls-validation-flags", 0);
        }

        // latency=200 ms + drop-on-latency caps the jitter buffer so the LL-DASH 2-4 s
        // glass-to-glass gate has packaging budget (default 2000 ms would eat it all).
        rtspsrc.Prop("latency", 200);
        rtspsrc.Prop("drop-on-latency", true);

        rtspsrc.Prop("do-rtcp", true);                  // Needed for GstRTSPSrcTimeout machinery.
        rtspsrc.Prop("do-retransmission", false);       // TCP is reliable; RTX is redundant + adds buffering.
        rtspsrc.Prop("ntp-sync", false);                // Single-host; NTP clock-sync not needed.

        // tcp-timeout=15 s. Source's DESCRIBE blocks until the first encoded buffer flows
        // (SDP derived from real negotiated caps), and software AV1 (`rav1enc`) takes ~7 s to
        // emit its first OBU — a shorter window bailed mid-preroll with rtsp_connect_failed.
        // Aligned with StartupTimeout. Mid-stream Source death is caught separately by
        // GstRTSPSrcTimeout (RTCP). x264enc/avenc_aac still negotiate in <1 s.
        rtspsrc.Prop("tcp-timeout", 15_000_000UL);

        // Basic-auth (ADR-0071): forward operator credentials to the same WWW-Authenticate handshake the
        // Source now requires. The credentials are resolved LIVE from Source's GET /api/config server-side
        // per-start (control plane, ADR-0044/0071) — never persisted on the Receiver, never browser-exposed.
        // Set via element properties (NOT embedded in the location URL) so the password never appears in any
        // pipeline/launch log. Anonymous mode leaves user-id/user-pw at their null default → unauthenticated
        // DESCRIBE, byte-identical to pre-ADR-0071.
        if (credentials.Mode == CredentialsMode.Basic)
        {
            rtspsrc.Prop("user-id", credentials.Username ?? string.Empty);
            rtspsrc.Prop("user-pw", credentials.Password ?? string.Empty);
        }
    }

    /// <summary>
    /// Handle each new <c>recv_rtp_src_*</c> pad rtspsrc creates per RTP session. Runs on
    /// rtspsrc's streaming thread (not the bus worker) — element manipulation there is fine via
    /// <see cref="Element.SyncStateWithParent"/> rather than explicit state requests.
    ///
    /// <para>
    /// <b>Concurrency.</b> rtspsrc fires this on multiple threads concurrently when the SDP has
    /// 2+ streams. The body is serialised on <see cref="_padAddedGate"/> because
    /// <see cref="IBranchManager.AttachStreamAsync"/> and its branches mutate shared
    /// non-thread-safe state.
    /// </para>
    /// </summary>
    private void OnRtspsrcPadAdded(object o, PadAddedArgs args)
    {
        Pipeline? pipeline;
        MediaFactsDetector? detector;
        TaskCompletionSource<MediaFactsSnapshot>? tcs;
        lock (_gate)
        {
            pipeline = _pipeline;
            detector = _detector;
            tcs = _noMorePadsTcs;
        }

        var pad = args.NewPad;
        // Ignore "recv_rtcp_src_*" control pads — depay/parse goes only on RTP data flow.
        if (pad is null || pad.Name is null || !pad.Name.StartsWith("recv_rtp_src_", StringComparison.Ordinal))
        {
            _logger.Log(LogLevel.Debug, PadIgnoredEvent,
                exception: null,
                state: pad?.Name ?? "<null>",
                formatter: (n, _) => $"rtsp-ingest-pad-ignored · name={n}");
            return;
        }

        if (pipeline is null || detector is null || tcs is null)
        {
            // Race: pad-added fired after we already tore down. Treat as benign — the
            // pad will be discarded when rtspsrc's parent transitions to NULL.
            _logger.LogDebug("pad-added fired post-teardown · pad={Name}", pad.Name);
            return;
        }

        // Serialise the body across concurrent rtspsrc streaming threads — see _padAddedGate
        // field XML-doc for the race history. Early-return guards above stay outside the gate
        // so benign non-RTP / post-teardown pad events don't contend.
        lock (_padAddedGate)
        {
            HandlePadAddedLocked(pad, pipeline, detector, tcs);
        }
    }

    /// <summary>
    /// Locked body of <see cref="OnRtspsrcPadAdded"/>. Extracted so the <c>lock</c> region stays
    /// a single statement, making the serialisation invariant impossible to break by accident.
    /// </summary>
    private void HandlePadAddedLocked(
        Pad pad,
        Pipeline pipeline,
        MediaFactsDetector detector,
        TaskCompletionSource<MediaFactsSnapshot> tcs)
    {
        try
        {
            using var caps = pad.CurrentCaps
                ?? throw new MediaFactsUnsupportedException(
                    $"rtspsrc pad '{pad.Name}' has no CurrentCaps — caps negotiation race or unsupported transport.");
            var facts = detector.AddPad(caps);

            _logger.Log(LogLevel.Information, PadAddedEvent,
                exception: null,
                state: (pad.Name, facts.Kind, facts.EncodingName),
                formatter: (s, _) => $"rtsp-ingest-pad-added · pad={s.Item1} kind={s.Item2} encoding={s.Item3}");

            // Build depay+parse per encoding-name: depay strips RTP framing, parse re-frames into
            // muxer-friendly stream-format. No decoder — Phase 2 invariant is no-transcoding.
            var (depay, parse) = facts.EncodingName switch
            {
                "H264" => (ElementFactory.Make("rtph264depay", $"depay_{pad.Name}"),
                           ElementFactory.Make("h264parse", $"parse_{pad.Name}")),
                "AV1"  => (ElementFactory.Make("rtpav1depay", $"depay_{pad.Name}"),
                           ElementFactory.Make("av1parse", $"parse_{pad.Name}")),
                // OPUS and MULTIOPUS (multichannel Opus, ADR-0043) share depay/parse: rtpopusdepay
                // handles both, emitting audio/x-opus with channel count + mapping-family; opusparse passes through.
                "OPUS" or "MULTIOPUS" => (ElementFactory.Make("rtpopusdepay", $"depay_{pad.Name}"),
                           ElementFactory.Make("opusparse", $"parse_{pad.Name}")),
                "MPEG4-GENERIC" => (ElementFactory.Make("rtpmp4gdepay", $"depay_{pad.Name}"),
                                    ElementFactory.Make("aacparse", $"parse_{pad.Name}")),
                _ => throw new MediaFactsUnsupportedException(
                    $"No depay/parse map for encoding-name={facts.EncodingName}"),
            };
            if (depay is null)
            {
                throw new InvalidOperationException(
                    $"ElementFactory.Make returned null for rtp{facts.EncodingName.ToLowerInvariant()}depay — plugin missing.");
            }
            if (parse is null)
            {
                throw new InvalidOperationException(
                    $"ElementFactory.Make returned null for parser of {facts.EncodingName} — gst-plugins-bad/good missing.");
            }

            pipeline.Add(depay, parse);

            if (!depay.Link(parse))
            {
                throw new InvalidOperationException(
                    $"Link failed: rtp{facts.EncodingName.ToLowerInvariant()}depay → parser. Caps incompatibility?");
            }

            var depaySink = depay.GetStaticPad("sink")
                ?? throw new InvalidOperationException($"depay element '{depay.Name}' has no static 'sink' pad.");
            var padLinkResult = pad.Link(depaySink);
            if (padLinkResult != PadLinkReturn.Ok)
            {
                throw new InvalidOperationException(
                    $"Dynamic pad link '{pad.Name}' → '{depay.Name}.sink' failed: {padLinkResult}");
            }

            // SyncStateWithParent brings both elements up to the pipeline state (PLAYING). Sync
            // depay before parse — downstream-after-upstream avoids a brief PAUSED stall while
            // parse waits on caps from depay.
            if (!depay.SyncStateWithParent())
            {
                throw new InvalidOperationException($"depay '{depay.Name}' SyncStateWithParent failed.");
            }
            if (!parse.SyncStateWithParent())
            {
                throw new InvalidOperationException($"parse '{parse.Name}' SyncStateWithParent failed.");
            }

            // Hand the parser src pad to BranchManager — it owns the tee + per-branch fan-out.
            // kind=video/audio mirrors the SDP-derived media field in caps.
            var media = facts.Kind == PadKind.Video ? "video" : "audio";
            var parserSrc = parse.GetStaticPad("src")
                ?? throw new InvalidOperationException($"parse '{parse.Name}' has no static 'src' pad.");
            // AttachStreamAsync is Task-returning for forward compat but completes synchronously;
            // GetAwaiter().GetResult() avoids hopping off the streaming thread (deadlock risk if a
            // continuation needed it).
            _branchManager.AttachStreamAsync(media, facts.EncodingName, parserSrc, CancellationToken.None)
                .GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "pad-added handler failed for pad {Name}", pad.Name);
            // Pads that fail to link are session-fatal — surface as a fault.
            // MediaFactsUnsupportedException → its dedicated code; everything else → PipelineBuildFailed.
            var code = ex is MediaFactsUnsupportedException
                ? ErrorCodes.MediaFactsUnsupported
                : ErrorCodes.PipelineBuildFailed;
            // Walk the InnerException chain so the fault message keeps the real root cause:
            // for TypeInitializationException, ex.Message alone hides the underlying
            // DllNotFoundException / wrapper-init failure (cost a log-only triage in the past).
            var rootMessages = new System.Collections.Generic.List<string>();
            for (var cur = ex; cur is not null; cur = cur.InnerException)
            {
                rootMessages.Add($"{cur.GetType().Name}: {cur.Message}");
                if (rootMessages.Count > 6) break; // defensive bound on cycle / very deep chains
            }
            var faultMessage = $"pad-added · pad={pad.Name} · " + string.Join(" → ", rootMessages);
            var fault = new IngestFault
            {
                Code = code,
                Message = faultMessage,
                OccurredAt = DateTimeOffset.UtcNow,
            };
            tcs.TrySetException(new InvalidOperationException(fault.Message, ex));
            // Snapshot fault for the status surface — the Faulted event fires from the bus worker /
            // StartAsync catch; storing here makes it visible to /api/runtime/status meanwhile.
            lock (_gate)
            {
                _lastFault = fault;
            }
        }
    }

    /// <summary>
    /// Fires when <c>rtspsrc</c> has emitted every pad announced in the SDP. We close the
    /// MediaFactsDetector and complete the startup TCS so <see cref="StartAsync"/> returns.
    /// </summary>
    private void OnRtspsrcNoMorePads(object? o, EventArgs args)
    {
        MediaFactsDetector? detector;
        TaskCompletionSource<MediaFactsSnapshot>? tcs;
        lock (_gate)
        {
            detector = _detector;
            tcs = _noMorePadsTcs;
        }
        if (detector is null || tcs is null)
        {
            // Race against teardown — drop. Same rationale as OnRtspsrcPadAdded.
            return;
        }

        try
        {
            var snapshot = detector.Build();
            _logger.Log(LogLevel.Information, NoMorePadsEvent,
                exception: null,
                state: (snapshot.Video?.EncodingName ?? "<none>", snapshot.Audio.Length),
                formatter: (s, _) => $"rtsp-ingest-no-more-pads · video={s.Item1} audioPads={s.Item2}");

            // Notify branch manager BEFORE completing the startup TCS so an audio-only session's
            // still-dropping audio probe sees the gate flip. Runs on rtspsrc's streaming thread;
            // NotifyAllPadsAttachedAsync is synchronous so GetAwaiter().GetResult() is safe.
            // The snapshot lets BranchManager refine LL-DASH Representations (width/height/
            // sample-rate/channel-count) before the first MPD; pad-add ordering forbade passing
            // facts at AttachStream time.
            _branchManager.NotifyAllPadsAttachedAsync(snapshot, CancellationToken.None)
                .GetAwaiter().GetResult();

            tcs.TrySetResult(snapshot);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "no-more-pads handler failed during MediaFactsDetector.Build / branch notify");
            tcs.TrySetException(ex);
        }
    }

    /// <summary>
    /// Background bus drain. Same polling shape as Source's <c>LevelsCollector</c>;
    /// classifies messages into faults or no-ops and dispatches <see cref="Faulted"/> on
    /// any session-fatal class.
    /// </summary>
    private void BusWorkerLoop(Pipeline pipeline, CancellationToken token)
    {
        using var bus = pipeline.Bus;
        const MessageType watch = MessageType.Error | MessageType.Eos
                                | MessageType.Element | MessageType.StateChanged;
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var msg = bus.TimedPopFiltered(BusPollNs, watch);
                if (msg is null) continue;

                switch (msg.Type)
                {
                    case MessageType.Error:
                        HandleBusError(msg);
                        return; // First error is session-fatal — stop polling.
                    case MessageType.Eos:
                        HandleBusEos();
                        return;
                    case MessageType.Element:
                        // GstRTSPSrcTimeout arrives as an Element message; others (level, qoe)
                        // are ignorable for ingest.
                        var structName = msg.Structure?.Name ?? string.Empty;
                        if (string.Equals(structName, "GstRTSPSrcTimeout", StringComparison.Ordinal))
                        {
                            HandleRtspTimeout();
                            return;
                        }
                        _logger.Log(LogLevel.Debug, BusElementEvent,
                            exception: null,
                            state: structName,
                            formatter: (n, _) => $"rtsp-ingest-bus-element · ignored · name={n}");
                        break;
                    case MessageType.StateChanged:
                        // Debug-only and noisy. Log only pipeline-sourced changes, not leaf
                        // elements — saves ~20 messages per start.
                        if (ReferenceEquals(msg.Src, pipeline) && _logger.IsEnabled(LogLevel.Debug))
                        {
                            msg.ParseStateChanged(out var oldState, out var newState, out var pending);
                            _logger.LogDebug("rtsp-ingest pipeline state-changed · {Old} → {New} (pending={Pending})",
                                oldState, newState, pending);
                        }
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on Dispose/Stop path.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RtspIngestPipeline bus worker crashed");
        }
    }

    private void HandleBusError(Message msg)
    {
        msg.ParseError(out var gerr, out var debug);
        var srcName = msg.Src?.Name ?? "<no-src>";
        var errMsg = gerr?.Message ?? "<no-message>";
        var debugFlat = string.IsNullOrEmpty(debug) ? "<no-debug>" : debug.Replace('\n', ' ').Replace('\r', ' ');
        var combined = $"[{srcName}] {errMsg} · debug={debugFlat}";

        // While not Running, downstream errors from EOS draining / NULL transition are expected;
        // suppress fault classification to avoid spurious `rtsp_*` errors in runtime status.
        IngestState stateSnapshot;
        lock (_gate) stateSnapshot = _state;
        if (stateSnapshot != IngestState.Running)
        {
            _logger.Log(LogLevel.Information, BusErrorEvent,
                exception: null,
                state: (stateSnapshot, combined),
                formatter: (s, _) => $"rtsp-ingest-bus-error · suppressing fault during teardown · state={s.Item1} · {s.Item2}");
            return;
        }

        _logger.Log(LogLevel.Error, BusErrorEvent,
            exception: null,
            state: combined,
            formatter: (m, _) => $"rtsp-ingest-bus-error · {m}");

        // Heuristic classification by source-element name:
        //   - src (rtspsrc) = connect/transport → rtsp_connect_failed (no facts) / rtsp_stream_timeout.
        //   - depay_/parse_ = bitstream rejected → media_facts_unsupported.
        //   - recording_ = disk-full / hard overflow → recording_disk_full / recording_overflow (G2).
        //   - else = pipeline_build_failed.
        string code;
        bool factsResolved;
        lock (_gate) factsResolved = _facts is not null;
        if (srcName.StartsWith("src", StringComparison.Ordinal))
        {
            code = factsResolved ? ErrorCodes.RtspStreamTimeout : ErrorCodes.RtspConnectFailed;
        }
        else if (srcName.StartsWith("depay_", StringComparison.Ordinal)
                 || srcName.StartsWith("parse_", StringComparison.Ordinal))
        {
            code = ErrorCodes.MediaFactsUnsupported;
        }
        else if (srcName.StartsWith("recording_", StringComparison.Ordinal))
        {
            // Mid-runtime recording-branch failure (phase-2-plan §G2). filesink posts only
            // GstResourceError, so NoSpaceLeft is unambiguously ENOSPC; the textual fallbacks
            // catch storage stacks that surface ENOSPC via a generic write error (network/removable
            // volumes). Anything else = hard overflow — recording MUST NOT drop buffers
            // (CLAUDE.md §Startup gates), so fail fast rather than lose frames.
            bool diskFull =
                (gerr is not null && gerr.Code == (int)ResourceError.NoSpaceLeft)
                || combined.Contains("space left", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("ENOSPC", StringComparison.OrdinalIgnoreCase);
            code = diskFull ? ErrorCodes.RecordingDiskFull : ErrorCodes.RecordingOverflow;
        }
        else
        {
            code = ErrorCodes.PipelineBuildFailed;
        }

        RaiseFault(code, combined);
    }

    private void HandleBusEos()
    {
        // Source sends EOS in response to TEARDOWN — expected during a graceful stop. Classify
        // EOS as a fault only while still Running (nobody asked for teardown); otherwise it's the
        // Source closing in response, logged as a breadcrumb without a spurious rtsp_unexpected_eos.
        IngestState stateSnapshot;
        lock (_gate) stateSnapshot = _state;

        if (stateSnapshot != IngestState.Running)
        {
            _logger.Log(LogLevel.Information, BusEosEvent,
                exception: null,
                state: stateSnapshot,
                formatter: (s, _) => $"rtsp-ingest-bus-eos · Source closed in response to teardown · state={s} · suppressing fault");
            return;
        }

        _logger.Log(LogLevel.Warning, BusEosEvent,
            exception: null,
            state: 0,
            formatter: (_, _) => "rtsp-ingest-bus-eos — Source ended the stream unexpectedly");
        RaiseFault(ErrorCodes.RtspUnexpectedEos,
            "rtspsrc emitted EOS while the runtime expected a live stream.");
    }

    private void HandleRtspTimeout()
    {
        _logger.Log(LogLevel.Error, BusElementEvent,
            exception: null,
            state: "GstRTSPSrcTimeout",
            formatter: (_, _) => "rtsp-ingest-bus-element · GstRTSPSrcTimeout · Source stopped sending RTP");
        RaiseFault(ErrorCodes.RtspStreamTimeout,
            "rtspsrc emitted GstRTSPSrcTimeout (no RTP within tcp-timeout window).");
    }

    /// <summary>
    /// Centralised fault publication. Updates state + last-fault under lock, then fires
    /// the <see cref="Faulted"/> event and, if the startup TCS is still pending, faults it
    /// so <see cref="StartAsync"/> rethrows.
    /// </summary>
    private void RaiseFault(string code, string message)
    {
        var fault = new IngestFault
        {
            Code = code,
            Message = message,
            OccurredAt = DateTimeOffset.UtcNow,
        };

        TaskCompletionSource<MediaFactsSnapshot>? tcs;
        lock (_gate)
        {
            _lastFault = fault;
            _state = IngestState.Faulted;
            tcs = _noMorePadsTcs;
        }

        // Fault the startup TCS before the public Faulted event — awaiters see the failure first
        // (external handlers can be slow).
        tcs?.TrySetException(new InvalidOperationException($"{code}: {message}"));
        Faulted?.Invoke(this, fault);
    }

    /// <summary>
    /// Tear pipeline + worker down. Called from both <see cref="StopAsync"/> and the
    /// <see cref="StartAsync"/> failure catch. Idempotent — safe to call when partially
    /// constructed (handles nulls at every stage).
    /// </summary>
    private async Task TeardownAsync()
    {
        Pipeline? pipeline;
        Element? rtspsrc;
        CancellationTokenSource? cts;
        Task? worker;
        PadAddedHandler? padHandler;
        EventHandler? noMorePadsHandler;

        lock (_gate)
        {
            pipeline = _pipeline;
            rtspsrc = _rtspsrc;
            cts = _busCts;
            worker = _busWorker;
            padHandler = _padAddedHandler;
            noMorePadsHandler = _noMorePadsHandler;

            _pipeline = null;
            _rtspsrc = null;
            _busCts = null;
            _busWorker = null;
            _padAddedHandler = null;
            _noMorePadsHandler = null;
            _detector = null;
            _noMorePadsTcs = null;
        }

        // Detach signal handlers first so an in-flight pad-added handler finishes against the
        // state it captured under _gate at entry (we've nulled the fields, it keeps its locals).
        if (rtspsrc is not null)
        {
            if (padHandler is not null) rtspsrc.PadAdded -= padHandler;
            if (noMorePadsHandler is not null) rtspsrc.NoMorePadsEvent -= noMorePadsHandler;
        }

        // Drain branches BEFORE bus-worker shutdown AND pipeline NULL. Order matters:
        //   1. StopBranchesAsync injects EOS into each mux sink and waits (5 s) for it to reach the
        //      leaf sinks. mp4mux/matroskamux REQUIRE seeing EOS while still PLAYING to rewrite the
        //      full moov / write the Duration field.
        //   2. Bus worker join — so it doesn't see NULL as a fault.
        //   3. Pipeline NULL + dispose.
        // Skip the order and NULL fires mid-EOS → mux finalize never runs → moov references only
        // fragment 0 → ffprobe header looks valid but playback stops after ~2 s.
        if (pipeline is not null)
        {
            try
            {
                using var drainCts = new CancellationTokenSource(StopTimeout);
                await _branchManager.StopBranchesAsync(drainCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "BranchManager.StopBranchesAsync threw during teardown; pipeline NULL proceeds, recording artefacts may have unfinalised metadata.");
            }
        }

        // Join the bus worker BEFORE NULL so we don't race against pipeline disposal.
        cts?.Cancel();
        if (worker is not null)
        {
            using var stopWait = new CancellationTokenSource(StopTimeout);
            try
            {
                await worker.WaitAsync(stopWait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("rtsp-ingest bus worker did not exit within {Timeout}s; abandoning.", StopTimeout.TotalSeconds);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "rtsp-ingest bus worker faulted during shutdown");
            }
        }
        cts?.Dispose();

        if (pipeline is not null)
        {
            // Bound the dead-connection teardown (ADR-0047). On abrupt Source death, NULL makes
            // rtspsrc TEARDOWN the dead server and the response wait blocks on the startup
            // tcp-timeout (15 s) — the "UI doesn't stop" hang. Drop tcp-timeout right before NULL so
            // teardown aborts in ~1 s. Unconditional: graceful localhost TEARDOWN round-trips in
            // <1 ms (no cost), dead source gets capped. Best-effort — a failure must not block NULL.
            try
            {
                rtspsrc?.Prop("tcp-timeout", TeardownTcpTimeoutUs);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "rtsp-ingest teardown · failed to lower rtspsrc tcp-timeout before NULL; teardown may block on dead connection.");
            }

            pipeline.SetState(Gst.State.Null);
            // Block until the async NULL transition completes — otherwise Dispose races task
            // teardown and produces GLib warnings.
            pipeline.GetState(out _, out _, (ulong)StopTimeout.Ticks * 100UL);
            pipeline.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        catch
        {
            // Swallow — process tearing down, failures here have no recipient.
        }
    }
}
