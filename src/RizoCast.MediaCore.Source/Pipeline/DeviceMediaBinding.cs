using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Gst;
using Gst.App;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Confidentiality;
using RizoCast.MediaCore.Source.Lifecycle;
using RizoCast.MediaCore.Source.Pipeline.Anonymize;
using GstBin = Gst.Bin;
using ValueTask = System.Threading.Tasks.ValueTask;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// Managed wiring for ONE virtual device's composition pipeline, where the pipeline is built and owned by
/// gst-rtsp-server's media factory
/// (<see href="../../../docs/adr/0044-multi-mount-rtsp-virtual-devices.md">ADR-0044</see> §5). The
/// composition topology (compositor + per-cell appsrc + deinterleave/interleave + encode + payloaders)
/// lives INSIDE the factory launch string (<see cref="DeviceLaunchBuilder.Build"/>); this class performs
/// the per-media steps a launch string cannot express:
/// <list type="number">
///   <item><description>acquire ONE <c>"compose"</c> refcount handle per distinct device source (ADR-0042
///     §3 — opens the producers so their <see cref="RawFanout"/>s emit frames);</description></item>
///   <item><description>register each cell/mic appsrc with its source's fan-out (zero-copy multi-reader,
///     ADR-0043 §Decision 1);</description></item>
///   <item><description>link the dynamic <c>deinterleave</c> mono pads onto the per-track
///     <c>interleave</c> sink slots in deterministic plan order (ADR-0043 §Decision 3).</description></item>
/// </list>
///
/// <para>
/// The pipeline is the factory media's element (<c>gst_rtsp_media_get_element</c>), already constructed +
/// driven to PLAYING by gst-rtsp-server — so this class never sets pipeline state. It only attaches managed
/// wiring on media-configure (<see cref="WireAndAcquire"/>) and releases it on media-unprepared
/// (<see cref="ReleaseAsync"/>). One binding instance per constructed media.
/// </para>
///
/// <para>
/// <b>Lifetime + double-release.</b> Created in the factory's <c>media-configure</c> callback, dropped in
/// <c>unprepared</c>. <see cref="ReleaseAsync"/> is CAS-guarded so a teardown race (explicit per-device
/// recycle vs gst-rtsp-server's own unprepare) releases the source handles exactly once.
/// </para>
/// </summary>
internal sealed class DeviceMediaBinding
{
    private static readonly EventId DeviceBindAcquireEvent = new(5710, "Device-media-acquire");
    private static readonly EventId DeviceBindFanoutEvent = new(5711, "Device-media-fanout-register");
    private static readonly EventId DeviceBindAudioLinkEvent = new(5712, "Device-media-audio-pad-link");
    private static readonly EventId DeviceBindReleaseEvent = new(5713, "Device-media-release");
    private static readonly EventId DeviceBindFaultEvent = new(5714, "Device-media-fault");
    private static readonly EventId DeviceBindProcessingEvent = new(5715, "Device-media-processing");
    private static readonly EventId DeviceBindOverlayEvent = new(5716, "Device-media-overlay");

    private readonly SourceConfig _config;
    private readonly VirtualDevice _device;
    private readonly ICapturePipelineHost _pipelineHost;
    private readonly ICaptureLifecycle _lifecycle;
    private readonly DeviceLevelsSnapshotStore _levelsStore;
    private readonly ILogger _logger;

    /// <summary>Per-distinct-source refcount handles (kind "compose"). Held for the media's lifetime; released on unprepare.</summary>
    private readonly List<IAsyncDisposable> _sourceHandles = new();

    /// <summary>Cell/mic appsrcs registered with their source fan-outs, paired with the fan-out so release can unregister symmetrically.</summary>
    private readonly List<(RawFanout Fanout, AppSrc AppSrc)> _registeredConsumers = new();

    /// <summary>
    /// Dynamic-pad wiring map (ADR-0043 §Decision 3): for each audio source, the member-queue sink
    /// <see cref="Pad"/> (<see cref="DeviceLaunchBuilder.TrackMemberQueueName"/>, statically linked into
    /// <c>il_t&lt;k&gt;.sink_&lt;m&gt;</c>) a given deinterleave src-pad ordinal must link to. The launch
    /// names interleave pads explicitly, so slot N = the Nth channel in source add-order deterministically
    /// — two sources feeding one track cannot scramble channels.
    /// </summary>
    private readonly Dictionary<string, Dictionary<int, Pad>> _audioPadTargets = new(StringComparer.Ordinal);

    /// <summary>Resolved member-queue sink pads, kept as GC roots for the media's lifetime.</summary>
    private readonly List<Pad> _memberQueueSinkPads = new();

    /// <summary>Deinterleave elements we subscribed pad-added on — kept as GC roots so the native callback target survives.</summary>
    private readonly List<Element> _deinterleaves = new();

    /// <summary>Burst-mix pump attached to the launch-declared track-0 pair when instrumentation burst is on (ADR-0057 (c)). Null = burst off. Disposed on release so the streaming-thread pump stops before the media reaches NULL.</summary>
    private BurstMixBridge? _burstBridge;

    /// <summary>Face-blur pump attached to the launch-declared <c>dev_blur_sink</c>/<c>dev_blur_src</c> pair when <c>processing.confidentiality.enabled</c> (ADR-0035 mechanics, device-anchored per ADR-0057 (c)). Null = blur off.</summary>
    private FaceBlurBridge? _blurBridge;

