using System;
using System.Collections.Generic;
using System.Threading;
using Gst;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Encoding;
using RizoCast.MediaCore.Source.Lifecycle;
using GstPipeline = Gst.Pipeline;
using Task = System.Threading.Tasks.Task;
using TaskCompletionSource = System.Threading.Tasks.TaskCompletionSource;
using ValueTask = System.Threading.Tasks.ValueTask;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// Real GStreamer-backed <see cref="ICapturePipelineHost"/> per ADR-0011 ref-counted shared-capture
/// lifecycle and ADR-0015 inter-element fan-out topology.
///
/// <para>
/// <b>Per-source producers (<see href="../../../docs/adr/0042-multi-source-capture-pool.md">ADR-0042</see>).</b>
/// One producer pipeline PER pool source, keyed by the composite <c>"v:"/"a:" + sourceId</c> in
/// <see cref="_producers"/> (ids are unique only WITHIN their pool per ADR-0057 (a), so the pool side
/// is part of the key). A video source's producer builds ONLY the video chain; an audio source's ONLY
/// the audio chain. The ADR-0023 audio-gated-by-first-video valve is moot per-source (it only aligned
/// audio against video inside ONE producer; A/V alignment now happens at the device compositor). The
/// compositor aligns lanes by buffer PTS, which only holds because every producer shares ONE clock +
/// ONE base-time (<see cref="ApplySharedClock"/>,
/// <see href="../../../docs/adr/0059-shared-clock-base-time-across-producers.md">ADR-0059</see>) —
/// independent base-times otherwise put video and audio PTS in different origins → a fixed
/// audio-leads-video skew.
/// </para>
///
/// <para>
/// <b>Producers emit RAW UNPROCESSED media (<see href="../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057 (c)</see>).</b>
/// Processing (face blur ADR-0035, voice anon ADR-0036, instrumentation ADR-0056) is applied per-device
/// at the composition output — NOT here. A source can feed a blurred device and an unblurred device
/// simultaneously, which is only possible when the producer stays raw.
/// </para>
///
/// <para>
/// <b>Topology (per source).</b> Video: <c>videoSrc → videoconvert → caps → tee</c>; audio:
/// <c>audioSrc → audioconvert → audioresample → caps → tee</c>. Tee branches: one <c>queue →
/// inter{video,audio}sink</c> per supported consumer kind (rtsp only — the preview kind died with the
/// per-source preview, ADR-0057 (d); device preview reads the compose fan-out) plus the compose fan-out
/// (ADR-0043). No producer-side level tap (levels measured post-processing in device pipelines,
/// ADR-0057 (d)); no ADR-0023 valve.
/// </para>
///
/// <para>
/// <b>Channel namespacing.</b> A per-source GUID prefix (resolved once via <see cref="HostIdFor"/>) names
/// each producer's inter channels, so they never collide across sources on the process-global inter
/// registry (ADR-0031 + ADR-0042).
/// </para>
/// </summary>
internal sealed class CapturePipelineHost : ICapturePipelineHost, IAsyncDisposable
{
    private static readonly EventId PipelineOpenStartEvent = new(5501, "Pipeline-open-start");
    private static readonly EventId PipelineOpenDoneEvent = new(5502, "Pipeline-open-done");
    private static readonly EventId PipelineOpenFailedEvent = new(5503, "Pipeline-open-failed");
    private static readonly EventId PipelineCloseEvent = new(5504, "Pipeline-close");
    private static readonly EventId BranchOpenEvent = new(5505, "Branch-open");
    private static readonly EventId BranchCloseEvent = new(5506, "Branch-close");
    private static readonly EventId BranchUnknownKindEvent = new(5507, "Branch-unknown-kind");
    private static readonly EventId ProducerFirstBufferEvent = new(5509, "Producer-first-buffer");

    /// <summary>15-second budget for producer PAUSED → PLAYING. Device init can take several seconds on
    /// marginal hardware (USB renegotiation, BT-HFP codec switch, Decklink/ASIO contention); 15 s leaves
    /// headroom while still surfacing genuinely-stuck hardware as a timeout.</summary>
    private static readonly TimeSpan ProducerStateChangeTimeout = TimeSpan.FromSeconds(15);

    /// <summary>5-second budget for the producer's first buffer past the inter-sink probe. Some devices
    /// (BT-HFP, MediaFoundation) need a beat after PLAYING; this fail-fasts on hardware that never emits.</summary>
    private static readonly TimeSpan ProducerFirstBufferTimeout = TimeSpan.FromSeconds(5);

    private readonly ICaptureConfigReader _config;
    private readonly CaptureSourceFactory _sourceFactory;
    private readonly ILogger<CapturePipelineHost> _hostLogger;

    private readonly object _gate = new();

    /// <summary>Open producers keyed by the composite <c>"v:"/"a:" + sourceId</c>
    /// (<see cref="VideoKey"/>/<see cref="AudioKey"/> — ids are unique only within their own pool,
    /// ADR-0057 (a), rework-plan Assumption 1). Guarded by <see cref="_gate"/>.</summary>
    private readonly Dictionary<string, ProducerEntry> _producers = new(StringComparer.Ordinal);

    /// <summary>
    /// STABLE per-source inter-channel GUID prefix, keyed by the composite <c>"v:"/"a:" + sourceId</c>.
    /// Generated once on first reference and reused for the host's lifetime — NOT per-open. The RTSP
    /// launch string is built at factory-mount time (before any producer is open), so
    /// <see cref="VideoChannelFor"/>/<see cref="AudioChannelFor"/> must resolve to the SAME channel name
    /// the producer later publishes on; a per-open GUID would desync the two and the inter src would never
    /// negotiate. NOT pruned on producer close — the id MUST survive a close/grace/reopen so the
    /// still-mounted RTSP factory keeps resolving the same channel. Guarded by <see cref="_gate"/>.
    /// </summary>
    private readonly Dictionary<string, string> _hostIdBySource = new(StringComparer.Ordinal);

