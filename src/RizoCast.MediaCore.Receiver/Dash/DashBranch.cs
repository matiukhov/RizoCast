using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Gst;
using Gst.App;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Receiver;
using RizoCast.MediaCore.Receiver.Ingest;
using GstEvent = Gst.Event;
using Task = System.Threading.Tasks.Task;
using TaskCompletionSource = System.Threading.Tasks.TaskCompletionSource;
using TaskCreationOptions = System.Threading.Tasks.TaskCreationOptions;
using ValueTask = System.Threading.Tasks.ValueTask;

namespace RizoCast.MediaCore.Receiver.Dash;

// Type aliases — `using Gst` exposes `Gst.Task` / `Gst.Event` which would shadow the BCL
// types we want. Aliases pin the unqualified names; the `GstEvent` alias makes intent
// unambiguous when constructing EOS events.

/// <summary>
/// Owns the per-session LL-DASH branch (ADR-0025). Constructs one <c>cmafmux → appsink</c>
/// chain per Representation (video + N audio per <see cref="MediaFactsSnapshot.Audio"/>).
/// cmafmux runs <c>chunk-duration=200ms</c> + <c>fragment-duration=2000ms</c>, emitting one
/// buffer per CMAF chunk (~10/fragment); each chunk is appended to disk AND pushed into a
/// per-segment <see cref="SegmentBuffer"/> so the HTTP endpoint can stream live segments via
/// <c>Transfer-Encoding: chunked</c>.
///
/// <para>
/// <b>Why content-based fragment-boundary detection.</b> With <c>chunk-duration &gt; 0</c>
/// cmafmux flags EVERY chunk's first buffer with <see cref="BufferFlags.Header"/>, not just
/// the fragment header — so flags can't distinguish fragment-start from continuation. The
/// reliable discriminator is the CMAF box-name at offset 4–7:
/// <list type="bullet">
///   <item><description><c>ftyp</c> = init segment start (written once).</description></item>
///   <item><description><c>styp</c> = new fragment's first chunk (styp+moof+mdat).</description></item>
///   <item><description><c>moof</c> = continuation chunk in current fragment.</description></item>
///   <item><description><c>prft</c> = optional Producer Reference Time prefix; skip to next box (typically <c>styp</c>).</description></item>
/// </list>
/// </para>
///
/// <para>
/// <b>Lifecycle.</b> <see cref="Build"/> creates the MpdWriter, the directory tree, and
/// signals session-start to the <see cref="IDashSegmentRegistryWriter"/>.
/// <see cref="AttachStream"/> creates a cmafmux+appsink chain per stream and registers the
/// Representation. <see cref="StopAsync"/> sends EOS to each cmafmux, waits for the appsink
/// drain (5 s), closes still-open buffers/streams, then writes a final <c>type="static"</c> MPD.
/// </para>
///
/// <para>
/// <b>Recording-grade drop policy on init.</b> LL-DASH may drop oldest buffers under pressure
/// — but at the upstream queue (<c>leaky=2</c>), never at the muxer-to-appsink boundary: a
/// dropped init makes the rep unrecoverable, a dropped chunk corrupts a CMAF box.
/// <c>appsink max-buffers=1 drop=false</c> keeps the boundary lossless; back-pressure absorbs
/// upstream.
/// </para>
/// </summary>
internal sealed class DashBranch : IAsyncDisposable
{
    /// <summary>Event-ID range 7600–7699 reserved for Receiver LL-DASH branch.</summary>
    private static readonly EventId DashBuildEvent = new(7601, "Dash-build");
    private static readonly EventId DashAttachEvent = new(7602, "Dash-attach");
    private static readonly EventId DashInitWrittenEvent = new(7603, "Dash-init-written");
    private static readonly EventId DashFragmentWrittenEvent = new(7604, "Dash-fragment-written");
    private static readonly EventId DashSampleHandlerError = new(7605, "Dash-sample-handler-error");
    private static readonly EventId DashStopBeginEvent = new(7606, "Dash-stop-begin");
    private static readonly EventId DashStopDoneEvent = new(7607, "Dash-stop-done");
    private static readonly EventId DashEosTimeoutEvent = new(7608, "Dash-eos-timeout");
    private static readonly EventId DashChunkRoutedEvent = new(7609, "Dash-chunk-routed");
    // 7612: InitSegmentCodecParser refined the static-fallback codec string with the precise
    // profile/level from avcC/av1C (Info, so the operator can confirm the MPD advertises e.g.
    // avc1.640028 without ffprobe). 7613: matching parse-failure Warning — falls back to the
    // static string, playback may break.
    private static readonly EventId DashCodecsRefinedEvent = new(7612, "Dash-codecs-refined");
    private static readonly EventId DashCodecsRefineFailedEvent = new(7613, "Dash-codecs-refine-failed");
    // 7614: the audio caps probe on cmafmux.sink saw a resolved channels=N and refreshed the
    // MPD's AudioChannelConfiguration. Fallback for RTSP sources that omit channels from SDP
    // rtpmap (e.g. MPEG4-GENERIC, which carries channel layout in the AAC AudioSpecificConfig)
    // and publish no parseable `config` fmtp.
    private static readonly EventId DashAudioChannelsRefinedEvent = new(7614, "Dash-audio-channels-refined");
    // 7615: the AAC ASC trim probe replaced a multi-byte ASC carrying the SBR backwards-compat
    // sync extension with a clean 2-byte LC ASC (see InstallAacAscTrimProbe). Only the first
    // CAPS-event trim logs.
    private static readonly EventId DashAacAscTrimmedEvent = new(7615, "Dash-aac-asc-trimmed");
    // 7620–7625 — diagnostic probes for the 33 s simultaneous-rep write stall (plan
    // zippy-watching-hartmanis.md). Silent in steady state; fire only on threshold breach.
    private static readonly EventId DashWriteSlowEvent = new(7620, "Dash-write-slow");
    private static readonly EventId DashWriteStallEvent = new(7621, "Dash-write-stall");
    private static readonly EventId DashFinalizeSlowEvent = new(7622, "Dash-finalize-slow");
    private static readonly EventId DashFragmentGapEvent = new(7623, "Dash-fragment-gap");
    private static readonly EventId DashHeartbeatEvent = new(7624, "Dash-heartbeat");
    private static readonly EventId DashStreamThreadEvent = new(7625, "Dash-stream-thread");
    /// <summary>Emitted per rep when <see cref="StopAsync"/> finds the cmafmux already finalized by an upstream-initiated EOS (ADR-0047), so it skips redundant EOS injection.</summary>
    private static readonly EventId DashDrainSkipEvent = new(7626, "Dash-drain-skip");

    /// <summary>Threshold for <see cref="DashWriteSlowEvent"/> — per-chunk <c>FileStream.Write</c> latency over this is logged at Warning.</summary>
    private const int WriteSlowThresholdMs = 100;
    /// <summary>Threshold for <see cref="DashWriteStallEvent"/> — per-chunk write latency over this is logged at Error (likely OS/FS stall).</summary>
    private const int WriteStallThresholdMs = 1000;
    /// <summary>Threshold for <see cref="DashFinalizeSlowEvent"/> — per-fragment finalize <c>Flush</c> latency over this is logged at Warning.</summary>
    private const int FinalizeSlowThresholdMs = 200;
    /// <summary>Cadence of <see cref="DashHeartbeatEvent"/> per representation. Driven from <see cref="FinalizePreviousFragment"/> rather than a timer to avoid an extra thread.</summary>
    private const int HeartbeatIntervalMs = 10_000;

    /// <summary>5 s budget for each cmafmux's EOS to propagate to its appsink. Mirrors recording's <c>EosDrainTimeout</c>.</summary>
    private static readonly TimeSpan EosDrainTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// LL-DASH chunk cadence, independent from <see cref="DashConfig.SegmentDurationMs"/>.
    /// 200 ms = 8 chunks per 1.6 s fragment (ADR-0029 default); 100 ms would double HTTP
    /// request rate with no latency win at our setpoint. Hard-coded for now (operator-tunable
    /// in Phase 3 — would also need to flow into <see cref="MpdWriter"/>).
    /// </summary>
    private const int ChunkDurationMs = 200;

    private readonly ILogger<DashBranch> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly Pipeline _pipeline;
    private readonly DashConfig _config;
    /// <summary>
    /// Absolute path to the per-session DASH root —
    /// <c>&lt;wwwroot&gt;/&lt;dash.root&gt;/&lt;sessionId&gt;/</c> (per ADR-0030,
    /// 2026-05-23). All segment / init / MPD paths derive from this via
    /// <see cref="DashStorageLayout"/>; no per-rep absolute path is stored on
    /// <see cref="DashRepStream"/> because <c>DashStorageLayout</c>'s pure
    /// helpers re-derive on demand.
    /// </summary>
    private readonly string _sessionRoot;
    private readonly MpdWriter _mpdWriter;
    private readonly IDashSegmentRegistryWriter _registry;
    /// <summary>
    /// Invoked exactly once per session, on the first <c>styp</c>-prefixed sample emitted
    /// by the video Representation's <c>cmafmux</c>. Boolean signal — downstream muxers
    /// self-anchor, so no PTS payload is needed.
    /// Per <see href="../../docs/adr/0033-defer-dash-audio-until-video-keyframe.md">ADR-0033</see>
    /// this is the signal that opens the audio drop gate in <c>BranchManager</c>.
    /// </summary>
    private readonly Action _onVideoKeyframeConfirmed;
    /// <summary>Latch — first styp seen for the video Representation has fired the callback.</summary>
    private int _videoKeyframeConfirmed;

    private readonly List<DashRepStream> _streams = new();
    private int _audioIndex;
    private int _stopped;