    /// <summary>Voice-anon pumps, one per audio track (ADR-0036 mechanics, per-track per ADR-0057 (c)), attached to the launch-declared <c>dev_va_sink_t&lt;k&gt;</c>/<c>dev_va_src_t&lt;k&gt;</c> pairs when <c>processing.audioPrivacy.enabled</c>. Empty = voice-anon off / video-only device.</summary>
    private readonly List<VoiceAnonymizerBridge> _voiceAnonBridges = new();

    /// <summary>Bus tap routing the launch-declared <c>dev_level_t&lt;k&gt;</c> messages into
    /// <see cref="DeviceLevelsSnapshotStore"/> (ADR-0057 (d) — device levels must work during plain
    /// RTSP playback with no preview open). Null for video-only devices. Non-consuming sync-message
    /// subscription, so it coexists with RtspServerHost's error/warning bus watch.</summary>
    private DeviceLevelTap? _levelTap;

    /// <summary>The ONE per-device timeline rebase (ADR-0060) shared by ALL this device's cell/mic appsrcs:
    /// the latch latches an offset every lane subtracts, so the device timeline starts near 0 (low latency)
    /// while relative A/V + video-video spacing is preserved. Per binding, so the RTSP media and the preview
    /// pipeline each get their own offset.</summary>
    private readonly DeviceRebaseState _rebaseState = new();

    /// <summary>Reference caps tagging the <c>ReferenceTimestampMeta</c> stamped with producer running-time
    /// (ADR-0060/0061). <c>timeoverlay time-mode=reference-timestamp</c> renders ONLY a meta whose reference
    /// caps are a subset of its <c>reference-timestamp-caps</c> property (default <c>timestamp/x-ntp</c>) — so
    /// this MUST equal <see cref="DeviceLaunchBuilder.ProducerTimeReferenceCaps"/> or the overlay renders
    /// zeros. Shared (immutable) across all bindings.</summary>
    private static readonly Caps ProducerTimeReference = Caps.FromString(DeviceLaunchBuilder.ProducerTimeReferenceCaps);

    /// <summary>The producer-time meta-stamp pump (<see cref="ProducerTimeStampBridge"/>) feeding the overlay —
    /// held for the media lifetime so it is quiesced/disposed on teardown. Null when the device has no overlay.</summary>
    private ProducerTimeStampBridge? _overlayMetaBridge;

    private int _released;