    /// <summary>
    /// Process-shared monotonic clock that EVERY producer pipeline is forced onto (<see cref="ApplySharedClock"/>,
    /// <see href="../../../docs/adr/0059-shared-clock-base-time-across-producers.md">ADR-0059</see>). Each pool
    /// source is its OWN pipeline; left to defaults each would reset its OWN <c>base_time</c> when IT reaches
    /// PLAYING. Producers open SEQUENTIALLY and cameras reach PLAYING seconds after a mic, so their running-time
    /// origins diverge by that stagger; <see cref="RawFanout"/> propagates buffer PTS preserving cross-source
    /// spacing, and the per-device rebase (ADR-0060) subtracts ONE offset across all of a device's lanes — it
    /// shifts the origin but CANNOT remove a cross-source divergence (which is why the shared clock is required).
    /// That divergence became a fixed audio-leads-video skew at the RTSP client. One shared clock + one
    /// <see cref="_sharedBaseTime"/> re-anchors all producers to one origin so cross-source PTS are comparable.
    /// <para>Obtained LAZILY (first <see cref="ApplySharedClock"/>), NOT in a field initializer:
    /// <c>SystemClock.Obtain()</c> P/Invokes <c>gstreamer-1.0-0.dll</c>, and this singleton is constructed during
    /// the host's up-front <c>IHostedService</c> construction phase — BEFORE <c>SourceBootstrapHostedService.StartAsync</c>
    /// runs <c>GstRuntime.EnsureInitialized</c> (which prepends the bundled <c>runtime\bin</c> to PATH). A field
    /// initializer therefore loaded the native DLL before PATH was configured, which threw <c>DllNotFoundException</c>
    /// when the host was launched WITHOUT run.bat seeding PATH (i.e. as a Windows Service via sc.exe). Deferring to
    /// producer-open keeps the native touch strictly after <c>EnsureInitialized</c>.</para></summary>
    private Clock? _sharedClock;

    /// <summary>The single <c>base_time</c> stamped on every producer pipeline (ADR-0059). Anchored ONCE — to
    /// the shared clock's time when the FIRST producer opens — and reused for the host's lifetime so a later
    /// producer (grace reopen, late mount) still shares the original origin. Guarded by <see cref="_clockGate"/>;
    /// <see cref="_baseTimeAnchored"/> distinguishes "not yet set" from a legitimately-zero reading.</summary>
    private ulong _sharedBaseTime;
    private bool _baseTimeAnchored;
    private readonly object _clockGate = new();

    /// <summary>
    /// Serialises the FAST build phase of a producer open (element creation, linking, GSignal subscription)
    /// so it never runs concurrently across producers — the SLOW drive (PLAYING + first-buffer wait) runs
    /// WITHOUT it so distinct producers' drives overlap (ADR-0059 §parallel-open). gstreamer-sharp's
    /// signal-closure / GLib.Object-wrapper registration is NOT thread-safe across concurrent construction:
    /// building two producers at once corrupted the closure table → intermittent
    /// <c>SignalClosure.MarshalCallback</c> NRE when the fan-out appsink's <c>new-sample</c> fired. Holding
    /// the lock only over construction keeps the parallel-open win while removing that race.
    /// </summary>
    private readonly SemaphoreSlim _buildLock = new(1, 1);

    public CapturePipelineHost(
        ICaptureConfigReader config,
        CaptureSourceFactory sourceFactory,
        ILogger<CapturePipelineHost> hostLogger)
    {
        _config = config;
        _sourceFactory = sourceFactory;
        _hostLogger = hostLogger;
    }

    /// <summary>
    /// Consumer kinds for which a producer builds dedicated inter-sink branches at open. Per ADR-0031 each
    /// kind owns its own inter channel so multiple kinds attach independently without the multi-reader
    /// deadlock of sharing one inter sink. Only <c>rtsp</c> remains — the <c>preview</c> kind died with the
    /// per-source MJPEG endpoint (ADR-0057 (d)); device preview reads the compose fan-out instead.
    /// </summary>
    private static readonly string[] SupportedConsumerKinds = { "rtsp" };

    /// <summary>Composite producer-map key for a VIDEO-pool source. Pool ids are unique only within
    /// their own pool (ADR-0057 (a)), so the side prefix disambiguates a cross-pool id collision —
    /// without it an audio producer could silently overwrite a video producer in <see cref="_producers"/>.</summary>
    private static string VideoKey(string sourceId) => "v:" + sourceId;

    /// <summary>Audio-pool counterpart of <see cref="VideoKey"/>.</summary>
    private static string AudioKey(string sourceId) => "a:" + sourceId;