    private DashBranch(
        ILogger<DashBranch> logger,
        ILoggerFactory loggerFactory,
        Pipeline pipeline,
        DashConfig config,
        string sessionRoot,
        MpdWriter mpdWriter,
        IDashSegmentRegistryWriter registry,
        Action onVideoKeyframeConfirmed)
    {
        _logger = logger;
        _loggerFactory = loggerFactory;
        _pipeline = pipeline;
        _config = config;
        _sessionRoot = sessionRoot;
        _mpdWriter = mpdWriter;
        _registry = registry;
        _onVideoKeyframeConfirmed = onVideoKeyframeConfirmed;
    }

    /// <summary>Wwwroot-relative MPD path the operator's WebClient loads (<c>&lt;dash.root&gt;/manifest.mpd</c>).</summary>
    public string ManifestRelativePath { get; private init; } = "manifest.mpd";

    /// <summary>
    /// Build the per-session DashBranch: resolve and create the <c>wwwroot/&lt;dash.root&gt;</c>
    /// directory, instantiate the <see cref="MpdWriter"/>, signal session start to the
    /// segment registry. cmafmux chains are created lazily in <see cref="AttachStream"/>.
    /// </summary>
    public static DashBranch Build(
        ILogger<DashBranch> logger,
        ILoggerFactory loggerFactory,
        Pipeline pipeline,
        ReceiverConfig cfg,
        IDashSegmentRegistryWriter registry,
        Action onVideoKeyframeConfirmed)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(onVideoKeyframeConfirmed);

        var dashRootDir = ResolveDashRoot(cfg.Dash.Root);

        // Per-session folder per ADR-0030. The wwwroot/<dash.root>/ root is shared across
        // runtime/start cycles; each session writes into its own <sessionId>/ subfolder so
        // prior recordings survive, replay is one URL away, and no cleanup-at-start is needed
        // (stale segments from a crashed session can't be served as "live" — the new session's
        // URLs carry a unique ID).
        //
        // Collision resolution: second-precision timestamps can collide on rapid stop→start.
        // Probe Directory.Exists and append a 3-digit suffix via AppendCollisionSuffix until
        // unused. The 1..999 bound is enforced there — 1000+ collisions/sec = a runaway restart
        // loop worth surfacing.
        var baseSessionId = DashStorageLayout.NewSessionId(DateTimeOffset.UtcNow);
        var sessionId = baseSessionId;
        var sessionRoot = DashStorageLayout.GetSessionRoot(dashRootDir, sessionId);
        var collisionSuffix = 0;
        while (Directory.Exists(sessionRoot))
        {
            collisionSuffix++;
            sessionId = DashStorageLayout.AppendCollisionSuffix(baseSessionId, collisionSuffix);
            sessionRoot = DashStorageLayout.GetSessionRoot(dashRootDir, sessionId);
        }
        Directory.CreateDirectory(sessionRoot);

        var mpdPath = DashStorageLayout.GetManifestPath(sessionRoot);

        var mpdWriter = new MpdWriter(
            loggerFactory.CreateLogger<MpdWriter>(),
            mpdPath: mpdPath,
            segmentDurationMs: cfg.Dash.SegmentDurationMs,
            chunkDurationMs: ChunkDurationMs,
            // NOTE: DashConfig.LiveDelayMs is NOT passed to the MPD anymore. Our classic-live MPD
            // (no ATO, ADR-0062) means dash.js ignores MPD latency hints, so the live-edge setpoint
            // is pinned client-side instead (WebClient buildDashSettings reads LiveDelayMs via
            // GET /api/config). See MpdWriter — the suggestedPresentationDelay/ServiceDescription
            // block was removed 2026-06-21.
            timeShiftBufferDepthSeconds: cfg.Dash.TimeShiftBufferDepthSeconds,
            // Fallback AST until RecordFirstFragmentStart latches the real value. Set to the
            // future (build-time + 10 s) so dash.js's wall-clock math doesn't claim segment 1
            // is available before any fragment exists; the MPD is rewritten with the correct
            // AST once RecordFirstFragmentStart fires (~3-5 s).
            buildTimeUtc: DateTimeOffset.UtcNow.AddSeconds(10));

        registry.BeginSession(sessionId, dashRootDir);

        // Manifest path includes the session segment so the WebClient emits a session-scoped
        // URL (/dash/<sessionId>/manifest.mpd) matching the DashStreamEndpoints route.
        var manifestRelative = $"{cfg.Dash.Root.Replace('\\', '/').TrimEnd('/')}/{sessionId}/manifest.mpd";

        var branch = new DashBranch(logger, loggerFactory, pipeline, cfg.Dash, sessionRoot, mpdWriter, registry, onVideoKeyframeConfirmed)
        {
            ManifestRelativePath = manifestRelative,
        };

        logger.Log(LogLevel.Information, DashBuildEvent,
            exception: null,
            state: (sessionRoot, cfg.Dash.SegmentDurationMs, ChunkDurationMs, sessionId),
            formatter: (s, _) => $"dash-build · session={s.Item4} root={s.Item1} segMs={s.Item2} chunkMs={s.Item3}");