    /// <param name="config">Source config (encoder elements, working rate, split source pools).</param>
    /// <param name="device">The virtual device this media composites. Caller must have gated on <see cref="SourceConfigRunnability.CheckDeviceRunnability"/>.</param>
    /// <param name="pipelineHost">Provides each source's <see cref="RawFanout"/> (<see cref="ICapturePipelineHost.GetVideoFanout"/> / <see cref="ICapturePipelineHost.GetAudioFanout"/>).</param>
    /// <param name="lifecycle">Refcount controller — acquires the "compose" handle per distinct source (ADR-0042).</param>
    /// <param name="levelsStore">Device-levels latch the per-track level tap publishes into (ADR-0057 (d)).</param>
    /// <param name="logger">Borrowed host logger.</param>
    public DeviceMediaBinding(
        SourceConfig config,
        VirtualDevice device,
        ICapturePipelineHost pipelineHost,
        ICaptureLifecycle lifecycle,
        DeviceLevelsSnapshotStore levelsStore,
        ILogger logger)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _device = device ?? throw new ArgumentNullException(nameof(device));
        _pipelineHost = pipelineHost ?? throw new ArgumentNullException(nameof(pipelineHost));
        _lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
        _levelsStore = levelsStore ?? throw new ArgumentNullException(nameof(levelsStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>The device whose composition this binding wires (diagnostics / recycle matching).</summary>
    public VirtualDevice Device => _device;

    /// <summary>
    /// Wire the gst-rtsp-server-built composition <paramref name="pipeline"/> to its sources:
    /// acquire one <c>"compose"</c> handle per distinct source (SYNCHRONOUSLY — see remarks), register the
    /// cell/mic appsrcs with their fan-outs, and subscribe the deinterleave pad-added linkers. Must be called
    /// from the factory's media-configure callback BEFORE the media reaches PLAYING (so no pad-added fires
    /// before the handler is attached).
    ///
    /// <para>
    /// <b>Synchronous acquire.</b> media-configure fires on the gst-rtsp-server thread during media
    /// construction — NOT the GLib loop thread and NOT a path the producer-open state-change needs — so
    /// blocking here on <see cref="ICaptureLifecycle.AcquireAsync"/> (the bounded first-buffer wait) is
    /// deadlock-free. A device that reuses one source in M cells opens it ONCE (refcount keyed by sourceId,
    /// ADR-0011/0042).
    /// </para>
    /// </summary>
    /// <param name="pipeline">The factory media's top-level pipeline (from <c>gst_rtsp_media_get_element</c>).</param>
    /// <param name="cancellationToken">Cancels the source acquires.</param>
    /// <exception cref="InvalidOperationException">A source has no fan-out post-acquire (producer not up — lifecycle bug), or an element is missing by name.</exception>
    public void WireAndAcquire(GstBin pipeline, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        try
        {
            // 1) Acquire ONE "compose" handle per DISTINCT source the device uses (cells + mics). Opens the
            //    producers (ADR-0042 0→1) so their fan-outs emit frames. Source reuse across cells/devices →
            //    exactly one open (refcount by sourceId). VideoSourceIds/AudioSourceIds per ADR-0057 (e).
            var distinctSources = _device.VideoSourceIds
                .Concat(_device.AudioSourceIds)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            // Parallel acquire (ADR-0059 §parallel-open): start EVERY source's acquire at once so producers
            // open concurrently (the lifecycle runs the slow PLAYING/first-buffer wait off its gate) — N
            // sources cost ~max(open) not ~sum(open). anchorId names this device's hold on each source.
            var acquireTasks = distinctSources
                .Select(id => _lifecycle.AcquireAsync(
                    id, "compose", $"device-{_device.Name}-src-{id}", cancellationToken))
                .ToList();
            try
            {
                // Block once on all acquires. This thread is the gst-rtsp-server media-configure thread (or
                // an ASP.NET request thread for preview) — NEVER the GLib loop, so the bounded waits are
                // deadlock-free.
                System.Threading.Tasks.Task.WhenAll(acquireTasks).GetAwaiter().GetResult();
            }
            finally
            {
                // Collect handles from the acquires that SUCCEEDED — even if a sibling threw — so the catch
                // block's ReleaseAsync releases them (no leaked source holds on partial failure).
                for (var i = 0; i < acquireTasks.Count; i++)
                {
                    if (!acquireTasks[i].IsCompletedSuccessfully)
                    {
                        continue;
                    }
                    _sourceHandles.Add(acquireTasks[i].Result);
                    _logger.Log(LogLevel.Information, DeviceBindAcquireEvent, exception: null,
                        state: (Name: _device.Name, sourceId: distinctSources[i]),
                        formatter: (s, _) => $"device-media-acquire · device={s.Name} source={s.sourceId} (compose handle held)");
                }
            }

            // 2) Register each cell/mic appsrc with its source's RawFanout (zero-copy frame delivery).
            RegisterCellAndMicAppsrcs(pipeline);

            // 3) Wire the dynamic deinterleave→interleave audio pads BEFORE PLAYING.
            var plan = WireAudioDynamicPads(pipeline);

            // 4) Attach the per-device processing pumps to their launch-declared bridge pairs
            //    (ADR-0057 (c)): face blur on the composited canvas, voice-anon per audio track,
            //    burst in track 0. All BEFORE PLAYING so no appsink ever emits a sample without a
            //    subscribed handler. Construction order is irrelevant (independent pairs); each
            //    method gates on the same config condition its launch declaration used.
            WireFaceBlurBridge(pipeline);
            WireVoiceAnonBridges(pipeline, plan);
            WireBurstBridge(pipeline, plan);

            // 5) Stamp the producer-time reference on each composited frame so the diagnostic overlay
            //    reads ONE timeline across preview + every RTSP client of the device (ADR-0060 Option-A).
            WireProducerTimeOverlay(pipeline);

            // NOTE: the level tap (ADR-0057 (d)) is NOT attached here — see AttachLevelTap. This configure
            // callback fires BEFORE the media's bin is parented into the server's pipeline; gst_bin_add
            // later REPLACES the bin's bus, so a tap subscribed now would sit on an orphaned bus. The host
            // attaches the tap on the media's `prepared` signal; DevicePreviewHost attaches right after
            // wiring (its standalone pipeline's bus is never re-parented).
            LogProcessingSnapshot();
        }
        catch
        {
            // Self-clean partial state synchronously so a failed wire doesn't leak source acquires /
            // registrations: release what was acquired so far BEFORE propagating the throw, so cleanup is
            // observed (logged) rather than an unrooted fire-and-forget. Releasing "compose" handles only
            // arms each source's grace timer (non-blocking). The CAS in ReleaseAsync makes the caller's own
            // table-path release (the binding is registered with the MountEntry before wiring) idempotent.
            ReleaseAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    /// <summary>
    /// Attach the device-levels bus tap (ADR-0057 (d)) — routes the per-track <c>dev_level_t&lt;k&gt;</c>
    /// bus messages into <see cref="DeviceLevelsSnapshotStore"/> so <c>GET /api/devices/{name}/levels</c>
    /// works during plain RTSP playback with no preview open. Sync-message subscription — non-consuming,
    /// so it never steals messages from RtspServerHost's error/warning watch. Video-only devices declare
    /// no level elements → no-op.
    ///
    /// <para>
    /// <b>Why a separate post-wire step.</b> The bus from <paramref name="pipeline"/><c>.Bus</c> is only
    /// stable once the bin's parentage is final: gst-rtsp-server parents the factory-built bin into its
    /// own pipeline at PREPARE, which REPLACES the bin's bus — a tap subscribed at media-configure lands
    /// on the orphaned pre-parenting bus and never sees a message. The host calls this from the media's
    /// <c>prepared</c> signal (post-parenting); <see cref="DevicePreviewHost"/> calls it right after
    /// <see cref="WireAndAcquire"/> (standalone pipeline — bus never re-parented). Idempotent: repeated
    /// prepares re-point the tap; a released binding ignores the call.
    /// </para>
    /// </summary>
    public void AttachLevelTap(GstBin pipeline)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        if (_device.AudioSourceIds.Count == 0 || Volatile.Read(ref _released) != 0)
        {
            return; // Video-only device (no level elements), or already torn down (prepared/unprepared race).
        }
        _levelTap?.Dispose();
        _levelTap = new DeviceLevelTap(pipeline.Bus, _device.Name, _levelsStore, _logger);
    }

    private void RegisterCellAndMicAppsrcs(GstBin pipeline)
    {
        // Cells: one appsrc per cell, keyed by pad index (= position in VideoSourceIds, ADR-0057 (e)).
        // Same source in two cells → two appsrcs on that source's ONE fan-out = multi-reader broadcast
        // (ADR-0043 §Decision 1). An audio-only device (ADR-0058) has 0 video sources → this loop is
        // empty and only the mic appsrcs below are wired (symmetric to the producer's optional video
        // substream, ADR-0026).
        for (var i = 0; i < _device.VideoSourceIds.Count; i++)
        {
            RegisterAppsrc(pipeline, DeviceLaunchBuilder.CellAppSrcName(i), _device.VideoSourceIds[i], isAudio: false);
        }
        // Audio sources: one appsrc per DISTINCT source (the launch string declares distinct chains).
        foreach (var audioId in _device.AudioSourceIds.Distinct(StringComparer.Ordinal))
        {
            RegisterAppsrc(pipeline, DeviceLaunchBuilder.MicAppSrcName(audioId), audioId, isAudio: true);
        }

        // Tell the shared rebase state how many lanes to await before latching its offset (ADR-0060): it
        // drops buffers until EVERY lane has delivered its first, then anchors on the latest so cold-connect
        // lanes open in sync instead of the early lane leading. Count = all appsrcs just registered.
        _rebaseState.ExpectLanes(_registeredConsumers.Count);
    }

    /// <param name="isAudio">Which fan-out pool to resolve <paramref name="sourceId"/> in: ids are unique
    /// only within their pool (ADR-0057 (a)), so a cell MUST resolve the video fan-out and a mic the audio
    /// fan-out — a side-agnostic lookup could feed an audio appsrc video frames (caps mismatch).</param>
    private void RegisterAppsrc(GstBin pipeline, string appsrcName, string sourceId, bool isAudio)
    {
        var element = pipeline.GetByName(appsrcName)
            ?? throw new InvalidOperationException(
                $"Device '{_device.Name}' media: appsrc '{appsrcName}' not found in factory-built pipeline (launch/element-name mismatch).");
        var appsrc = (AppSrc)element;

        // The side-typed lookup returns null only if no producer is open for the source — but we just
        // acquired a "compose" handle, so it MUST be up. A null here is a real lifecycle bug; fail loud
        // rather than leaving an unfed appsrc that stalls the compositor.
        var fanout = (isAudio ? _pipelineHost.GetAudioFanout(sourceId) : _pipelineHost.GetVideoFanout(sourceId))
            ?? throw new InvalidOperationException(
                $"Device '{_device.Name}' media: source '{sourceId}' has no RawFanout after acquire — producer not open (lifecycle bug).");

        // Advertise the producer's negotiated raw caps on the appsrc. Without this the appsrc pushes
        // caps-less buffers and downstream cannot negotiate (a mic appsrc feeding deinterleave errors
        // `not-negotiated` at preroll). The producer is open, so its fan-out appsink has negotiated caps.
        using (var caps = fanout.NegotiatedCaps)
        {
            if (caps is not null)
            {
                appsrc.Caps = caps;
            }
            else
            {
                _logger.LogWarning(
                    "device '{Device}' media: fan-out for source '{Source}' has no negotiated caps yet — appsrc '{AppSrc}' left caps-less (may fail preroll).",
                    _device.Name, sourceId, appsrcName);
            }
        }

        // Register WITH this device's shared rebase state (ADR-0060): every cell/mic appsrc of the device
        // shares the SAME instance, so the whole device timeline rebases by one offset and stays in sync.
        fanout.RegisterConsumer(appsrc, _rebaseState);
        _registeredConsumers.Add((fanout, appsrc));
        _logger.Log(LogLevel.Debug, DeviceBindFanoutEvent, exception: null,
            state: (_device.Name, sourceId, appsrcName),
            formatter: (s, _) => $"device-media-fanout-register · device={s.Name} source={s.sourceId} appsrc={s.appsrcName}");
    }

    /// <summary>
    /// Precompute the deinterleave-pad → member-queue-sink map from the audio plan and subscribe each
    /// <c>deinterleave</c>'s pad-added (ADR-0043 §Decision 3). The queues + their <c>il_t&lt;k&gt;.sink_&lt;m&gt;</c>
    /// links are STATIC in the launch (the queue is load-bearing — it breaks the collectpads preroll
    /// deadlock, see <c>DeviceLaunchBuilder.AppendTrackMemberQueues</c>); only the deinterleave mono pads
    /// are dynamic. Returns the audio plan (empty for a video-only device) so the caller can attach
    /// per-track processing pumps without recomputing it.
    /// </summary>
    private IReadOnlyList<DeviceLaunchBuilder.AudioTrackPlan> WireAudioDynamicPads(GstBin pipeline)
    {
        if (_device.AudioSourceIds.Count == 0)
        {
            return []; // Video-only device — no audio chains to wire.
        }

        var plan = DeviceLaunchBuilder.PlanAudioTracks(_config, _device);

        foreach (var track in plan)
        {
            for (var m = 0; m < track.Members.Count; m++)
            {
                var member = track.Members[m];
                if (!_audioPadTargets.TryGetValue(member.SourceId, out var byChannel))
                {
                    byChannel = new Dictionary<int, Pad>();
                    _audioPadTargets[member.SourceId] = byChannel;
                }
                // Resolve the member's launch-declared decoupling queue; its static sink pad is the
                // dynamic-link target (the queue's src is already statically linked into il_t<k>.sink_<m>).
                var queueName = DeviceLaunchBuilder.TrackMemberQueueName(track.TrackIndex, m);
                var queue = pipeline.GetByName(queueName)
                    ?? throw new InvalidOperationException(
                        $"Device '{_device.Name}' media: member queue '{queueName}' not found in factory-built pipeline (launch/plan drift).");
                var sinkPad = queue.GetStaticPad("sink")
                    ?? throw new InvalidOperationException($"member queue '{queueName}' has no sink pad (device '{_device.Name}').");
                _memberQueueSinkPads.Add(sinkPad); // GC-root for the media lifetime.
                byChannel[member.ChannelIndex] = sinkPad;
            }
        }

        // Subscribe pad-added on each distinct audio source's deinterleave. Root the element so the native
        // callback target survives for the media's lifetime (mirrors CaptureSourceFactory's pad-added rooting).
        foreach (var micId in _device.AudioSourceIds.Distinct(StringComparer.Ordinal))
        {
            var di = pipeline.GetByName(DeviceLaunchBuilder.DeinterleaveName(micId))
                ?? throw new InvalidOperationException(
                    $"Device '{_device.Name}' media: deinterleave '{DeviceLaunchBuilder.DeinterleaveName(micId)}' not found.");
            di.PadAdded += (_, args) => OnDeinterleavePadAdded(micId, args.NewPad);
            _deinterleaves.Add(di);
        }

        return plan;
    }

    /// <summary>
    /// Attach the <see cref="FaceBlurBridge"/> pump to the launch-declared <c>dev_blur_sink</c>/<c>dev_blur_src</c>
    /// pair when the device's confidentiality processing is enabled (ADR-0035 mechanics, device-anchored per
    /// ADR-0057 (c) — blur runs once on the composited output canvas; source-kind-agnostic, so devices
    /// containing desktop sources blur like any other — the Phase 9 restriction is lifted).
    ///
    /// <para>
    /// <b>Fail-fast (mount soft-fail).</b> The bridge ctor resolves the detector model asset under
    /// <c>{BaseDirectory}/models/</c> FIRST — a missing ONNX/Haar file throws here (message carries
    /// <c>pipeline_build_failed</c>, <see cref="FaceDetectorFactory"/>), so the mount fails loudly at
    /// media-configure instead of streaming an unblurred feed the operator asked privacy from. A missing
    /// pair element is a builder/binding gate drift bug — equally loud.
    /// </para>
    /// </summary>
    private void WireFaceBlurBridge(GstBin pipeline)
    {
        var confidentiality = _device.Processing?.Confidentiality;
        if (confidentiality is not { Enabled: true })
        {
            return; // Blur off — no pair declared in the launch.
        }

        var sink = (AppSink?)pipeline.GetByName(DeviceLaunchBuilder.BlurSinkName)
            ?? throw new InvalidOperationException(
                $"Device '{_device.Name}' media: blur appsink '{DeviceLaunchBuilder.BlurSinkName}' not found (launch/binding gate drift).");
        var src = (AppSrc?)pipeline.GetByName(DeviceLaunchBuilder.BlurSrcName)
            ?? throw new InvalidOperationException(
                $"Device '{_device.Name}' media: blur appsrc '{DeviceLaunchBuilder.BlurSrcName}' not found (launch/binding gate drift).");

        // Canvas dimensions come from the device output (the launch bridge caps pin BGR at exactly
        // this W×H); fps is irrelevant to the pump (PTS is copied verbatim).
        _blurBridge = new FaceBlurBridge(_device.Output.Width, _device.Output.Height, confidentiality, _logger, sink, src);
    }

    /// <summary>
    /// Attach one <see cref="VoiceAnonymizerBridge"/> pump per audio track to the launch-declared
    /// <c>dev_va_sink_t&lt;k&gt;</c>/<c>dev_va_src_t&lt;k&gt;</c> pairs when the device's audio privacy is
    /// enabled (ADR-0036 mechanics, per-track per ADR-0057 (c) — McAdams processes channels
    /// independently, so per-track placement anonymizes the whole device audio). Bad DSP params throw
    /// from the bridge ctor (<c>pipeline_build_failed</c> semantics — loud mount soft-fail, ADR-0036).
    /// </summary>
    private void WireVoiceAnonBridges(GstBin pipeline, IReadOnlyList<DeviceLaunchBuilder.AudioTrackPlan> plan)
    {
        var audioPrivacy = _device.Processing?.AudioPrivacy;
        if (audioPrivacy is not { Enabled: true } || plan.Count == 0)
        {
            return; // Voice-anon off / video-only device — no pairs declared.
        }

        foreach (var track in plan)
        {
            var sink = (AppSink?)pipeline.GetByName(DeviceLaunchBuilder.VoiceAnonSinkName(track.TrackIndex))
                ?? throw new InvalidOperationException(
                    $"Device '{_device.Name}' media: voice-anon appsink '{DeviceLaunchBuilder.VoiceAnonSinkName(track.TrackIndex)}' not found (launch/binding gate drift).");
            var src = (AppSrc?)pipeline.GetByName(DeviceLaunchBuilder.VoiceAnonSrcName(track.TrackIndex))
                ?? throw new InvalidOperationException(
                    $"Device '{_device.Name}' media: voice-anon appsrc '{DeviceLaunchBuilder.VoiceAnonSrcName(track.TrackIndex)}' not found (launch/binding gate drift).");

            // The track's PCM shape: F32LE at the constant 48 kHz working rate (the launch bridge caps
            // pin it), channel count from the plan's ≤4-ch chunk — mirrors the burst-bridge format.
            var format = new AudioFormat
            {
                SampleRate = Encoding.AudioPathRates.WorkingRate,
                ChannelCount = track.ChannelCount,
                SampleFormat = SampleFormat.F32Le,
            };
            _voiceAnonBridges.Add(new VoiceAnonymizerBridge(format, audioPrivacy, _logger, sink, src));
        }
    }

    /// <summary>
    /// Pin the overlay's <c>reference-timestamp-caps</c> and attach the <see cref="ProducerTimeStampBridge"/>
    /// that stamps each composited frame, just upstream of <c>dev_overlay_time</c>, with a
    /// <c>ReferenceTimestampMeta</c> carrying the SHARED producer running-time (ADR-0059) =
    /// <c>device-rebased PTS + this device's rebase offset</c> (ADR-0060). The launch sets <c>timeoverlay
    /// time-mode=reference-timestamp</c>, so the overlay renders that meta — and because every device
    /// pipeline (preview + the shared RTSP media) rebases the SAME producer stream, the reconstructed
    /// producer-time is IDENTICAL across them, where per-pipeline buffer-time would diverge.
    ///
    /// <para>
    /// <b>Why a bridge, not a pad probe.</b> The meta needs a WRITABLE buffer, but the post-compositor frame
    /// is non-writable — GstVideoAggregator keeps a reference to its output, so the buffer has refcount &gt; 1
    /// and <c>gst_buffer_add_meta</c> would assert. gstreamer-sharp also cannot SWAP a probe buffer (its
    /// <c>PadProbeInfo</c> is marshalled by value). So the bridge pumps appsink→CopyRegion(+stamp)→appsrc and
    /// feeds the overlay a fresh writable clone (ADR-0061). The overlay default <c>reference-timestamp-caps</c>
    /// is <c>timestamp/x-ntp</c> (never matches → zeros), so it is pinned here in managed code with the SAME
    /// Caps object the bridge stamps.
    /// </para>
    ///
    /// <para>
    /// Gated on the same condition the launch uses; an audio-only (ADR-0058) device has no overlay and is
    /// skipped. A missing element under an enabled gate is a launch/binding drift bug — fail loud. Display
    /// only — PTS/DTS are copied verbatim, so latency, A/V sync and RTP timing are unchanged.
    /// </para>
    /// </summary>
    private void WireProducerTimeOverlay(GstBin pipeline)
    {
        if (_device.Processing?.Instrumentation?.Overlay.Enabled != true || _device.VideoSourceIds.Count == 0)
        {
            return; // No overlay element in the launch — nothing to stamp.
        }

        var overlay = pipeline.GetByName(DeviceLaunchBuilder.OverlayTimeName)
            ?? throw new InvalidOperationException(
                $"Device '{_device.Name}' media: overlay '{DeviceLaunchBuilder.OverlayTimeName}' not found (launch/binding gate drift).");

        // Pin reference-timestamp-caps in MANAGED code with the SAME Caps object the bridge stamps — see the
        // method summary (the element defaults to timestamp/x-ntp, which never matches → zeros, ADR-0061).
        overlay["reference-timestamp-caps"] = ProducerTimeReference;

        _logger.Log(LogLevel.Information, DeviceBindOverlayEvent, exception: null,
            state: (Device: _device.Name, TimeMode: overlay["time-mode"], RefCaps: overlay["reference-timestamp-caps"]?.ToString()),
            formatter: (s, _) => $"overlay-wired · device={s.Device} time-mode={s.TimeMode} reference-timestamp-caps={s.RefCaps}");

        // Attach the meta-stamp pump to the launch-declared appsink/appsrc pair sitting just upstream of the
        // overlay (produces the writable buffer the post-compositor frame cannot be).
        var sink = (AppSink?)pipeline.GetByName(DeviceLaunchBuilder.OverlayMetaSinkName)
            ?? throw new InvalidOperationException(
                $"Device '{_device.Name}' media: overlay-meta appsink '{DeviceLaunchBuilder.OverlayMetaSinkName}' not found (launch/binding gate drift).");
        var src = (AppSrc?)pipeline.GetByName(DeviceLaunchBuilder.OverlayMetaSrcName)
            ?? throw new InvalidOperationException(
                $"Device '{_device.Name}' media: overlay-meta appsrc '{DeviceLaunchBuilder.OverlayMetaSrcName}' not found (launch/binding gate drift).");
        _overlayMetaBridge = new ProducerTimeStampBridge(_device.Name, _rebaseState, ProducerTimeReference, _logger, sink, src);
    }

    /// <summary>One per-device log line summarizing which processing stages are active on this media — gate evidence reads it to confirm the launch/binding gates agree.</summary>
    private void LogProcessingSnapshot()
    {
        var burst = _device.Processing?.Instrumentation?.Burst;
        _logger.Log(LogLevel.Information, DeviceBindProcessingEvent, exception: null,
            state: (Device: _device.Name,
                Blur: _blurBridge is not null,
                Overlay: _device.Processing?.Instrumentation?.Overlay.Enabled == true,
                VoiceAnonTracks: _voiceAnonBridges.Count,
                Burst: _burstBridge is not null,
                BurstIntervalSec: burst?.IntervalSec ?? 0),
            formatter: (s, _) =>
                $"device-media-processing · device={s.Device} blur={s.Blur} overlay={s.Overlay} voiceAnonTracks={s.VoiceAnonTracks} burst={s.Burst} burstIntervalSec={s.BurstIntervalSec}");
    }

    /// <summary>
    /// Attach the <see cref="BurstMixBridge"/> pump to the launch-declared appsink/appsrc pair in audio
    /// track 0 when the device's instrumentation burst is enabled (ADR-0056 mechanics, device-anchored per
    /// ADR-0057 (c)). The launch string only declares the pair when the same gate holds
    /// (<see cref="DeviceLaunchBuilder"/>), so a missing element here is a builder/binding drift bug —
    /// fail loud rather than streaming a silently burst-less track the operator asked diagnostics from.
    /// </summary>
    private void WireBurstBridge(GstBin pipeline, IReadOnlyList<DeviceLaunchBuilder.AudioTrackPlan> plan)
    {
        var burst = _device.Processing?.Instrumentation?.Burst;
        if (burst is not { Enabled: true, IntervalSec: > 0 } || plan.Count == 0)
        {
            return; // Burst off (or degenerate IntervalSec=0) / video-only device — no pair declared.
        }

        var sink = (AppSink?)pipeline.GetByName(DeviceLaunchBuilder.BurstSinkName(0))
            ?? throw new InvalidOperationException(
                $"Device '{_device.Name}' media: burst appsink '{DeviceLaunchBuilder.BurstSinkName(0)}' not found (launch/binding gate drift).");
        var src = (AppSrc?)pipeline.GetByName(DeviceLaunchBuilder.BurstSrcName(0))
            ?? throw new InvalidOperationException(
                $"Device '{_device.Name}' media: burst appsrc '{DeviceLaunchBuilder.BurstSrcName(0)}' not found (launch/binding gate drift).");

        // Track 0's PCM shape: F32LE at the constant 48 kHz working rate (the launch bridge caps pin it),
        // channel count from the plan's first ≤4-ch chunk.
        var format = new AudioFormat
        {
            SampleRate = Encoding.AudioPathRates.WorkingRate,
            ChannelCount = plan[0].ChannelCount,
            SampleFormat = SampleFormat.F32Le,
        };
        _burstBridge = new BurstMixBridge(format, burst.IntervalSec, _rebaseState, _logger, sink, src);
    }

    /// <summary>
    /// <c>pad-added</c> handler for a mic's <c>deinterleave</c>: the new mono <c>src_N</c> pad is linked into the
    /// pre-requested <c>interleave</c> sink slot the plan assigned (mic, N). Fires on the GLib streaming thread.
    /// Best-effort: an unmapped channel is left unlinked + logged rather than crashing the streaming thread.
    /// </summary>
    private void OnDeinterleavePadAdded(string micId, Pad newPad)
    {
        try
        {
            if (newPad is null)
            {
                return;
            }
            var padName = newPad.Name;
            var channelIndex = ParseSrcPadOrdinal(padName);
            if (channelIndex < 0
                || !_audioPadTargets.TryGetValue(micId, out var byChannel)
                || !byChannel.TryGetValue(channelIndex, out var sinkPad))
            {
                _logger.Log(LogLevel.Warning, DeviceBindAudioLinkEvent, exception: null,
                    state: (_device.Name, micId, padName),
                    formatter: (s, _) => $"device-media-audio-pad-unmapped · device={s.Name} mic={s.micId} pad={s.padName} — left unlinked");
                return;
            }

            var linkRet = newPad.Link(sinkPad);
            if (linkRet != PadLinkReturn.Ok)
            {
                _logger.Log(LogLevel.Error, DeviceBindAudioLinkEvent, exception: null,
                    state: (_device.Name, micId, padName, linkRet),
                    formatter: (s, _) => $"device-media-audio-pad-link-FAILED · device={s.Name} mic={s.micId} pad={s.padName} ret={s.linkRet}");
            }
            else
            {
                _logger.Log(LogLevel.Debug, DeviceBindAudioLinkEvent, exception: null,
                    state: (Device: _device.Name, Mic: micId, Pad: padName, Target: sinkPad.Name),
                    formatter: (s, _) => $"device-media-audio-pad-link · device={s.Device} mic={s.Mic} pad={s.Pad} → {s.Target}");
            }
        }
        catch (Exception ex)
        {
            _logger.Log(LogLevel.Error, DeviceBindFaultEvent,
                state: _device.Name, exception: ex, formatter: (n, e) => $"device-media-audio-pad-added threw · device={n} · {e?.Message}");
        }
    }

    /// <summary>Parse the trailing integer of a <c>deinterleave</c> mono src pad name (<c>src_3</c> → 3). Returns -1 if not parseable.</summary>
    private static int ParseSrcPadOrdinal(string? padName)
    {
        if (string.IsNullOrEmpty(padName))
        {
            return -1;
        }
        var underscore = padName.LastIndexOf('_');
        if (underscore < 0 || underscore + 1 >= padName.Length)
        {
            return -1;
        }
        return int.TryParse(padName.AsSpan(underscore + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? n
            : -1;
    }

    /// <summary>
    /// Quiesce all processing-bridge pumps WITHOUT releasing the binding: stops each pump and
    /// flushes/unblocks its <c>block=true</c> appsrc so no streaming thread is left pinned inside a blocked
    /// push when the owning pipeline transitions to NULL (bins NULL sinks first — a pinned appsink streaming
    /// thread deadlocks the transition and, on the RTSP path, wedges the mount for every subsequent client;
    /// see <see cref="BurstMixBridge.Quiesce"/>). Called from the media's <c>target-state</c>(NULL) hook
    /// (pre-NULL) on the RTSP path and from <see cref="ReleaseAsync"/> on every path. Idempotent.
    ///
    /// <para>
    /// Also detaches the level tap here: on the RTSP path <see cref="ReleaseAsync"/> runs on
    /// <c>unprepared</c> — POST-NULL — so disposing the tap there would leave its sync-message handler
    /// subscribed across the whole <c>SetState(NULL)</c>, firing against a tearing-down bus (forbidden by
    /// <see cref="DeviceLevelTap"/> §Ownership). The tap has no pump; <c>Dispose</c> only unsubscribes +
    /// rebalances sync emission (idempotent), so it IS the tap's quiesce.
    /// </para>
    /// </summary>
    public void QuiesceProcessing()
    {
        try
        {
            // Unsubscribe the level tap's bus handler BEFORE NULL (see method doc). Idempotent —
            // ReleaseAsync's own _levelTap?.Dispose() on the preview path / post-NULL is a no-op here.
            _levelTap?.Dispose();
            _blurBridge?.Quiesce();
            _overlayMetaBridge?.Quiesce();
            // Snapshot: ReleaseAsync (threadpool) clears the list; the snapshot + catch make a teardown
            // overlap harmless (Quiesce is idempotent).
            foreach (var voiceAnon in _voiceAnonBridges.ToArray())
            {
                voiceAnon.Quiesce();
            }
            _burstBridge?.Quiesce();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "device-media quiesce raced teardown · device={Device} — bridges already released", _device.Name);
        }
    }

    /// <summary>
    /// Push EOS into every registered composition appsrc (the cell + mic heads) so the media drains and any
    /// connected RTSP client gets a CLEAN end-of-stream. Used by the per-device recycle path: a config
    /// recycle is NOT a hardware fault, so no <see cref="RawFanout.SignalFault"/> cascade fires — without
    /// this the client is orphaned on the torn-down media. EOS flows cell/mic → compositor (all pads must
    /// EOS → forwards) → bridges → encoder → payloader → client, and idles the bridge pumps cleanly
    /// (contrast a forced NULL, which races a live pump). The caller defers quiesce+release one short window
    /// so this EOS reaches the client first. Best-effort: no-op once released; per-appsrc errors swallowed.
    /// </summary>
    public void SignalEndOfStream()
    {
        if (Volatile.Read(ref _released) != 0)
        {
            return; // Already releasing — UnregisterConsumer + media NULL will end the streams.
        }
        try
        {
            // Snapshot: ReleaseAsync (threadpool) may clear _registeredConsumers concurrently. EOS every
            // appsrc so the compositor (needs ALL sink pads EOS to forward) and the audio interleave both
            // reach EOS → the whole media EOSes.
            foreach (var (_, appsrc) in _registeredConsumers.ToArray())
            {
                try { appsrc.EndOfStream(); }
                catch { /* element may already be tearing down */ }
            }
        }
        catch { /* list raced a concurrent release — the release path ends the streams via unregister + NULL */ }
    }

    /// <summary>
    /// Release the binding: unregister the appsrcs from their fan-outs and release the per-source "compose"
    /// handles (last release of a source → 15 s grace, ADR-0011). The pipeline ELEMENTS are owned by
    /// gst-rtsp-server's media (driven to NULL on unprepare), so this never touches pipeline state — only
    /// managed registrations + refcount handles. <b>Idempotent</b> via CAS (an explicit per-device recycle
    /// and gst-rtsp-server's own unprepare can race).
    /// </summary>
    public async ValueTask ReleaseAsync()
    {
        if (Interlocked.CompareExchange(ref _released, 1, 0) != 0)
        {
            return;
        }

        // Teardown ordering is load-bearing (ADR-0028 bug class): stop ALL processing pumps FIRST, while
        // every Gst handle they may touch (appsink/appsrc, member-queue pads) is still GC-rooted by this
        // binding. Clearing the pad/handle collections before the pumps' callbacks have stopped would let
        // finalizers race a thread still dereferencing those wrappers. The level tap unsubscribes first so
        // no level message can race a half-released binding.
        _levelTap?.Dispose();
        _levelTap = null;
        _blurBridge?.Dispose();
        _blurBridge = null;
        _overlayMetaBridge?.Dispose();
        _overlayMetaBridge = null;
        foreach (var voiceAnon in _voiceAnonBridges)
        {
            voiceAnon.Dispose();
        }
        _voiceAnonBridges.Clear();
        _burstBridge?.Dispose();
        _burstBridge = null;

        // Unregister from the fan-outs so producers stop pushing into appsrcs whose pipeline is tearing down.
        foreach (var (fanout, appsrc) in _registeredConsumers)
        {
            try { fanout.UnregisterConsumer(appsrc); }
            catch { /* fan-out may itself be tearing down */ }
        }
        _registeredConsumers.Clear();

        // Release the per-source "compose" handles — last release of a source starts its 15 s grace (ADR-0011).
        foreach (var handle in _sourceHandles)
        {
            try { await handle.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "device-media source-handle release threw · device={Device}", _device.Name); }
        }
        _sourceHandles.Clear();
        _deinterleaves.Clear();
        _audioPadTargets.Clear();
        _memberQueueSinkPads.Clear();

        _logger.Log(LogLevel.Information, DeviceBindReleaseEvent, exception: null,
            state: _device.Name, formatter: (n, _) => $"device-media-release · device={n} (compose handles released → 15s grace per source)");
    }
}