    /// <inheritdoc />
    public string VideoChannelFor(string sourceId, string consumerKind)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceId);
        // STABLE per-source prefix — resolved independent of whether the producer is open, because the
        // RTSP launch string is built at mount time before any producer exists (see _hostIdBySource doc).
        // Keyed by the VIDEO composite key so it matches what OpenProducerAsync resolves for this id.
        return $"cam_{HostIdFor(VideoKey(sourceId))}_video_{consumerKind}";
    }

    /// <inheritdoc />
    public string AudioChannelFor(string sourceId, string consumerKind)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceId);
        return $"cam_{HostIdFor(AudioKey(sourceId))}_audio_{consumerKind}";
    }

    /// <inheritdoc />
    public RawFanout? GetVideoFanout(string sourceId)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceId);
        // Same gate that guards _producers (no half-published entry observed). Probes ONLY the video
        // composite key: the same id may also name a mic (ADR-0057 (a)), and a cross-pool fallback would
        // hand a video fan-out to an audio binding (caps mismatch).
        lock (_gate)
        {
            return _producers.TryGetValue(VideoKey(sourceId), out var entry) ? entry.Fanout : null;
        }
    }

    /// <inheritdoc />
    public RawFanout? GetAudioFanout(string sourceId)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceId);
        // Audio-pool counterpart of GetVideoFanout — see the WHY there for the side-typed split.
        lock (_gate)
        {
            return _producers.TryGetValue(AudioKey(sourceId), out var entry) ? entry.Fanout : null;
        }
    }

    /// <summary>Resolve (generate-once) the stable per-source channel prefix for a composite
    /// <c>"v:"/"a:" + sourceId</c> key. Guarded by <see cref="_gate"/>.</summary>
    private string HostIdFor(string producerKey)
    {
        lock (_gate)
        {
            if (!_hostIdBySource.TryGetValue(producerKey, out var hostId))
            {
                hostId = Guid.NewGuid().ToString("N")[..8];
                _hostIdBySource[producerKey] = hostId;
            }
            return hostId;
        }
    }

    /// <summary>
    /// Open the producer pipeline for <paramref name="sourceId"/> (ADR-0042). Resolves the pool
    /// source, branches on its kind, builds a SINGLE-kind chain (video-only or audio-only — no
    /// ADR-0023 valve), brings it to PLAYING, and publishes a <see cref="ProducerEntry"/> into
    /// <see cref="_producers"/>. An unresolved id throws <c>view_source_unresolved</c> loudly.
    /// </summary>
    public async Task OpenProducerAsync(string sourceId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceId);
        var cfg = _config.Current;

        // Resolve against the SPLIT pools (ADR-0057 (a)): video first, then audio. Ids are unique only
        // within their pool — a cross-pool collision resolves as video here, and the composite "v:"/"a:"
        // producer key keeps the maps side-explicit so the pools can't overwrite each other's entries.
        // A double-null means the id no longer exists in either pool — fail loud rather than NRE.
        VideoPoolSource? videoSource = ResolveVideoSource(cfg, sourceId);
        AudioPoolSource? audioSource = videoSource is null ? ResolveAudioSource(cfg, sourceId) : null;
        if (videoSource is null && audioSource is null)
        {
            throw new InvalidOperationException(
                $"{ErrorCodes.ViewSourceUnresolved}: OpenProducerAsync('{sourceId}') — no pool source with that id in either pool. "
                + "CaptureLifecycle ordering bug or the pool changed between gate and open.");
        }

        // Composite producer key + wire-token kind (JSON wire form so log greps match docs/api.md).
        var producerKey = videoSource is not null ? VideoKey(sourceId) : AudioKey(sourceId);
        var kindToken = videoSource is not null ? KindToken(videoSource.Kind) : KindToken(audioSource!.Kind);

        _hostLogger.Log(LogLevel.Information, PipelineOpenStartEvent,
            exception: null,
            state: (sourceId, kindToken, producerKey),
            formatter: (s, _) => $"producer-pipeline-open · source={s.Item1} · kind={s.Item2} · key={s.Item3}");

        // STABLE per-source channel prefix (ADR-0042) via HostIdFor, so the producer publishes on the
        // SAME channel name VideoChannelFor/AudioChannelFor returned at RTSP mount time.
        var hostId = HostIdFor(producerKey);

        try
        {
            ProducerEntry entry = videoSource is not null
                ? await OpenVideoProducerAsync(videoSource, sourceId, hostId, cancellationToken).ConfigureAwait(false)
                : await OpenAudioProducerAsync(audioSource!, sourceId, hostId, cancellationToken).ConfigureAwait(false);

            lock (_gate)
            {
                _producers[producerKey] = entry;
            }

            _hostLogger.Log(LogLevel.Information, PipelineOpenDoneEvent,
                exception: null,
                state: (sourceId, kindToken),
                formatter: (s, _) => $"producer-pipeline-open done · source={s.Item1} · kind={s.Item2}");
        }
        catch (Exception ex)
        {
            _hostLogger.Log(LogLevel.Error, PipelineOpenFailedEvent,
                exception: ex,
                state: sourceId,
                formatter: (s, _) => $"producer-pipeline-open FAILED · source={s}");
            throw;
        }
    }

    /// <summary>Resolve <paramref name="sourceId"/> in the video pool (first match — ids are not
    /// uniqueness-validated at save, ADR-0010).</summary>
    private static VideoPoolSource? ResolveVideoSource(SourceConfig cfg, string sourceId)
    {
        foreach (var s in cfg.VideoSources)
        {
            if (string.Equals(s.Id, sourceId, StringComparison.Ordinal)) return s;
        }
        return null;
    }

    /// <summary>Audio-pool counterpart of <see cref="ResolveVideoSource"/>.</summary>
    private static AudioPoolSource? ResolveAudioSource(SourceConfig cfg, string sourceId)
    {
        foreach (var s in cfg.AudioSources)
        {
            if (string.Equals(s.Id, sourceId, StringComparison.Ordinal)) return s;
        }
        return null;
    }

    /// <summary>JSON wire token for a video kind (matches the <c>[JsonStringEnumMemberName]</c> values on
    /// <see cref="VideoSourceKind"/>). Used in producer-open log payloads so host-smoke greps match the
    /// documented config tokens rather than C# enum names.</summary>
    private static string KindToken(VideoSourceKind kind) => kind switch
    {
        VideoSourceKind.LocalCapture => "local-capture",
        VideoSourceKind.IpCamera => "ipcamera",
        VideoSourceKind.Desktop => "desktop",
        VideoSourceKind.TestVideo => "test-video",
        _ => kind.ToString(), // unreachable for the closed enum; defensive for log-only use
    };

    /// <summary>Audio counterpart of <see cref="KindToken(VideoSourceKind)"/>.</summary>
    private static string KindToken(AudioSourceKind kind) => kind switch
    {
        AudioSourceKind.Mic => "mic",
        AudioSourceKind.TestAudio => "test-audio",
        _ => kind.ToString(),
    };

    /// <summary>
    /// Build a VIDEO-kind producer (ADR-0042 single-kind split). ONLY the video chain — no audio chain, no
    /// ADR-0023 valve. RAW and UNPROCESSED (ADR-0057 (c)): processing is applied per-device at the
    /// composition output, so one source can feed differently-processed devices simultaneously.
    /// </summary>
    private async Task<ProducerEntry> OpenVideoProducerAsync(
        VideoPoolSource source, string sourceId, string hostId, CancellationToken cancellationToken)
    {
        var sourceCleanups = new List<Action>();
        var sourceReadyHandlers = new List<Action>();
        GstPipeline? pipeline = null;
        // firstBufferTcs carries the FIRST buffer's PTS (producer running-time on the shared clock,
        // ADR-0059) for the diagnostic skew log: comparing a source's first-buffer running-time against
        // its sibling lanes quantifies how much a slow-to-start device shifts its own timeline. Diagnostic only.
        TaskCompletionSource<ulong>? firstBufferTcs = null;
        ulong firstBufferProbeId = 0;
        Pad? probedPad = null;
        RawFanout? fanout = null;
        // Build phase is serialised across producers (ADR-0059 §parallel-open); released before the slow
        // drive so drives overlap. Flag tracks ownership so the finally releases exactly once on a
        // build-phase throw (the success path releases manually before DriveToPlayingAsync).
        var buildLockHeld = false;
        await _buildLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        buildLockHeld = true;
        try
        {
            pipeline = new GstPipeline($"producer_{sourceId}");

            var videoSrc = _sourceFactory.CreateVideo(source);
            if (videoSrc.OnPipelineClosing is not null) sourceCleanups.Add(videoSrc.OnPipelineClosing);
            if (videoSrc.OnPipelineReady is not null) sourceReadyHandlers.Add(videoSrc.OnPipelineReady);
            var videoConvert = ElementFactory.Make("videoconvert", "video_pre_tee_convert")
                ?? throw new InvalidOperationException("Failed to create 'videoconvert'.");
            var videoCapsfilter = ElementFactory.Make("capsfilter", "video_caps")
                ?? throw new InvalidOperationException("Failed to create video 'capsfilter'.");
            videoCapsfilter.Prop("caps", videoSrc.CapsFilter);
            var videoTee = ElementFactory.Make("tee", "video_tee")
                ?? throw new InvalidOperationException("Failed to create video 'tee'.");

            pipeline.Add(videoSrc.Element, videoConvert, videoCapsfilter, videoTee);

            // Raw producer chain: src → convert → caps → tee (ADR-0057 (c) — no pre-tee bridges).
            if (!videoSrc.Element.Link(videoConvert)
                || !videoConvert.Link(videoCapsfilter)
                || !videoCapsfilter.Link(videoTee))
            {
                throw new InvalidOperationException("Producer video chain (src → convert → caps → tee) link failed.");
            }

            // Video → per-kind intervideosink branches (ADR-0031): one queue + intervideosink per
            // consumer kind, fanned out from videoTee, each with its own 1:1 inter surface (a single-sink
            // layout deadlocks when a second consumer kind starts its src against an already-running
            // first). First-buffer probe on the FIRST kind's sink only (all share the tee cadence); no
            // ADR-0023 audio gate (video-only producer), so the probe is a pure TCS pulse.
            for (var i = 0; i < SupportedConsumerKinds.Length; i++)
            {
                var kind = SupportedConsumerKinds[i];
                var videoInterQueue = ElementFactory.Make("queue", $"video_inter_queue_{kind}")
                    ?? throw new InvalidOperationException($"Failed to create 'queue' for video inter branch (kind={kind}).");
                videoInterQueue.Prop("leaky", 2);
                videoInterQueue.Prop("max-size-buffers", (uint)0);
                videoInterQueue.Prop("max-size-bytes", (uint)0);
                videoInterQueue.Prop("max-size-time", 200_000_000UL);
                var videoInterSink = ElementFactory.Make("intervideosink", $"video_inter_sink_{kind}")
                    ?? throw new InvalidOperationException("Failed to create 'intervideosink' — bundle whitelist gap (gstinter.dll missing).");
                // Per-source channel name (ADR-0042 + ADR-0031): cam_<hostId>_video_<kind>.
                videoInterSink.Prop("channel", $"cam_{hostId}_video_{kind}");
                videoInterSink.Prop("sync", false);
                videoInterSink.Prop("async", false);
                videoInterSink.Prop("max-lateness", -1L);
                videoInterSink.Prop("qos", false);
                pipeline.Add(videoInterQueue, videoInterSink);
                if (!videoInterQueue.Link(videoInterSink))
                {
                    throw new InvalidOperationException($"Producer video inter-sink link failed (kind={kind}).");
                }
                LinkTeeToBranch(videoTee, videoInterQueue, $"video_inter_{kind}");

                if (i == 0)
                {
                    firstBufferTcs = new TaskCompletionSource<ulong>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                    probedPad = videoInterSink.GetStaticPad("sink")
                        ?? throw new InvalidOperationException("intervideosink has no 'sink' pad — gstinter plugin broken?");
                    firstBufferProbeId = probedPad.AddProbe(PadProbeType.Buffer, (pad, info) =>
                    {
                        // Latch the first buffer's PTS (producer running-time) for the diagnostic skew log.
                        var firstPts = info.Buffer?.Pts ?? Constants.CLOCK_TIME_NONE;
                        firstBufferTcs.TrySetResult(firstPts);
                        return PadProbeReturn.Remove; // One-shot — fire once, remove self.
                    });
                }
            }

            // Compose fan-out branch (ADR-0043): a normal tee branch (queue → appsink), NOT a gst inter
            // element — no ADR-0031 late-join deadlock, safe to build at producer-open. Built for EVERY
            // producer even with zero consumers (a harmless dropping sink); device pipelines register
            // their appsrcs on it.
            fanout = new RawFanout(sourceId, _hostLogger);
            fanout.AddTo(pipeline);
            // Stop-pushing flag must fire before the producer NULLs (ADR-0043 §Decision 4 teardown ordering).
            sourceCleanups.Add(fanout.OnPipelineClosing);
            LinkTeeToBranch(videoTee, fanout.Head, "video_compose");

            // Construction complete — release the build lock so this producer's slow drive overlaps
            // other producers' drives (ADR-0059 §parallel-open).
            _buildLock.Release();
            buildLockHeld = false;

            // Ready handlers fire after PLAYING is confirmed, before the first-buffer wait — video sources
            // carry none today, but the order matches the audio path so a future gated video pump cannot
            // reintroduce the first-buffer deadlock (see DriveToPlayingAsync XML-doc).
            await DriveToPlayingAsync(pipeline, firstBufferTcs!, "video", cancellationToken,
                onPlayingConfirmed: () => FireReadyHandlers(sourceReadyHandlers)).ConfigureAwait(false);

            var entry = new ProducerEntry
            {
                SourceId = sourceId,
                Pipeline = pipeline,
                Fanout = fanout,
            };
            entry.SourceCleanups.AddRange(sourceCleanups);
            pipeline = null; // ownership transferred to the entry — finally block becomes a no-op.
            fanout = null;
            return entry;
        }
        finally
        {
            // Release the build lock if a build-phase throw skipped the manual release (the success path
            // and any throw AFTER DriveToPlayingAsync started already cleared the flag).
            if (buildLockHeld) _buildLock.Release();
            // Failure-path teardown. On success pipeline is nulled above so this is a no-op.
            // Remove the first-buffer probe ONLY if it has not already fired. The probe is one-shot
            // (returns PadProbeReturn.Remove), so on the success path it removed ITSELF; a second
            // RemoveProbe racing the native teardown on the streaming thread can surface as a GLib
            // signal-marshal NRE (seen under ADR-0059 §parallel-open concurrent opens). The TCS is
            // completed ONLY by the probe, so IsCompletedSuccessfully == "probe already self-removed".
            // On the failure path the probe is still installed, so we remove it.
            if (probedPad is not null && firstBufferProbeId != 0 && firstBufferTcs?.Task.IsCompletedSuccessfully != true)
            {
                try { probedPad.RemoveProbe(firstBufferProbeId); } catch { /* best-effort */ }
            }
            if (pipeline is not null)
            {
                // Stop out-of-band source threads (test-audio pump) before disposing the half-built
                // pipeline, same ordering CloseProducerAsync uses.
                foreach (var cleanup in sourceCleanups)
                {
                    try { cleanup(); } catch { /* best-effort */ }
                }
                try { pipeline.SetState(State.Null); } catch { /* logged above */ }
                pipeline.Dispose();
                try { fanout?.Dispose(); } catch { /* best-effort */ }
            }
        }
    }

    /// <summary>
    /// Build an AUDIO-kind producer (ADR-0042 single-kind split). ONLY the audio chain — no video chain,
    /// no ADR-0023 valve (audio publishes to its inter surface as soon as the producer reaches PLAYING).
    /// RAW and UNPROCESSED (ADR-0057 (c)): processing is applied per-track at the device composition
    /// output. No level tap either (ADR-0057 (d)): levels are measured POST-processing in the device
    /// pipelines, so a raw producer-side reading would be the wrong signal.
    /// </summary>
    private async Task<ProducerEntry> OpenAudioProducerAsync(
        AudioPoolSource source, string sourceId, string hostId, CancellationToken cancellationToken)
    {
        var sourceCleanups = new List<Action>();
        var sourceReadyHandlers = new List<Action>();
        GstPipeline? pipeline = null;
        // firstBufferTcs carries the FIRST buffer's PTS (producer running-time on the shared clock,
        // ADR-0059) for the diagnostic skew log: comparing a source's first-buffer running-time against
        // its sibling lanes quantifies how much a slow-to-start device shifts its own timeline. Diagnostic only.
        TaskCompletionSource<ulong>? firstBufferTcs = null;
        ulong firstBufferProbeId = 0;
        Pad? probedPad = null;
        RawFanout? fanout = null;
        // Build phase serialised across producers (ADR-0059 §parallel-open) — see the video producer.
        var buildLockHeld = false;
        await _buildLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        buildLockHeld = true;
        try
        {
            pipeline = new GstPipeline($"producer_{sourceId}");

            // Working sample rate: constant 48 kHz (ADR-0053 amended by ADR-0057 (f)) — producer
            // normalizes native capture to this rate and every device encoder encodes at it.
            var workingRate = AudioPathRates.WorkingRate;
            var audioSrc = _sourceFactory.CreateAudio(source, workingRate);
            if (audioSrc.OnPipelineClosing is not null) sourceCleanups.Add(audioSrc.OnPipelineClosing);
            if (audioSrc.OnPipelineReady is not null) sourceReadyHandlers.Add(audioSrc.OnPipelineReady);
            var audioConvert = ElementFactory.Make("audioconvert", "audio_pre_tee_convert")
                ?? throw new InvalidOperationException("Failed to create 'audioconvert'.");
            // Real resampler bridging the device's NATIVE rate to the canonical working rate (ADR-0053).
            var audioResample = ElementFactory.Make("audioresample", "audio_pre_tee_resample")
                ?? throw new InvalidOperationException("Failed to create 'audioresample'.");
            audioResample.Prop("quality", 10);
            var audioCapsfilter = ElementFactory.Make("capsfilter", "audio_caps")
                ?? throw new InvalidOperationException("Failed to create audio 'capsfilter'.");
            audioCapsfilter.Prop("caps", audioSrc.CapsFilter);
            var audioTee = ElementFactory.Make("tee", "audio_tee")
                ?? throw new InvalidOperationException("Failed to create audio 'tee'.");

            pipeline.Add(audioSrc.Element, audioConvert, audioResample, audioCapsfilter, audioTee);

            // Raw producer chain: src → convert → resample → caps → tee (ADR-0057 (c) — no pre-tee bridges).
            if (!audioSrc.Element.Link(audioConvert)
                || !audioConvert.Link(audioResample)
                || !audioResample.Link(audioCapsfilter)
                || !audioCapsfilter.Link(audioTee))
            {
                throw new InvalidOperationException("Producer audio chain (src → convert → resample → caps → tee) link failed.");
            }

            // No producer-side level tap (ADR-0057 (d)): per-track level elements live in the device
            // pipelines AFTER voice-anon/burst, so the bars show the processed signal clients receive.

            // Audio → per-kind interaudiosink branches (ADR-0031). NO ADR-0023 valve (mic-only producer):
            // audio publishes to every inter surface as soon as the producer reaches PLAYING. First-buffer
            // probe on the FIRST kind's sink (shared tee cadence) as a pure TCS pulse.
            for (var i = 0; i < SupportedConsumerKinds.Length; i++)
            {
                var kind = SupportedConsumerKinds[i];
                var audioInterQueue = ElementFactory.Make("queue", $"audio_inter_queue_{kind}")
                    ?? throw new InvalidOperationException($"Failed to create 'queue' for audio inter branch (kind={kind}).");
                audioInterQueue.Prop("leaky", 2);
                audioInterQueue.Prop("max-size-buffers", (uint)0);
                audioInterQueue.Prop("max-size-bytes", (uint)0);
                audioInterQueue.Prop("max-size-time", 100_000_000UL);
                var audioInterSink = ElementFactory.Make("interaudiosink", $"audio_inter_sink_{kind}")
                    ?? throw new InvalidOperationException("Failed to create 'interaudiosink' — bundle whitelist gap (gstinter.dll missing).");
                // Per-source channel name (ADR-0042 + ADR-0031): cam_<hostId>_audio_<kind>.
                audioInterSink.Prop("channel", $"cam_{hostId}_audio_{kind}");
                audioInterSink.Prop("sync", false);
                audioInterSink.Prop("async", false);
                audioInterSink.Prop("max-lateness", 100_000_000L);
                pipeline.Add(audioInterQueue, audioInterSink);
                if (!audioInterQueue.Link(audioInterSink))
                {
                    throw new InvalidOperationException($"Producer audio inter-sink link chain (queue → sink) failed (kind={kind}).");
                }
                LinkTeeToBranch(audioTee, audioInterQueue, $"audio_inter_{kind}");

                if (i == 0)
                {
                    firstBufferTcs = new TaskCompletionSource<ulong>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                    probedPad = audioInterSink.GetStaticPad("sink")
                        ?? throw new InvalidOperationException("interaudiosink has no 'sink' pad — gstinter plugin broken?");
                    firstBufferProbeId = probedPad.AddProbe(PadProbeType.Buffer, (pad, info) =>
                    {
                        // Latch the first buffer's PTS (producer running-time) for the diagnostic skew log.
                        var firstPts = info.Buffer?.Pts ?? Constants.CLOCK_TIME_NONE;
                        firstBufferTcs.TrySetResult(firstPts);
                        return PadProbeReturn.Remove; // One-shot.
                    });
                }
            }

            // Compose fan-out branch (ADR-0043): a normal audio_tee branch (queue → appsink), NOT a gst
            // inter element (no ADR-0031 late-join deadlock), built for EVERY mic producer. Device
            // pipelines register their per-mic appsrcs on it.
            fanout = new RawFanout(sourceId, _hostLogger);
            fanout.AddTo(pipeline);
            sourceCleanups.Add(fanout.OnPipelineClosing);
            LinkTeeToBranch(audioTee, fanout.Head, "audio_compose");

            // Construction complete — release the build lock so this producer's slow drive overlaps other
            // producers' drives (ADR-0059 §parallel-open). The test-audio pump uses EmitSignals=false (no
            // GSignal subscription), so it is safe off the build lock.
            _buildLock.Release();
            buildLockHeld = false;

            // Ready handlers (the test-audio pump gate) fire INSIDE the drive, after PLAYING is confirmed
            // but before the first-buffer wait — the audio first buffer comes FROM the gated pump, so the
            // post-wait order would deadlock (see DriveToPlayingAsync XML-doc).
            await DriveToPlayingAsync(pipeline, firstBufferTcs!, "audio", cancellationToken,
                onPlayingConfirmed: () => FireReadyHandlers(sourceReadyHandlers)).ConfigureAwait(false);

            var entry = new ProducerEntry
            {
                SourceId = sourceId,
                Pipeline = pipeline,
                Fanout = fanout,
            };
            entry.SourceCleanups.AddRange(sourceCleanups);
            pipeline = null; // ownership transferred — finally becomes a no-op.
            fanout = null;
            return entry;
        }
        finally
        {
            // Release the build lock if a build-phase throw skipped the manual release (ADR-0059 §parallel-open).
            if (buildLockHeld) _buildLock.Release();
            // Remove the first-buffer probe ONLY if it has not already fired. The probe is one-shot
            // (returns PadProbeReturn.Remove), so on the success path it removed ITSELF; a second
            // RemoveProbe racing the native teardown on the streaming thread can surface as a GLib
            // signal-marshal NRE (seen under ADR-0059 §parallel-open concurrent opens). The TCS is
            // completed ONLY by the probe, so IsCompletedSuccessfully == "probe already self-removed".
            // On the failure path the probe is still installed, so we remove it.
            if (probedPad is not null && firstBufferProbeId != 0 && firstBufferTcs?.Task.IsCompletedSuccessfully != true)
            {
                try { probedPad.RemoveProbe(firstBufferProbeId); } catch { /* best-effort */ }
            }
            if (pipeline is not null)
            {
                foreach (var cleanup in sourceCleanups)
                {
                    try { cleanup(); } catch { /* best-effort */ }
                }
                try { pipeline.SetState(State.Null); } catch { /* logged above */ }
                pipeline.Dispose();
                try { fanout?.Dispose(); } catch { /* best-effort */ }
            }
        }
    }

    /// <summary>
    /// Common PAUSED→PLAYING + first-buffer-probe wait shared by both single-kind producers. Throws with a
    /// bus-error diagnostic on state-change failure, async-stuck, or first-buffer timeout.
    /// <paramref name="onPlayingConfirmed"/> runs BETWEEN the confirmed PLAYING transition and the
    /// first-buffer wait — where pipeline-ready gates (the test-audio pump unblock) must fire: for an
    /// audio-only producer the FIRST buffer comes FROM the gated pump, so releasing the gate only after the
    /// first buffer would deadlock into a guaranteed timeout.
    /// </summary>
    private async Task DriveToPlayingAsync(
        GstPipeline pipeline, TaskCompletionSource<ulong> firstBufferTcs, string stream, CancellationToken cancellationToken,
        Action? onPlayingConfirmed = null)
    {
        // Force the shared clock + shared base-time BEFORE PLAYING (ADR-0059) so this producer's
        // running-time origin matches every other producer's. MUST precede SetState(Playing): the
        // base-time the pipeline would otherwise pick is computed during the PAUSED→PLAYING substep.
        ApplySharedClock(pipeline);

        var setRet = pipeline.SetState(State.Playing);
        if (setRet == StateChangeReturn.Failure)
        {
            var err = TryExtractBusError(pipeline);
            throw new InvalidOperationException($"producer-pipeline state→Playing failed: {err ?? "<no bus error>"}");
        }
        var stateWaitRet = pipeline.GetState(out var reachedState, out var pendingState, (ulong)ProducerStateChangeTimeout.Ticks * 100UL);
        if (stateWaitRet == StateChangeReturn.Failure)
        {
            var err = TryExtractBusError(pipeline);
            throw new InvalidOperationException(
                $"producer-pipeline GetState failed · reached={reachedState} pending={pendingState} · {err ?? "<no bus error>"}");
        }
        if (stateWaitRet == StateChangeReturn.Async)
        {
            var err = TryExtractBusError(pipeline);
            throw new InvalidOperationException(
                $"producer-pipeline did not reach Playing within {ProducerStateChangeTimeout.TotalSeconds:F1}s · reached={reachedState} pending={pendingState}" +
                (err is not null ? $" · bus-error={err}" : string.Empty));
        }

        // PLAYING is confirmed — safe to release pump-start gates (appsrc base-time is set, so
        // DoTimestamp/segment math is valid). MUST precede the first-buffer wait; see XML-doc.
        onPlayingConfirmed?.Invoke();

        ulong firstPts;
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            cts.CancelAfter(ProducerFirstBufferTimeout);
            try
            {
                firstPts = await firstBufferTcs.Task.WaitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                var err = TryExtractBusError(pipeline);
                throw new InvalidOperationException(
                    $"producer-pipeline reached Playing but emitted no {stream} buffers within {ProducerFirstBufferTimeout.TotalSeconds:F1}s" +
                    (err is not null ? $" · bus-error={err}" : string.Empty));
            }
        }
        // Log the first buffer's producer running-time. Across a device's lanes these values reveal the
        // capture-start skew between sources — the amount a per-device single-offset rebase (ADR-0060)
        // CANNOT remove. Diagnostic only; no timing is altered here.
        _hostLogger.Log(LogLevel.Information, ProducerFirstBufferEvent,
            exception: null,
            state: (Stream: stream, FirstPtsNs: firstPts),
            formatter: (s, _) => $"producer-first-buffer observed · stream={s.Stream} firstPtsNs={s.FirstPtsNs}");
    }

    /// <summary>
    /// Pin <paramref name="pipeline"/> onto the process-shared clock + shared base-time so its running-time
    /// origin matches every other producer's (<see href="../../../docs/adr/0059-shared-clock-base-time-across-producers.md">ADR-0059</see>).
    /// Called from <see cref="DriveToPlayingAsync"/> BEFORE <c>SetState(Playing)</c>.
    ///
    /// <para>
    /// <b>Three steps, order-sensitive.</b>
    /// <list type="number">
    ///   <item><description><c>UseClock</c> forces <see cref="_sharedClock"/> and disables clock
    ///     auto-selection — else each producer could pick a different provider clock.</description></item>
    ///   <item><description><c>StartTime = CLOCK_TIME_NONE</c> stops the pipeline RECOMPUTING
    ///     <c>base_time</c> on PAUSED→PLAYING (the default that caused the skew); the bin leaves base-time
    ///     as we set it.</description></item>
    ///   <item><description><c>BaseTime = </c><see cref="_sharedBaseTime"/> stamps the shared origin
    ///     (captured once when the FIRST producer opens). A later producer gets a base-time in the past and
    ///     immediately stamps a positive running-time, consistent with the already-running ones.</description></item>
    /// </list>
    /// </para>
    /// </summary>
    private void ApplySharedClock(GstPipeline pipeline)
    {
        ulong baseTime;
        Clock sharedClock;
        lock (_clockGate)
        {
            // Lazily obtain the shared clock on first producer open — never in a field initializer (see _sharedClock
            // doc): this is the first point GStreamer is guaranteed initialized (EnsureInitialized ran in StartAsync).
            sharedClock = _sharedClock ??= SystemClock.Obtain();
            if (!_baseTimeAnchored)
            {
                // First producer wins the anchor; everyone (including this one) shares it for the host's life.
                _sharedBaseTime = sharedClock.Time;
                _baseTimeAnchored = true;
            }
            baseTime = _sharedBaseTime;
        }

        pipeline.UseClock(sharedClock);
        pipeline.StartTime = Constants.CLOCK_TIME_NONE; // do not reset base-time on PAUSED→PLAYING (ADR-0059)
        pipeline.BaseTime = baseTime;
    }

    /// <summary>
    /// Release pipeline-ready gates contributed by source factories (test-audio pump unblock). Invoked
    /// AFTER the first-buffer probe confirms PLAYING. Per-handler try/catch keeps a misbehaving callback
    /// from aborting the open.
    /// </summary>
    private void FireReadyHandlers(List<Action> readyHandlers)
    {
        foreach (var ready in readyHandlers)
        {
            try { ready(); }
            catch (Exception ex)
            {
                _hostLogger.LogError(ex, "Producer source ready callback threw — continuing open");
            }
        }
        readyHandlers.Clear();
    }

    /// <summary>
    /// Close the producer pipeline(s) for <paramref name="sourceId"/> in the safe teardown order
    /// (ADR-0011 §lifecycle): (a) fire <see cref="ProducerEntry.SourceCleanups"/> (stops pump / fan-out
    /// pushes while PLAYING), (b) <c>SetState(Null)</c> + dispose pipeline, (c) dispose fan-out. No-op if
    /// the id has no open producer under either composite key. Synchronous; the Task signature is the
    /// lifecycle contract.
    /// </summary>
    public Task CloseProducerAsync(string sourceId)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceId);
        // The lifecycle is side-agnostic, so probe BOTH composite keys. Normally at most one is populated,
        // but a config edit between opens can leave producers on both sides — close every match so a
        // recycle never strands a pipeline.
        var entries = new List<ProducerEntry>(capacity: 2);
        lock (_gate)
        {
            foreach (var key in new[] { VideoKey(sourceId), AudioKey(sourceId) })
            {
                if (_producers.TryGetValue(key, out var entry))
                {
                    entries.Add(entry);
                    _producers.Remove(key);
                }
            }
        }
        foreach (var entry in entries)
        {
            TearDownEntry(entry);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Teardown one <see cref="ProducerEntry"/> in the safe order. Shared by
    /// <see cref="CloseProducerAsync"/> and <see cref="CloseAsync"/>. Best-effort throughout — a hiccup
    /// disposing one piece must not abort the rest.
    /// </summary>
    private void TearDownEntry(ProducerEntry entry)
    {
        _hostLogger.Log(LogLevel.Information, PipelineCloseEvent,
            exception: null,
            state: entry.SourceId,
            formatter: (s, _) => $"producer-pipeline-close · source={s}");

        // (a) Fire source cleanups (test-audio pump stop + fan-out stop flag) while the pipeline is
        // still PLAYING so out-of-band threads stop pushing before SetState(Null).
        foreach (var cleanup in entry.SourceCleanups)
        {
            try { cleanup(); }
            catch (Exception ex) { _hostLogger.LogError(ex, "source cleanup threw — continuing teardown · source={Source}", entry.SourceId); }
        }

        // (b) Producer to NULL + dispose.
        try { entry.Pipeline.SetState(State.Null); } catch (Exception ex) { _hostLogger.LogError(ex, "producer SetState(Null) threw · source={Source}", entry.SourceId); }
        entry.Pipeline.Dispose();

        // (c) Fanout's OnPipelineClosing already fired in step (a); dispose its managed consumer refs now
        // that the pipeline is NULL (ADR-0043). No bridges to dispose: producers are raw (ADR-0057 (c)) —
        // blur/voice-anon/burst live in the device composition pipeline.
        if (entry.Fanout is not null)
        {
            try { entry.Fanout.Dispose(); }
            catch (Exception ex) { _hostLogger.LogError(ex, "compose-fanout dispose threw · source={Source}", entry.SourceId); }
        }
    }

    /// <summary>
    /// Close EVERY open producer (config-change full recycle). No consumer pipelines to dispose — the
    /// preview branch died with the per-source preview (ADR-0057 (d)); device pipelines are torn down by
    /// their own owners.
    /// </summary>
    public Task CloseAsync()
    {
        ProducerEntry[] producersToDispose;
        lock (_gate)
        {
            producersToDispose = new ProducerEntry[_producers.Count];
            _producers.Values.CopyTo(producersToDispose, 0);
            _producers.Clear();
        }

        foreach (var entry in producersToDispose)
        {
            TearDownEntry(entry);
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Refcount-only: no consumer kind builds a per-source consumer pipeline. <c>rtsp</c> media is built by
    /// gst-rtsp-server's factory; <c>compose</c> consumers register on the fan-out via
    /// <see cref="DeviceMediaBinding"/>. The producer-up guard stays — a producer fault between the
    /// lifecycle's gate release and here would otherwise surface later as a starved appsrc.
    /// </remarks>
    public Task OpenBranch(string sourceId, string consumerKind, CancellationToken cancellationToken)
    {
        ProducerEntry? entry;
        lock (_gate)
        {
            if (!_producers.TryGetValue(VideoKey(sourceId), out entry))
            {
                _producers.TryGetValue(AudioKey(sourceId), out entry);
            }
        }
        if (entry is null)
        {
            throw new InvalidOperationException(
                $"OpenBranch('{sourceId}','{consumerKind}'): producer is not open. CaptureLifecycle ordering bug or producer crash.");
        }

        switch (consumerKind)
        {
            case "rtsp":
            case "compose":
                // Both kinds attach through machinery owned elsewhere (gst-rtsp-server media / RawFanout
                // registration) — the acquire here only bumps the lifecycle refcount.
                _hostLogger.Log(LogLevel.Information, BranchOpenEvent,
                    exception: null,
                    state: (sourceId, consumerKind),
                    formatter: (s, _) => $"branch-open · source={s.Item1} kind={s.Item2} → refcount-only");
                break;
            default:
                _hostLogger.Log(LogLevel.Warning, BranchUnknownKindEvent,
                    exception: null,
                    state: (sourceId, consumerKind),
                    formatter: (s, _) => $"branch-open · source={s.Item1} unknown kind={s.Item2}, ignoring per ICapturePipelineHost contract");
                break;
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>Refcount-only counterpart of <see cref="OpenBranch"/> — nothing to tear down per (source,kind).</remarks>
    public Task CloseBranch(string sourceId, string consumerKind)
    {
        _hostLogger.Log(LogLevel.Information, BranchCloseEvent,
            exception: null,
            state: (sourceId, consumerKind),
            formatter: (s, _) => $"branch-close · source={s.Item1} kind={s.Item2} (refcount-only)");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Link an upstream <c>tee</c> request pad to <paramref name="branchEntry"/>'s static sink pad.
    /// </summary>
    private static void LinkTeeToBranch(Element tee, Element branchEntry, string label)
    {
        var teePad = tee.RequestPadSimple("src_%u")
            ?? throw new InvalidOperationException($"Tee refused src_%u request pad for branch '{label}'.");
        var sinkPad = branchEntry.GetStaticPad("sink")
            ?? throw new InvalidOperationException($"Branch '{label}' entry element has no static 'sink' pad.");
        var ret = teePad.Link(sinkPad);
        if (ret != PadLinkReturn.Ok)
        {
            throw new InvalidOperationException($"Tee → '{label}' branch link failed: {ret}");
        }
    }

    /// <summary>
    /// Drain pending <see cref="MessageType.Error"/> messages from <paramref name="pipeline"/>'s bus and
    /// format them as a diagnostic string. Captures posting element name, GError message, and the debug
    /// string (which carries the actual GStreamer error code + file:line + reason).
    /// </summary>
    private static string? TryExtractBusError(GstPipeline pipeline)
    {
        using var bus = pipeline.Bus;
        var parts = new List<string>(capacity: 2);
        while (true)
        {
            using var msg = bus.Poll(MessageType.Error, 0UL);
            if (msg is null) break;
            var srcName = msg.Src?.Name ?? "<no-src>";
            msg.ParseError(out var err, out var debug);
            var errMsg = err?.Message ?? "<no-message>";
            var debugFlat = string.IsNullOrEmpty(debug) ? "<no-debug>" : debug.Replace('\n', ' ').Replace('\r', ' ');
            parts.Add($"[{srcName}] {errMsg} · debug={debugFlat}");
        }
        return parts.Count == 0 ? null : string.Join(" | ", parts);
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        // _buildLock is intentionally NOT disposed: CloseAsync does not wait for an in-flight producer
        // build, and a builder holding the lock would then throw ObjectDisposedException on its Release,
        // suppressing its own teardown. A SemaphoreSlim with no AvailableWaitHandle access needs no disposal.
    }
}