        return branch;
    }

    /// <summary>
    /// Build a per-stream <c>cmafmux → appsink</c> chain and link
    /// <paramref name="upstreamSrc"/> (the LL-DASH side queue.src from BranchManager) into
    /// it. Registers the Representation with <see cref="MpdWriter"/> and the segment
    /// registry, then subscribes the appsink callback that dispatches init/media chunks
    /// to disk + the live registry.
    /// </summary>
    public void AttachStream(string media, string encodingName, Pad upstreamSrc)
    {
        ArgumentNullException.ThrowIfNull(upstreamSrc);

        string repId;
        string adaptationSetId;
        string contentType;
        if (string.Equals(media, "video", StringComparison.Ordinal))
        {
            repId = "v0";
            adaptationSetId = "video";
            contentType = "video";
        }
        else
        {
            repId = $"a{_audioIndex}";
            adaptationSetId = $"audio-{_audioIndex}";
            contentType = "audio";
            _audioIndex++;
        }

        // Per-rep init directory under <sessionRoot>/<repId>/ — init.mp4 lands here.
        // Media segments are sharded under <sessionRoot>/<bucket>/<repId>/<N>.m4s via
        // DashStorageLayout; their bucket directories are created on-demand at
        // segment-open time by OpenNextFragment to keep cold-start cheap.
        Directory.CreateDirectory(Path.Combine(_sessionRoot, repId));
        _registry.RegisterRep(repId);

        var descriptor = BuildDescriptor(repId, adaptationSetId, contentType, encodingName);
        _mpdWriter.RegisterRepresentation(descriptor);

        // capsfilter forcing the exact caps cmafmux's sink template wants. h264parse/aacparse
        // re-emit in the requested format (byte-stream → avc / strip ADTS).
        var capsString = encodingName switch
        {
            "H264" => "video/x-h264,stream-format=avc,alignment=au",
            "AV1" => "video/x-av1,stream-format=obu-stream,alignment=tu",
            // OPUS + MULTIOPUS (ADR-0043) both mux as audio/x-opus; cmafmux reads channel count
            // + mapping-family from caps and writes the dOps box.
            "OPUS" or "MULTIOPUS" => "audio/x-opus",
            "MPEG4-GENERIC" => "audio/mpeg,mpegversion=4,stream-format=raw,framed=true",
            _ => throw new InvalidOperationException(
                $"DashBranch.AttachStream: no cmafmux caps map for encoding-name '{encodingName}'. Maps to {ErrorCodes.DashBranchFailed}."),
        };
        var capsFilter = ElementFactory.Make("capsfilter", $"capsfilter_{repId}")
            ?? throw new InvalidOperationException(
                "ElementFactory.Make('capsfilter') returned null — gst-plugins-base missing.");
        using (var caps = Caps.FromString(capsString))
        {
            capsFilter.Prop("caps", caps);
        }

        // cmafmux per Representation. Property reference:
        //
        //   fragment-duration  (u64 ns)   — fmp4 fragment cadence (1.6 s = LL-DASH segment,
        //                                   ADR-0029 sample-grid alignment).
        //   chunk-duration     (u64 ns)   — sub-fragment chunk cadence (200 ms). When non-zero,
        //                                   one buffer per chunk: 1 fragment-header (styp+moof+mdat)
        //                                   + ~7 continuation (moof+mdat) per fragment.
        //   chunk-mode (enum)             — GstFMP4MuxChunkMode {0=none, 1=duration, 2=keyframe}.
        //                                   keyframe cuts a chunk only at keyframes: video (1 IDR
        //                                   per segment) = 1 monolithic moof+mdat; audio = per-frame.
        //
        //                                   WHY 2 not 1. Mode 1 (chunk every 200 ms, true-LL CMAF)
        //                                   produces byte-perfect segments on disk, BUT in a live
        //                                   dash.js session the last ~2 of 8 chunks of ≈every other
        //                                   segment never reach the MSE buffer (A/B 2026-06-07):
        //                                   ~0.42 s buffer gaps every 3.2 s → jerky video + stalled
        //                                   audio. Tail chunks exist server-side; lost in the live
        //                                   long-poll/chunked-transfer ↔ dash.js handoff. Mode 2
        //                                   sidesteps it (1 indivisible video moof = nothing to lose)
        //                                   at the cost of chunk-prefetchability. Restore 1 only with
        //                                   a real fix of live tail-chunk delivery.
        //   start-time-selection (enum)   — "first" (=1) anchors output to the first buffer's PTS.
        //                                   "zero" (=0) made no difference to a Chrome kSeeking
        //                                   stall (tried 2026-05-23); reverted.
        //   write-mehd (bool)             — OMITTED. Requires header-update-mode != "none"; live
        //                                   streams can't rewrite the moov, so default "none" is the
        //                                   only safe value.
        //   send-force-keyunit (bool)     — TRUE. Asks the encoder for a keyframe at each fragment
        //                                   boundary so dash.js can start on any segment. On
        //                                   RTSP-ingest the encoder is Source-side (no-op) but it
        //                                   reaffirms cmafmux's intent to align fragments with IDRs.
        var fragmentDurationNs = (ulong)_config.SegmentDurationMs * 1_000_000UL;
        var chunkDurationNs = (ulong)ChunkDurationMs * 1_000_000UL;
        var mux = ElementFactory.Make("cmafmux", $"cmafmux_{repId}")
            ?? throw new InvalidOperationException(
                $"ElementFactory.Make('cmafmux') returned null — gst-plugins-rs (gstisobmff.dll) missing or cmafmux not registered. Maps to {ErrorCodes.DashBranchFailed}.");
        mux.Prop("fragment-duration", fragmentDurationNs);
        mux.Prop("chunk-duration", chunkDurationNs);
        // chunk-mode config-driven (DashConfig.ChunkMode, default 2). 1=duration (true-LL,
        // tail-loss under diagnosis), 2=keyframe (monolithic, smooth) — see the property table
        // above. Set BEFORE the state transition. On builds lacking the property GLib logs a
        // CRITICAL but Prop won't throw.
        mux.Prop("chunk-mode", _config.ChunkMode);
        mux.Prop("start-time-selection", 1);

        // AppSink: max-buffers=1 + drop=false back-pressures upstream rather than losing CMAF
        // chunks. Sync=false — cmafmux already paces buffers via its internal timing.
        var appSink = new AppSink($"appsink_{repId}")
        {
            EmitSignals = true,
            MaxBuffers = 1u,
            Sync = false,
        };
#pragma warning disable CS0612 // AppSink.Drop is marked obsolete in the fork binding but still load-bearing for our drop=false LL-DASH semantics.
        appSink.Drop = false;
#pragma warning restore CS0612

        // MuxSink captured for StopAsync's EOS injection: per GstPad docs, EOS is a
        // downstream event sent to a SINK pad.
        var muxSink = mux.GetStaticPad("sink")
            ?? throw new InvalidOperationException($"{mux.Name} has no static 'sink' pad.");
        var stream = new DashRepStream
        {
            RepId = repId,
            Media = media,
            EncodingName = encodingName,
            UpstreamSrc = upstreamSrc,
            MuxSink = muxSink,
            Mux = mux,
            AppSink = appSink,
            InitPath = DashStorageLayout.GetInitPath(_sessionRoot, repId),
            FragmentDurationMs = _config.SegmentDurationMs,
            FragmentDeleteWatermark = 0,
        };

        appSink.NewSample += (o, args) => OnNewSample(stream, args);

        _pipeline.Add(capsFilter, mux, appSink);

        var capsFilterSink = capsFilter.GetStaticPad("sink")
            ?? throw new InvalidOperationException($"{capsFilter.Name} has no static 'sink' pad.");

        // No per-rep DTS probe here. cmafmux rejects DTS-less video, but the DTS=PTS fill is
        // done upstream in BranchManager.InstallPtsRebaseProbe on identity.src (PRE-tee, where
        // the buffer is single-ref/writable) so it reaches both muxers. A post-tee fill here
        // mutated a shared non-writable buffer and silently failed to persist (caused
        // device-mount ingest to die on "Require DTS for video streams").
        if (!string.Equals(media, "video", StringComparison.Ordinal))
        {
            // Surface real channel count from the first CAPS event reaching cmafmux (from
            // aacparse/opusparse src, propagating through identity→tee→queue→capsfilter).
            // Mounted here (not parser.src) to co-locate with the DashRepStream it refines.
            // One-shot via the captured-int latch.
            InstallAudioChannelsRefineProbe(capsFilterSink, repId);

            // AAC-only: strip the SBR backwards-compat sync extension that avenc_aac appends
            // to multichannel AAC LC's AudioSpecificConfig — Chrome MSE refuses to play when
            // the codec string (mp4a.40.2 = pure LC) doesn't match the ASC. DASH-only by design:
            // matroskamux/mp4mux handle the SBR-signaled ASC fine, and a central trim on
            // parser.src would alter the recorded bitstream (the reference encoder also trims
            // for DASH output only).
            if (string.Equals(encodingName, "MPEG4-GENERIC", StringComparison.Ordinal))
            {
                var capsFilterSrc = capsFilter.GetStaticPad("src")
                    ?? throw new InvalidOperationException($"{capsFilter.Name} has no static 'src' pad.");
                InstallAacAscTrimProbe(capsFilterSrc, repId);
            }
        }

        var linkResult = upstreamSrc.Link(capsFilterSink);
        if (linkResult != PadLinkReturn.Ok)
        {
            throw new InvalidOperationException(
                $"Link failed: queue.src → {capsFilter.Name}.sink (rep={repId} encoding={encodingName}) · result={linkResult}");
        }
        if (!capsFilter.Link(mux))
        {
            throw new InvalidOperationException(
                $"Link failed: {capsFilter.Name} → {mux.Name} (rep={repId}). Caps={capsString} — check h264parse/aacparse downstream-caps support.");
        }
        if (!mux.Link(appSink))
        {
            throw new InvalidOperationException(
                $"Link failed: {mux.Name} → {appSink.Name} (rep={repId}).");
        }

        if (!capsFilter.SyncStateWithParent())
        {
            throw new InvalidOperationException($"SyncStateWithParent failed on {capsFilter.Name}.");
        }
        if (!mux.SyncStateWithParent())
        {
            throw new InvalidOperationException($"SyncStateWithParent failed on {mux.Name}.");
        }
        if (!appSink.SyncStateWithParent())
        {
            throw new InvalidOperationException($"SyncStateWithParent failed on {appSink.Name}.");
        }

        _streams.Add(stream);

        // Install the EOS drain latch on the LEAF sink (appsink) at attach time (ADR-0047) so it
        // catches an upstream-initiated EOS that finalizes cmafmux before StopAsync runs (abrupt
        // Source death). A late, stop-time probe missed that EOS → false 5 s drain-timeout.
        var appsinkSinkPad = ((Element)appSink).GetStaticPad("sink")
            ?? throw new InvalidOperationException($"appsink_{repId} has no static 'sink' pad.");
        InstallDrainLatch(appsinkSinkPad, stream.DrainTcs);

        _logger.Log(LogLevel.Information, DashAttachEvent,
            exception: null,
            state: (media, encodingName, repId),
            formatter: (s, _) => $"dash-attach · media={s.Item1} encoding={s.Item2} rep={s.Item3}");
    }

    /// <summary>
    /// Finalise each cmafmux, close still-open buffers/streams, write a final
    /// <c>type="static"</c> MPD. Per rep (ADR-0047): if the appsink drain latch already fired
    /// (upstream-initiated EOS finalized cmafmux before stop — abrupt Source death) skip
    /// injection; otherwise (graceful) push EOS on the cmafmux sink pad. Either way wait up to
    /// <see cref="EosDrainTimeout"/> for all latches (already-fired ones complete instantly).
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1) return;

        _logger.Log(LogLevel.Information, DashStopBeginEvent,
            exception: null,
            state: _streams.Count,
            formatter: (n, _) => $"dash-stop-begin · streams={n}");

        var eosTasks = new List<Task>(_streams.Count);
        foreach (var stream in _streams)
        {
            // If this rep's cmafmux already finalized (build-time appsink latch fired on an
            // upstream-initiated EOS before stop ran — abrupt Source death, ADR-0047), skip
            // injection. Re-sending EOS into an already-EOS pad is rejected and double-unrefs
            // the event (historical REFCOUNT>0 CRITICAL); the completed latch makes the wait
            // below return instantly, so no false drain-timeout.
            if (stream.DrainTcs.Task.IsCompleted)
            {
                _logger.Log(LogLevel.Information, DashDrainSkipEvent,
                    exception: null,
                    state: stream.RepId,
                    formatter: (r, _) => $"dash-stop · rep={r} cmafmux already finalized by upstream EOS — skipping injection");
                eosTasks.Add(stream.DrainTcs.Task);
                continue;
            }

            // Graceful stop (Source still alive): inject EOS into the cmafmux sink so it flushes
            // its final CMAF chunk + forwards EOS to the appsink, which flips the latch.
            if (!stream.MuxSink.SendEvent(GstEvent.NewEos()))
            {
                _logger.LogWarning(
                    "dash-stop · SendEvent(EOS) returned false on cmafmux sink {Pad} (rep={Rep}); muxer may not finalize cleanly.",
                    stream.MuxSink.Name, stream.RepId);
            }

            eosTasks.Add(stream.DrainTcs.Task);
        }

        var timeoutOnly = new CancellationTokenSource(EosDrainTimeout);
        try
        {
            using var combined = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, timeoutOnly.Token);
            await Task.WhenAll(eosTasks).WaitAsync(combined.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var reason = timeoutOnly.IsCancellationRequested ? "drain-timeout" : "caller-cancel";
            _logger.Log(LogLevel.Warning, DashEosTimeoutEvent,
                exception: null,
                state: (_streams.Count, EosDrainTimeout.TotalSeconds, reason),
                formatter: (s, _) => $"dash-eos-timeout · streams={s.Item1} budget={s.Item2:F0}s · reason={s.Item3} · proceeding to NULL with partial MPD");
        }
        finally
        {
            timeoutOnly.Dispose();
        }

        // Close any still-open per-rep FileStream + SegmentBuffer so readers don't hang. Doing
        // it explicitly here (vs registry EndSession) also flushes the FileStream's remaining
        // bytes + calls NotifyFragmentWritten for the final partial fragment so it stays
        // discoverable via the MPD.
        foreach (var stream in _streams)
        {
            try
            {
                CloseCurrentFragmentOnStop(stream);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "dash-stop · final fragment close failed (rep={Rep})", stream.RepId);
            }
        }

        _registry.EndSession();

        // Final MPD with type=static and the timeline frozen. Best-effort.
        await _mpdWriter.WriteFinalAsync().ConfigureAwait(false);

        _logger.Log(LogLevel.Information, DashStopDoneEvent,
            exception: null,
            state: _streams.Count,
            formatter: (n, _) => $"dash-stop-done · streams={n}");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "DashBranch.DisposeAsync swallowed stop failure.");
        }
    }

    /// <summary>
    /// Install the one-shot EOS drain latch on a rep's LEAF sink (<c>appsink.sink</c>).
    /// Completes <paramref name="drainTcs"/> the first time EOS passes (cmafmux flushed its
    /// final chunk + forwarded EOS). Installed at <see cref="AttachStream"/> time (ADR-0047) so
    /// it catches an upstream-initiated EOS that finalizes cmafmux before <see cref="StopAsync"/>
    /// runs (abrupt Source death). One-shot (<see cref="PadProbeReturn.Remove"/>).
    /// </summary>
    private static void InstallDrainLatch(Pad leafSink, TaskCompletionSource drainTcs)
    {
        leafSink.AddProbe(PadProbeType.EventDownstream, (_, info) =>
        {
            var ev = info.Event;
            if (ev is not null && ev.Type == EventType.Eos)
            {
                drainTcs.TrySetResult();
                return PadProbeReturn.Remove;
            }
            return PadProbeReturn.Ok;
        });
    }

    /// <summary>
    /// Handle one new-sample from a Representation's cmafmux. With
    /// <c>chunk-duration=200ms</c> cmafmux emits one buffer per CMAF chunk. We classify
    /// each buffer by its first box (offset 4–7) and route accordingly. See class XML-doc
    /// for the full discriminator table.
    /// </summary>
    private void OnNewSample(DashRepStream stream, NewSampleArgs args)
    {
        try
        {
            using var sample = stream.AppSink.PullSample();
            if (sample is null)
            {
                args.RetVal = FlowReturn.Eos;
                return;
            }
            using var buffer = sample.Buffer;
            if (buffer is null)
            {
                args.RetVal = FlowReturn.Ok;
                return;
            }

            var bytes = ExtractBytes(buffer);
            if (bytes.Length == 0)
            {
                args.RetVal = FlowReturn.Ok;
                return;
            }

            // cmafmux's buffer emission is NOT box-aligned: it emits many more buffers than
            // top-level boxes (complete boxes, mid-mdat continuations, tiny AAC payload
            // fragments). Classifying every buffer by its first 8 bytes is futile (spammy
            // "unexpected-box" warnings for legit continuation data). The reliable invariant:
            // every fragment STARTS with `styp` (magic at offset 4), the init segment with
            // `ftyp`; everything else is intra-fragment continuation appended verbatim — raw
            // bytes in order preserve wire-correct CMAF.
            var firstBox = ReadBoxNameAt(bytes, offset: 0);

            // Init segment — ftyp + moov, emitted once at PLAY/caps negotiation. Latched via
            // stream.InitWritten so a (defensive) second ftyp can't re-route media into init.mp4.
            if (firstBox == "ftyp" && !stream.InitWritten)
            {
                WriteInitSegment(stream, bytes);
                stream.InitWritten = true;
                args.RetVal = FlowReturn.Ok;
                return;
            }

            // Defensive: some builds emit a small `prft` box before styp on each fragment
            // boundary. Peek past the prft header to the real first content box; if it's styp,
            // OpenNextFragment with the WHOLE buffer (prft prefix included — dash.js handles it).
            var effectiveBox = firstBox;
            if (firstBox == "prft" && bytes.Length >= 16)
            {
                var prftSize = ReadBoxSize(bytes, offset: 0);
                if (prftSize > 0 && prftSize <= bytes.Length - 8)
                {
                    effectiveBox = ReadBoxNameAt(bytes, offset: prftSize);
                }
            }

            if (effectiveBox == "styp")
            {
                // Per ADR-0033: the VIDEO rep's first styp means a true keyframe was accepted
                // and the first CMAF fragment is on the wire. Notify BranchManager so the audio
                // gate can open with the keyframe PTS as rebase offset. (cmafmux drops
                // pre-keyframe input, so the first accepted buffer IS the keyframe.)
                if (string.Equals(stream.Media, "video", StringComparison.Ordinal) &&
                    Interlocked.CompareExchange(ref _videoKeyframeConfirmed, 1, 0) == 0)
                {
                    _onVideoKeyframeConfirmed();
                }

                OpenNextFragment(stream, bytes);
            }
            else
            {
                // Non-styp/ftyp = intra-fragment continuation — append to the current
                // fragment's FileStream + SegmentBuffer. No warning (cmafmux legitimately emits
                // many sub-box buffers; byte order preserves valid CMAF). Only "no fragment
                // open" is a bug-case (AppendContinuationChunk warns internally).
                AppendContinuationChunk(stream, bytes);
            }

            args.RetVal = FlowReturn.Ok;
        }
        catch (Exception ex)
        {
            _logger.Log(LogLevel.Error, DashSampleHandlerError,
                exception: ex,
                state: stream.RepId,
                formatter: (r, _) => $"dash-sample-handler-error · rep={r}");
            args.RetVal = FlowReturn.Error;
        }
    }

    /// <summary>
    /// Close the previously-open fragment for <paramref name="stream"/> (if any) and open
    /// a new one. The new fragment's first bytes (the <c>styp+moof+mdat</c> we just
    /// received) are written immediately so a reader connecting at this point sees the
    /// fragment header before any continuation chunks.
    /// </summary>
    private void OpenNextFragment(DashRepStream stream, byte[] firstChunkBytes)
    {
        // Close the previous fragment if open. Flushes the FileStream, closes its handle,
        // signals the SegmentBuffer's readers EOS, and notifies the MPD writer.
        FinalizePreviousFragment(stream);

        // 1-based numbering — matches $Number$ template + MPD startNumber conventions.
        stream.CurrentSegmentNumber = stream.NextSegmentNumber;
        stream.NextSegmentNumber++;

        // First styp ever → record AST = NOW so dash.js's availability formula aligns with
        // reality. AST set at Build() time (seconds before fragment 1, due to RTSP handshake +
        // first-IDR delay) made dash.js think segments were available early → 404 storms.
        // RecordFirstFragmentStart is idempotent (first/earliest rep wins — the right reference
        // for the multi-rep AdaptationSet).
        if (stream.CurrentSegmentNumber == 1)
        {
            _mpdWriter.RecordFirstFragmentStart(DateTimeOffset.UtcNow);
        }

        // Open the per-segment SegmentBuffer via the registry, which auto-closes any leftover
        // open segment for this rep (defensive for the first-fragment case).
        stream.CurrentSegmentBuffer = _registry.OpenSegment(stream.RepId, stream.CurrentSegmentNumber);

        // Open the FileStream for incremental writes. FileShare.ReadWrite so a late-joining
        // HTTP read that bypasses the registry (closed-segment fallback) can open it while we
        // write. FileMode.Create truncates any leftover file from a crashed session.
        //
        // Sharded segment path per ADR-0030: <sessionRoot>/<bucket:D4>/<repId>/<N>.m4s. Bucket
        // dir created at most once per bucket-crossing via the LastBucketCreated cache — the
        // CreateDirectory kernel round-trip is the cost we elide on the hot in-bucket path.
        var path = DashStorageLayout.GetSegmentPath(_sessionRoot, stream.RepId, stream.CurrentSegmentNumber);
        var currentBucket = stream.CurrentSegmentNumber / DashStorageLayout.SegmentsPerBucket;
        if (stream.LastBucketCreated != currentBucket)
        {
            // One CreateDirectory covers the <sessionRoot>/<bucket>/<repId>/ chain. Cache the
            // bucket so subsequent in-bucket segments skip the syscall.
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            stream.LastBucketCreated = currentBucket;
        }
        stream.CurrentFile?.Dispose();
        stream.CurrentFile = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.ReadWrite,
            bufferSize: 64 * 1024,
            FileOptions.SequentialScan);
        stream.CurrentFilePath = path;

        // Push styp+moof+mdat to both sinks: disk first (so a disk-reading late joiner sees
        // the bytes), then SegmentBuffer (live subscribers via channel fanout). Non-blocking.
        WriteChunkToDisk(stream, firstChunkBytes);
        stream.CurrentSegmentBuffer.Append(firstChunkBytes);

        _logger.Log(LogLevel.Debug, DashChunkRoutedEvent,
            exception: null,
            state: (stream.RepId, stream.CurrentSegmentNumber, firstChunkBytes.Length, "styp"),
            formatter: (s, _) => $"dash-chunk-routed · rep={s.Item1} seg={s.Item2} bytes={s.Item3} box={s.Item4}");
    }

    /// <summary>
    /// Append a continuation chunk (moof+mdat) to the currently-open segment. Idempotently
    /// no-ops when there is no current segment (e.g. spurious moof before any styp on
    /// session start — shouldn't happen, defensive).
    /// </summary>
    private void AppendContinuationChunk(DashRepStream stream, byte[] chunkBytes)
    {
        if (stream.CurrentSegmentBuffer is null)
        {
            // No fragment open — drop the chunk. Unreachable under cmafmux's emission order,
            // but a corrupted upstream could produce moof-before-styp; dropping beats crashing.
            _logger.LogWarning(
                "dash-continuation-without-fragment · rep={Rep} bytes={N} — dropping (cmafmux should always emit styp first)",
                stream.RepId, chunkBytes.Length);
            return;
        }

        WriteChunkToDisk(stream, chunkBytes);
        stream.CurrentSegmentBuffer.Append(chunkBytes);
    }

    /// <summary>
    /// Write <paramref name="bytes"/> to the open <see cref="DashRepStream.CurrentFile"/>.
    /// <para>
    /// <b>No explicit Flush per chunk.</b> Live HTTP readers consume from the in-memory
    /// <see cref="SegmentBuffer"/> fan-out; the on-disk file is only read by the closed-segment
    /// fallback, by which point <see cref="FinalizePreviousFragment"/> has Flushed + Disposed
    /// the stream. Per-chunk Flush was 10 OS-flush-calls/s of waste and the prime suspect for
    /// the 33 s simultaneous-rep stall (Defender/NTFS pressure on the flush syscall stalled both
    /// streaming threads in lock-step). Bytes still reach the OS cache when the 64 KB FileStream
    /// buffer fills (~every 6 s at ~10 KB/s/rep — within the finalize cadence).
    /// </para>
    /// </summary>
    private void WriteChunkToDisk(DashRepStream stream, byte[] bytes)
    {
        if (stream.CurrentFile is null) return;

        // One-shot streaming-thread identity log — validates v0 and a0 callbacks arrive on
        // independent threads (cmafmux per-appsink streaming-thread model).
        if (!stream.StreamThreadLogged)
        {
            var t = Thread.CurrentThread;
            _logger.Log(LogLevel.Information, DashStreamThreadEvent,
                exception: null,
                state: (stream.RepId, t.ManagedThreadId, t.Name ?? "<unnamed>"),
                formatter: (s, _) => $"dash-stream-thread · rep={s.Item1} tid={s.Item2} tname={s.Item3}");
            stream.StreamThreadLogged = true;
            if (stream.FirstWriteTimestamp == 0)
            {
                stream.FirstWriteTimestamp = Stopwatch.GetTimestamp();
                stream.LastHeartbeatTimestamp = stream.FirstWriteTimestamp;
            }
        }

        // Time only the Write — Flush is gone. Stopwatch.GetTimestamp is much cheaper than
        // Stopwatch.StartNew (no allocation) on the hot path.
        var start = Stopwatch.GetTimestamp();
        stream.CurrentFile.Write(bytes, 0, bytes.Length);
        var elapsed = Stopwatch.GetElapsedTime(start);
        stream.BytesWrittenSession += bytes.Length;

        var ms = elapsed.TotalMilliseconds;
        if (ms >= WriteStallThresholdMs)
        {
            _logger.Log(LogLevel.Error, DashWriteStallEvent,
                exception: null,
                state: (stream.RepId, stream.CurrentSegmentNumber, bytes.Length, ms),
                formatter: (s, _) => $"dash-write-stall · rep={s.Item1} seg={s.Item2} bytes={s.Item3} writeMs={s.Item4:F1}");
        }
        else if (ms >= WriteSlowThresholdMs)
        {
            _logger.Log(LogLevel.Warning, DashWriteSlowEvent,
                exception: null,
                state: (stream.RepId, stream.CurrentSegmentNumber, bytes.Length, ms),
                formatter: (s, _) => $"dash-write-slow · rep={s.Item1} seg={s.Item2} bytes={s.Item3} writeMs={s.Item4:F1}");
        }
    }

    /// <summary>
    /// Finalise the previously-open fragment: close the FileStream, signal the
    /// SegmentBuffer's readers EOS (via registry's <see cref="IDashSegmentRegistryWriter.CloseCurrentSegment"/>
    /// — but note that <see cref="IDashSegmentRegistryWriter.OpenSegment"/> already does
    /// the close+open transaction atomically, so this method is only needed when no new
    /// fragment follows immediately — e.g. on stop), and notify the MPD writer that the
    /// fragment is complete.
    /// </summary>
    private void FinalizePreviousFragment(DashRepStream stream)
    {
        if (stream.CurrentSegmentNumber <= 0) return; // No prior fragment.

        // Close the file handle so the OS releases the lock + readers see EOF.
        // This Flush is the ONLY one per fragment now (per-chunk Flush removed
        // 2026-05-25, see WriteChunkToDisk XML-doc). Time it so an OS/FS stall on
        // the finalize-Flush surfaces — that's the residual disk-write hazard the
        // architecture is exposed to.
        if (stream.CurrentFile is not null)
        {
            var flushStart = Stopwatch.GetTimestamp();
            try
            {
                stream.CurrentFile.Flush();
                stream.CurrentFile.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "dash-close-file · rep={Rep} seg={Seg} disposal failed", stream.RepId, stream.CurrentSegmentNumber);
            }
            var flushMs = Stopwatch.GetElapsedTime(flushStart).TotalMilliseconds;
            if (flushMs >= FinalizeSlowThresholdMs)
            {
                _logger.Log(LogLevel.Warning, DashFinalizeSlowEvent,
                    exception: null,
                    state: (stream.RepId, stream.CurrentSegmentNumber, flushMs),
                    formatter: (s, _) => $"dash-finalize-slow · rep={s.Item1} seg={s.Item2} flushMs={s.Item3:F1}");
            }
            stream.CurrentFile = null;
            stream.CurrentFilePath = null;
        }

        // Inter-finalize gap: how long since the previous fragment on this rep finalized.
        // Steady state ≈ FragmentDurationMs (1000 ms by default). A spike here is the
        // direct signal of an upstream stall (cmafmux/queue/RTSP) — the 2026-05-25 freeze
        // showed gap ≈ 33 000 ms for both reps simultaneously. Threshold 2× nominal warns,
        // 5× nominal errors.
        var nowTs = Stopwatch.GetTimestamp();
        if (stream.LastFinalizeTimestamp != 0)
        {
            var gapMs = Stopwatch.GetElapsedTime(stream.LastFinalizeTimestamp, nowTs).TotalMilliseconds;
            var warnAt = 2 * stream.FragmentDurationMs;
            var errorAt = 5 * stream.FragmentDurationMs;
            if (gapMs >= errorAt)
            {
                _logger.Log(LogLevel.Error, DashFragmentGapEvent,
                    exception: null,
                    state: (stream.RepId, stream.CurrentSegmentNumber, gapMs, stream.FragmentDurationMs),
                    formatter: (s, _) => $"dash-fragment-gap · rep={s.Item1} seg={s.Item2} gapMs={s.Item3:F0} nominalMs={s.Item4}");
            }
            else if (gapMs >= warnAt)
            {
                _logger.Log(LogLevel.Warning, DashFragmentGapEvent,
                    exception: null,
                    state: (stream.RepId, stream.CurrentSegmentNumber, gapMs, stream.FragmentDurationMs),
                    formatter: (s, _) => $"dash-fragment-gap · rep={s.Item1} seg={s.Item2} gapMs={s.Item3:F0} nominalMs={s.Item4}");
            }
        }
        stream.LastFinalizeTimestamp = nowTs;

        // Notify the MPD timeline. duration is the nominal fragment duration; real
        // duration may differ slightly when cmafmux rounds to keyframe boundaries, but
        // for dash.js's $Number$ + duration template the nominal value is what we
        // advertised in the MPD.
        _mpdWriter.NotifyFragmentWritten(stream.RepId, stream.CurrentSegmentNumber, stream.FragmentDurationMs);

        _logger.Log(LogLevel.Debug, DashFragmentWrittenEvent,
            exception: null,
            state: (stream.RepId, stream.CurrentSegmentNumber),
            formatter: (s, _) => $"dash-fragment-written · rep={s.Item1} seg={s.Item2}");

        // Heartbeat: every ~10 s emit one Information-level line so the operator can
        // sanity-check per-rep progress without scanning Debug spam. Driven from finalize
        // so no extra timer thread is needed; if a rep stalls, no heartbeat will be
        // produced — itself a useful signal (paired with fragment-gap on recovery).
        if (stream.FirstWriteTimestamp != 0 &&
            Stopwatch.GetElapsedTime(stream.LastHeartbeatTimestamp, nowTs).TotalMilliseconds >= HeartbeatIntervalMs)
        {
            var sinceStartSec = Stopwatch.GetElapsedTime(stream.FirstWriteTimestamp, nowTs).TotalSeconds;
            _logger.Log(LogLevel.Information, DashHeartbeatEvent,
                exception: null,
                state: (stream.RepId, stream.CurrentSegmentNumber, stream.BytesWrittenSession, sinceStartSec),
                formatter: (s, _) => $"dash-heartbeat · rep={s.Item1} segs={s.Item2} bytes={s.Item3} sinceStartSec={s.Item4:F0}");
            stream.LastHeartbeatTimestamp = nowTs;
        }

        // Retention prune: delete on-disk segments that MpdWriter has retired from the
        // timeline. The SegmentBuffer for those was already closed when their successor
        // was OpenSegment'd; we only need to delete their .m4s files.
        PruneRetiredSegments(stream);

        // Reset CurrentSegmentBuffer + CurrentSegmentNumber — the next OpenNextFragment
        // call will rebind them. Don't close the SegmentBuffer here: OpenSegment will
        // close it as part of its atomic open+close transaction.
        stream.CurrentSegmentBuffer = null;
    }

    /// <summary>
    /// Called from <see cref="StopAsync"/>: close any still-open fragment cleanly. Unlike
    /// the runtime <see cref="FinalizePreviousFragment"/> path which expects an
    /// immediately-following <see cref="OpenNextFragment"/>, this path is terminal — the
    /// SegmentBuffer must be explicitly closed via the registry so live readers observe
    /// EOS.
    /// </summary>
    private void CloseCurrentFragmentOnStop(DashRepStream stream)
    {
        if (stream.CurrentSegmentNumber <= 0) return;

        // Close the file handle. Same finalize-Flush timing probe as
        // FinalizePreviousFragment — a stop-path Flush stall is also evidence of FS
        // pressure (and would extend the stop budget into the EOS drain timeout).
        if (stream.CurrentFile is not null)
        {
            var flushStart = Stopwatch.GetTimestamp();
            try
            {
                stream.CurrentFile.Flush();
                stream.CurrentFile.Dispose();
            }
            catch
            {
                // Best-effort on stop.
            }
            var flushMs = Stopwatch.GetElapsedTime(flushStart).TotalMilliseconds;
            if (flushMs >= FinalizeSlowThresholdMs)
            {
                _logger.Log(LogLevel.Warning, DashFinalizeSlowEvent,
                    exception: null,
                    state: (stream.RepId, stream.CurrentSegmentNumber, flushMs),
                    formatter: (s, _) => $"dash-finalize-slow · rep={s.Item1} seg={s.Item2} flushMs={s.Item3:F1}");
            }
            stream.CurrentFile = null;
            stream.CurrentFilePath = null;
        }

        // Close the SegmentBuffer through the registry — this signals EOS to any HTTP
        // readers still draining the live channel.
        _registry.CloseCurrentSegment(stream.RepId);
        stream.CurrentSegmentBuffer = null;

        // Notify MPD for the final partial fragment so it shows up in the static MPD.
        _mpdWriter.NotifyFragmentWritten(stream.RepId, stream.CurrentSegmentNumber, stream.FragmentDurationMs);
    }

    private void WriteInitSegment(DashRepStream stream, byte[] bytes)
    {
        // Atomic write: tmp → File.Replace. Init is one-shot per session.
        var tmpPath = stream.InitPath + ".tmp";
        File.WriteAllBytes(tmpPath, bytes);
        if (File.Exists(stream.InitPath))
        {
            File.Replace(tmpPath, stream.InitPath, destinationBackupFileName: null);
        }
        else
        {
            File.Move(tmpPath, stream.InitPath);
        }

        // Refine the MPD's codec string for video reps BEFORE NotifyInitWritten triggers
        // the first MPD emission. The descriptor created in BuildDescriptor only knew the
        // RTP encoding-name (H264 / AV1), not the precise profile/level/tier that the
        // Source encoder actually produced — qsvh264enc defaults to High@L4.0 even though
        // the static fallback advertised Baseline@L3.0, which broke Chrome MSE playback
        // (see InitSegmentCodecParser XML-doc for the full incident). The init segment
        // we just wrote contains the authoritative avcC / av1C, so parse it here and
        // hand the precise string to MpdWriter. Audio reps don't need refinement: opus
        // and mp4a.40.2 don't carry a profile field that varies per-stream.
        if (string.Equals(stream.Media, "video", StringComparison.Ordinal))
        {
            if (InitSegmentCodecParser.TryDeriveVideoCodecs(bytes, stream.EncodingName, out var refined))
            {
                _mpdWriter.RefineRepresentationCodecs(stream.RepId, refined);
                _logger.Log(LogLevel.Information, DashCodecsRefinedEvent,
                    exception: null,
                    state: (stream.RepId, stream.EncodingName, refined),
                    formatter: (s, _) => $"dash-codecs-refined · rep={s.Item1} encoding={s.Item2} codecs={s.Item3}");
            }
            else
            {
                // Parser couldn't find avcC/av1C — init segment shape is unexpected. The
                // session continues with the static fallback codec string; playback will
                // most likely fail in Chrome MSE but the muxer keeps producing fragments
                // so the operator can collect the init.mp4 for offline diagnosis.
                _logger.Log(LogLevel.Warning, DashCodecsRefineFailedEvent,
                    exception: null,
                    state: (stream.RepId, stream.EncodingName, bytes.Length),
                    formatter: (s, _) => $"dash-codecs-refine-failed · rep={s.Item1} encoding={s.Item2} initBytes={s.Item3} — falling back to static codec string, MPD may mis-advertise profile/level");
            }
        }

        _mpdWriter.NotifyInitWritten(stream.RepId);

        _logger.Log(LogLevel.Information, DashInitWrittenEvent,
            exception: null,
            state: (stream.RepId, bytes.Length),
            formatter: (s, _) => $"dash-init-written · rep={s.Item1} bytes={s.Item2}");
    }

    private void PruneRetiredSegments(DashRepStream stream)
    {
        var oldestRetained = _mpdWriter.GetOldestRetainedSegment(stream.RepId);
        if (oldestRetained == long.MaxValue) return;

        while (stream.FragmentDeleteWatermark < oldestRetained - 1)
        {
            stream.FragmentDeleteWatermark++;
            // Sharded path lookup — DashStorageLayout owns bucket math, retention
            // pruning just deletes the file. Empty bucket directories from older
            // retention windows are left in place; per-file deletion is cheap on NTFS
            // and rmdir-empty would race against the next session's writer if shared
            // dash root semantics ever change.
            var candidate = DashStorageLayout.GetSegmentPath(_sessionRoot, stream.RepId, stream.FragmentDeleteWatermark);
            try
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "dash-prune · rep={Rep} seg={Seg} delete failed (left orphan)", stream.RepId, stream.FragmentDeleteWatermark);
            }
        }
    }

    /// <summary>
    /// Build the per-rep descriptor with only encoding-name-derivable fields populated.
    /// Width/Height/SampleRate/ChannelCount/Bandwidth start <see langword="null"/> and are
    /// filled later: dimensions and audio facts via <see cref="ApplyMediaFacts"/> on
    /// no-more-pads, codec string via <see cref="InitSegmentCodecParser"/> on the first
    /// init segment. <see cref="MpdWriter"/> emits attributes conditionally so an
    /// un-refined descriptor still produces a well-formed MPD (codec string + URLs are
    /// the only load-bearing fields for Chrome MSE).
    /// </summary>
    private static DashRepresentationDescriptor BuildDescriptor(
        string repId,
        string adaptationSetId,
        string contentType,
        string encodingName)
    {
        if (string.Equals(contentType, "video", StringComparison.Ordinal))
        {
            // Placeholder codec string — refined from avcC/av1C inside init.mp4 by
            // InitSegmentCodecParser before NotifyInitWritten triggers the first MPD
            // emission. See CodecsString XML-doc for why the placeholder is acceptable
            // in the brief window before refinement.
            var codecs = encodingName == "AV1"
                ? "av01.0.05M.08.0.110.01.01.01.0"
                : "avc1.42E01E";
            return new DashRepresentationDescriptor
            {
                Id = repId,
                AdaptationSetId = adaptationSetId,
                ContentType = contentType,
                MimeType = "video/mp4",
                Codecs = codecs,
                Bandwidth = null,
                Width = null,
                Height = null,
                ChannelCount = null,
                SampleRate = null,
            };
        }

        // Audio codec strings are deterministic from encoding-name (no profile/level
        // discriminator in mp4a.40.2 / opus — bitstream-internal parameters live in
        // AudioSpecificConfig / OpusHead inside init.mp4's esds/dOps box).
        // RFC 6381 codec string for all Opus (mono/stereo/multichannel) is "opus" — the
        // channel layout lives in the init segment's dOps box, not the codec string. MULTIOPUS
        // (multichannel Opus, ADR-0043) therefore shares the OPUS codec string.
        var aCodecs = encodingName is "OPUS" or "MULTIOPUS" ? "opus" : "mp4a.40.2";

        return new DashRepresentationDescriptor
        {
            Id = repId,
            AdaptationSetId = adaptationSetId,
            ContentType = contentType,
            MimeType = "audio/mp4",
            Codecs = aCodecs,
            Bandwidth = null,
            Width = null,
            Height = null,
            ChannelCount = null,
            SampleRate = null,
        };
    }

    /// <summary>
    /// Push the resolved <see cref="MediaFactsSnapshot"/> into the MPD writer so the
    /// first manifest emission advertises real dimensions / sample rate / channel
    /// count rather than the all-null placeholders <see cref="BuildDescriptor"/>
    /// seeded. Called by <c>BranchManager.NotifyAllPadsAttachedAsync</c> after
    /// no-more-pads, which lands before the first video buffer reaches cmafmux
    /// (and therefore before any init segment is written).
    /// <para>
    /// Bandwidth is left <see langword="null"/> — RTSP has no source of truth for it.
    /// The MPD will omit the <c>@bandwidth</c> attribute on the Representation; see
    /// <see cref="MpdWriter.WriteAdaptationSet"/> for the rationale.
    /// </para>
    /// </summary>
    public void ApplyMediaFacts(MediaFactsSnapshot facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        foreach (var stream in _streams)
        {
            if (string.Equals(stream.Media, "video", StringComparison.Ordinal))
            {
                var v = facts.Video;
                if (v is null) continue;
                _mpdWriter.RefineRepresentationFacts(
                    repId: stream.RepId,
                    width: v.Width,
                    height: v.Height,
                    sampleRate: null,
                    channelCount: null,
                    bandwidth: null);
            }
            else
            {
                // Audio reps are numbered "a0", "a1", ... — the index maps directly
                // to facts.Audio[index]. Defensive: skip if the index is out of range
                // (shouldn't happen — BranchManager attaches reps from the same
                // MediaFactsDetector that built this snapshot).
                if (!int.TryParse(stream.RepId.AsSpan(1), out var idx)) continue;
                if (idx < 0 || idx >= facts.Audio.Length) continue;
                var a = facts.Audio[idx];
                _mpdWriter.RefineRepresentationFacts(
                    repId: stream.RepId,
                    width: null,
                    height: null,
                    sampleRate: a.ClockRate,
                    channelCount: a.ChannelCount,
                    bandwidth: null,
                    // RTP payload type → deterministic audio AdaptationSet order in the MPD
                    // (lower pt first), so WebClient Track numbering matches Source payloader order
                    // instead of the rtspsrc pad-arrival order reps were attached in.
                    audioOrderKey: a.PayloadType);
            }
        }
    }

    /// <summary>Materialise the buffer payload as a byte[] via the Map/Marshal.Copy/Unmap dance.</summary>
    private static byte[] ExtractBytes(Gst.Buffer buffer)
    {
        if (!buffer.Map(out var mapInfo, MapFlags.Read))
        {
            throw new InvalidOperationException("Gst.Buffer.Map(Read) returned false — cannot copy DASH chunk bytes.");
        }
        try
        {
            var size = (int)mapInfo.Size;
            if (size <= 0 || mapInfo.DataPtr == IntPtr.Zero)
            {
                return System.Array.Empty<byte>();
            }
            var bytes = new byte[size];
            Marshal.Copy(mapInfo.DataPtr, bytes, 0, size);
            return bytes;
        }
        finally
        {
            buffer.Unmap(mapInfo);
        }
    }

    /// <summary>
    /// Read the 4-byte ASCII box name at <paramref name="offset"/>+4. ISO/IEC 14496-12
    /// box format: [4 bytes big-endian size][4 bytes ASCII type][...payload]. Returns
    /// empty string when the buffer is too short.
    /// </summary>
    private static string ReadBoxNameAt(byte[] buffer, int offset)
    {
        if (buffer.Length < offset + 8) return string.Empty;
        return Encoding.ASCII.GetString(buffer, offset + 4, 4);
    }

    /// <summary>Read the 4-byte big-endian box size at <paramref name="offset"/>. Returns 0 if the buffer is too short.</summary>
    private static int ReadBoxSize(byte[] buffer, int offset)
    {
        if (buffer.Length < offset + 4) return 0;
        return (buffer[offset] << 24) | (buffer[offset + 1] << 16) | (buffer[offset + 2] << 8) | buffer[offset + 3];
    }


    /// <summary>
    /// Install a one-shot downstream-event probe on the audio Representation's
    /// <c>capsfilter.sink</c> that watches for the first CAPS event and harvests the
    /// <c>channels</c> field, refreshing the MPD's <c>&lt;AudioChannelConfiguration&gt;</c>
    /// via <see cref="MpdWriter.RefineRepresentationFacts"/>.
    ///
    /// <para>
    /// <b>Why this is necessary.</b> The SDP rtpmap for <c>MPEG4-GENERIC</c> (RFC 3640)
    /// carries only clock-rate, never channels — channel layout lives inside the AAC
    /// AudioSpecificConfig which travels as the <c>fmtp config=</c> hex blob.
    /// <see cref="AacAudioSpecificConfig.TryReadChannelCount"/> covers the happy path
    /// (parses the config blob synchronously at no-more-pads). This probe is the
    /// fallback for external RTSP sources that either omit the <c>config</c> fmtp or
    /// emit <c>channel_configuration=0</c> (Program Config Element). Once <c>aacparse</c>
    /// has consumed the first AU it pushes its src caps with a resolved
    /// <c>channels=N</c> downstream — that CAPS event propagates through identity → tee
    /// → queue → capsfilter unchanged, and lands here.
    /// </para>
    ///
    /// <para>
    /// <b>One-shot via latch.</b> Caps may re-fire on stream renegotiations (rare on live
    /// RTSP but possible); we capture only the first non-null channels reading to avoid
    /// chasing transient mid-stream values. If the value later changes mid-session the
    /// MPD stays at the original count — a known Phase 2 limitation that mirrors the
    /// video DashCodecsRefined one-shot behaviour.
    /// </para>
    /// </summary>
    private void InstallAudioChannelsRefineProbe(Pad capsFilterSink, string repId)
    {
        var captured = 0;
        capsFilterSink.AddProbe(PadProbeType.EventDownstream, (pad, info) =>
        {
            var ev = info.Event;
            if (ev is null || ev.Type != EventType.Caps)
            {
                return PadProbeReturn.Ok;
            }
            // CAS latch — only the first thread reading caps wins. Probe stays installed
            // (returns Ok, not Remove) because removing inside a downstream-event probe
            // would race against any later non-CAPS events; the latch makes steady-state
            // cost a single Interlocked.Read per event, which is cheaper than the probe-
            // remove machinery.
            if (Interlocked.CompareExchange(ref captured, 1, 0) != 0)
            {
                return PadProbeReturn.Ok;
            }

            var caps = ev.ParseCaps();
            if (caps is null)
            {
                return PadProbeReturn.Ok;
            }
            var s = caps.GetStructure(0);
            if (s is null)
            {
                return PadProbeReturn.Ok;
            }
            if (!s.GetInt("channels", out var ch) || ch <= 0)
            {
                // Parser caps without a 'channels' field — extremely unusual for
                // aacparse/opusparse but we'd rather log and leave the MPD at its
                // null fallback than write a misleading value.
                _logger.LogWarning(
                    "Audio caps event for rep={Rep} had no usable 'channels' field (caps='{Caps}'); MPD will not advertise AudioChannelConfiguration for this representation.",
                    repId, caps.ToString() ?? "<null>");
                return PadProbeReturn.Ok;
            }

            _mpdWriter.RefineRepresentationFacts(
                repId: repId,
                width: null,
                height: null,
                sampleRate: null,
                channelCount: ch,
                bandwidth: null);

            _logger.Log(LogLevel.Information, DashAudioChannelsRefinedEvent,
                exception: null,
                state: (repId, ch),
                formatter: (st, _) => $"dash-audio-channels-refined · rep={st.Item1} channels={st.Item2}");

            return PadProbeReturn.Ok;
        });
    }

    /// <summary>
    /// DASH-only AAC fixup: one-shot downstream-event probe on the audio
    /// Representation's <c>capsfilter.src</c> pad that strips a backwards-compatible
    /// SBR sync extension from the AAC <c>AudioSpecificConfig</c> before the CAPS
    /// event reaches <c>cmafmux</c>.
    ///
    /// <para>
    /// <b>Why this is necessary.</b> <c>avenc_aac</c> (gst-libav wrapping ffmpeg
    /// <c>aacenc</c>) appends a 24-bit block after the standard 16-bit AAC LC ASC for
    /// multichannel content (channel_configuration ≥ 3 in observed cases):
    /// 11-bit <c>syncExtensionType=0x2B7</c> + 5-bit <c>extensionAudioObjectType=5</c>
    /// (SBR) + 1-bit <c>sbrPresentFlag=0</c>. This is "HE-AAC backwards-compatible
    /// signaling": the actual bitstream is still pure AAC LC, but the ASC declares
    /// HE-AAC-aware decoder capability. Chrome MSE strictly validates SourceBuffer
    /// init segments: when the codec string is <c>mp4a.40.2</c> (pure LC) but the
    /// ESDS contains the SBR sync extension, playback refuses to start. Comparison
    /// with a working reference (Soft Encoder commercial product, 4-channel AAC LC
    /// at 32 kHz) showed a 2-byte ASC vs avenc_aac's 5-byte ASC — identical AOT /
    /// SFI / channel_configuration in the first 16 bits, only differing in the
    /// trailing SBR signaling block. See memory
    /// <c>project_aac_4ch_chrome_unplayable</c>.
    /// </para>
    /// <para>
    /// <b>DASH-only scope.</b> Recording branches (matroskamux, mp4mux) tolerate the
    /// SBR-signaled ASC fine — the reference team also trims for DASH output only,
    /// leaving MKV/MP4 samples un-trimmed (operator confirmation, 2026-05-23).
    /// Centralising the trim on <c>aacparse.src</c> would needlessly diverge recorded
    /// bitstreams from the encoder's actual output. Hence this probe lives in
    /// <see cref="DashBranch"/> on the <c>capsfilter.src</c> pad — strictly upstream
    /// of <c>cmafmux</c>, strictly downstream of the tee that feeds the recording
    /// branch.
    /// </para>
    /// <para>
    /// <b>Behaviour.</b> One-shot via <c>Interlocked.CompareExchange</c>. On the
    /// first CAPS event: extract <c>codec_data</c>; if length &gt; 2 and AOT bits
    /// indicate AAC LC (value 2), truncate to 2 bytes; build a new caps with the
    /// trimmed buffer; drop the original event and push a fresh CAPS event
    /// downstream. Sticky-event semantics replace the stored caps on the pad so
    /// cmafmux's caps query and subsequent events see only the trimmed ASC. Streams
    /// with a clean 2-byte ASC (mono/stereo from avenc_aac, fdkaacenc at any channel
    /// count, or external RTSP sources that ship clean LC) fall through unchanged.
    /// </para>
    /// </summary>
    private void InstallAacAscTrimProbe(Pad capsFilterSrc, string repId)
    {
        var done = 0;
        capsFilterSrc.AddProbe(PadProbeType.EventDownstream, (pad, info) =>
        {
            var ev = info.Event;
            if (ev is null || ev.Type != EventType.Caps)
            {
                return PadProbeReturn.Ok;
            }
            if (Interlocked.CompareExchange(ref done, 1, 0) != 0)
            {
                // Either already processed, or this is our own re-pushed CAPS event
                // cycling through the sticky-event chain. Forward unchanged.
                return PadProbeReturn.Ok;
            }

            var caps = ev.ParseCaps();
            if (caps is null)
            {
                return PadProbeReturn.Ok;
            }
            var s = caps.GetStructure(0);
            if (s is null || !s.HasField("codec_data"))
            {
                // No codec_data → nothing to trim. Some MPEG4-GENERIC streams carry
                // ASC in-band rather than in caps; leave them untouched.
                return PadProbeReturn.Ok;
            }

            // Structure.GetValue returns a GLib.Value boxing the GstBuffer; .Val
            // exposes the managed wrapper.
            byte[]? original = null;
            using (var gv = s.GetValue("codec_data"))
            {
                if (gv.Val is not Gst.Buffer codecBuf)
                {
                    return PadProbeReturn.Ok;
                }
                if (!codecBuf.Map(out var map, MapFlags.Read))
                {
                    return PadProbeReturn.Ok;
                }
                try
                {
                    original = new byte[map.Size];
                    if (map.Size > 0 && map.DataPtr != IntPtr.Zero)
                    {
                        Marshal.Copy(map.DataPtr, original, 0, (int)map.Size);
                    }
                }
                finally
                {
                    codecBuf.Unmap(map);
                }
            }
            if (original is null || original.Length <= 2)
            {
                // ASC is already minimal — nothing to do.
                return PadProbeReturn.Ok;
            }

            // Verify AAC LC. AOT is the top 5 bits of byte 0: (byte0 >> 3) & 0x1F.
            // AOT=2 → AAC LC. Other AOTs are out of scope — truncating would corrupt
            // HE-AAC's SBR sample-rate re-signaling, USAC's UsacConfig, etc.
            var aot = (original[0] >> 3) & 0x1F;
            if (aot != 2)
            {
                return PadProbeReturn.Ok;
            }

            // Trim to the 2-byte AAC LC ASC. The discarded bytes are the SBR
            // backwards-compat block (0x2B7 marker + AOT=5 + sbrPresentFlag=0 + zero
            // padding), verified against avenc_aac output for channel_configuration=4
            // on 2026-05-23.
            var trimmed = new byte[] { original[0], original[1] };

            // Build new caps with the truncated codec_data. Caps inside an event are
            // read-only (transfer: none from gst_event_parse_caps), so we copy first.
            var newCaps = caps.Copy();
            var newStructure = newCaps.GetStructure(0);
            using (var trimmedBuf = new Gst.Buffer(trimmed))
            using (var newVal = new GLib.Value(trimmedBuf, "GstBuffer"))
            {
                newStructure.SetValue("codec_data", newVal);
            }

            // Drop the original CAPS event and push a fresh one downstream with the
            // trimmed codec_data. This exact wrapping (using on the Event, NO explicit
            // Dispose on newCaps) is the only variant verified to play mono in Chrome
            // (operator session 2026-05-23 11:18 + 11:24). Two well-intentioned
            // "cleaner" variants regressed mono playback on the same day:
            //   (a) `PushEvent(Event.NewCaps(newCaps)); newCaps.Dispose();` — anonymous
            //       Event wrapper + explicit newCaps Dispose. Hypothesis: the binding
            //       races Dispose order between Event and Caps, leaving cmafmux with a
            //       dangling caps reference even though no managed unref CRITICAL
            //       surfaces. Symptom: Chrome stalls in kSeeking pipeline_state with
            //       audio decoder selected and "has extra data: true" — i.e. init
            //       segment is parseable but the buffered range never reaches the
            //       seek_target.
            //   (b) `info.Event = Event.NewCaps(newCaps);` setter path — looked
            //       attractive (no transfer-full hand-off) but does NOT actually
            //       propagate the substituted event to downstream peers via the sticky
            //       event chain. cmafmux receives the original 5-byte ASC; double
            //       CRITICAL on stop because both the original and replacement events
            //       leak their refs.
            // The variant below leaks newCaps (single ref, one-shot per session — GC
            // recovers eventually) and emits a single `gst_mini_object_unref
            // refcount=0 CRITICAL` during pipeline NULL transition on stop. Both are
            // cosmetic: data integrity verified via ffprobe (extradata_size=2,
            // channels=1, mp4a.40.2 — all correct), playback works in Chrome.
            using (var newEvent = Event.NewCaps(newCaps))
            {
                pad.PushEvent(newEvent);
            }

            _logger.Log(LogLevel.Information, DashAacAscTrimmedEvent,
                exception: null,
                state: (repId, original.Length, trimmed.Length),
                formatter: (st, _) =>
                    $"dash-aac-asc-trimmed · rep={st.Item1} ascBytes={st.Item2}→{st.Item3} (stripped SBR backwards-compat extension so Chrome MSE accepts mp4a.40.2)");

            // Drop the original CAPS event so only the trimmed one we pushed flows
            // downstream. Sticky-event semantics on the pad cache the pushed event
            // for all later peer queries.
            return PadProbeReturn.Drop;
        });
    }

    /// <summary>
    /// Resolve and create the <c>wwwroot/&lt;dash.root&gt;/</c> directory (the parent
    /// of all per-session folders); identical path-safety contract to
    /// <c>RecordingBranch.ResolveRoot</c>. Per-session subfolders are created in
    /// <see cref="Build"/> via <see cref="DashStorageLayout.GetSessionRoot"/>. Maps to
    /// <see cref="ErrorCodes.DashRootMissing"/> on failure.
    /// </summary>
    private static string ResolveDashRoot(string configRoot)
    {
        if (string.IsNullOrWhiteSpace(configRoot))
        {
            throw new DirectoryNotFoundException(
                $"Dash.Root is empty. Set a relative path under wwwroot/ (e.g. 'dash'). Maps to {ErrorCodes.DashRootMissing}.");
        }
        if (Path.IsPathRooted(configRoot))
        {
            throw new DirectoryNotFoundException(
                $"Dash.Root '{configRoot}' must be relative to wwwroot/, not absolute. Maps to {ErrorCodes.DashRootMissing}.");
        }
        var segments = configRoot.Split('/', '\\', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg == "..")
            {
                throw new DirectoryNotFoundException(
                    $"Dash.Root '{configRoot}' contains traversal segment '..'. Maps to {ErrorCodes.DashRootMissing}.");
            }
        }

        var wwwroot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "wwwroot"));
        var resolved = Path.GetFullPath(Path.Combine(wwwroot, configRoot));
        if (!resolved.StartsWith(wwwroot, StringComparison.OrdinalIgnoreCase))
        {
            throw new DirectoryNotFoundException(
                $"Dash.Root '{configRoot}' resolved outside wwwroot/. Maps to {ErrorCodes.DashRootMissing}.");
        }

        Directory.CreateDirectory(resolved);
        return resolved;
    }

    /// <summary>Per-Representation runtime state. Most fields are mutated only from the new-sample streaming thread (single-writer per stream).</summary>
    private sealed class DashRepStream
    {
        public required string RepId { get; init; }
        public required string Media { get; init; }
        public required string EncodingName { get; init; }
        public required Pad UpstreamSrc { get; init; }
        public required Pad MuxSink { get; init; }
        public required Element Mux { get; init; }
        public required AppSink AppSink { get; init; }
        public required string InitPath { get; init; }
        public required int FragmentDurationMs { get; init; }

        /// <summary>
        /// Completed when EOS reaches this rep's <see cref="AppSink"/> sink pad — i.e. cmafmux has
        /// flushed its final CMAF chunk and forwarded EOS downstream. Latched by a build-time probe
        /// (<see cref="DashBranch.InstallDrainLatch"/>) so it fires even for an upstream-initiated
        /// EOS that finalizes the rep before <see cref="DashBranch.StopAsync"/> runs (abrupt Source
        /// death; ADR-0047). StopAsync reads it to skip redundant EOS injection.
        /// </summary>
        public TaskCompletionSource DrainTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Last bucket index for which the writer issued <c>Directory.CreateDirectory</c>.
        /// Hot-path cache that skips the syscall on every segment open within the same
        /// bucket (~999 of every 1000 segments — see
        /// <see cref="DashStorageLayout.SegmentsPerBucket"/>). Null at session start
        /// (no bucket created yet); set by <c>OpenNextFragment</c> on every
        /// bucket-crossing.
        /// </summary>
        public long? LastBucketCreated { get; set; }

        /// <summary>Cumulative segment count — increments on every styp boundary; 1-based.</summary>
        public long NextSegmentNumber { get; set; } = 1;
        /// <summary>The segment number currently being written (matches the open FileStream + SegmentBuffer). 0 when no fragment is open yet.</summary>
        public long CurrentSegmentNumber { get; set; }
        /// <summary>FileStream open in append mode for the current segment; null when no fragment is open.</summary>
        public FileStream? CurrentFile { get; set; }
        /// <summary>Absolute disk path of the FileStream's target. Diagnostic only.</summary>
        public string? CurrentFilePath { get; set; }
        /// <summary>Live SegmentBuffer the appsink pushes chunks into. Null when no fragment is open.</summary>
        public SegmentBuffer? CurrentSegmentBuffer { get; set; }

        /// <summary>Latch: first ftyp-flagged buffer wrote init.mp4.</summary>
        public bool InitWritten { get; set; }
        /// <summary>Last segment number deleted from disk during retention pruning.</summary>
        public long FragmentDeleteWatermark { get; set; }

        // --- diagnostic-only fields (plan zippy-watching-hartmanis.md, 2026-05-25) ---
        // Stopwatch ticks (Stopwatch.GetTimestamp) of the previous finalize for this rep.
        // 0 = no fragment finalized yet. Used by FinalizePreviousFragment to compute the
        // inter-finalize gap, which spikes when the cmafmux→appsink→FileStream path stalls.
        public long LastFinalizeTimestamp { get; set; }
        // Stopwatch ticks of the first byte ever written for this rep — used as the anchor
        // for "sinceStartSec" in the heartbeat log.
        public long FirstWriteTimestamp { get; set; }
        // Stopwatch ticks of the most recent heartbeat emit — paced via HeartbeatIntervalMs.
        public long LastHeartbeatTimestamp { get; set; }
        // Cumulative byte count for all chunks (styp + continuation) written to this rep's
        // segments since session start. Cheap (long add) and gives the operator a sanity
        // figure in the heartbeat without scanning disk.
        public long BytesWrittenSession { get; set; }
        // Latch: the streaming-thread identity was logged once for this rep. Verifies the
        // architectural assumption that v0 and a0 cmafmux appsinks deliver on independent
        // threads (so a stall in one shouldn't stall the other) — counter-evidence from
        // 2026-05-25 had both reps freeze simultaneously, which this probe re-validates.
        public bool StreamThreadLogged { get; set; }
    }
}
