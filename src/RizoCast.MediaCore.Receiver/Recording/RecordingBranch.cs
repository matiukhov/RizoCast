using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Gst;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Receiver;
using RizoCast.MediaCore.Receiver.Ingest;
using GstEvent = Gst.Event;
using Task = System.Threading.Tasks.Task;
using TaskCompletionSource = System.Threading.Tasks.TaskCompletionSource;
using TaskCreationOptions = System.Threading.Tasks.TaskCreationOptions;
using ValueTask = System.Threading.Tasks.ValueTask;

namespace RizoCast.MediaCore.Receiver.Recording;

// Type aliases — `using Gst` exposes `Gst.Task`/`Gst.TaskCompletionSource`/`Gst.Event` which
// shadow the BCL types; aliases pin the unqualified names. `GstEvent` clarifies EOS construction.

/// <summary>
/// Owns the per-session local recording branch downstream of the
/// <see cref="Branching.BranchManager"/> tee: one <c>matroskamux</c> (or <c>mp4mux</c>) + one
/// <c>filesink</c> accept every elementary stream; <see cref="AttachStream"/> requests a mux input
/// pad per stream and links the upstream queue into it.
///
/// <para>
/// <b>Container choice.</b> <see cref="RecordingContainer.Matroska"/> (default) writes
/// variable-cluster MKV — crash-resilient without finalize (clusters are self-contained, the
/// kernel-flushed prefix replays). <see cref="RecordingContainer.Mp4Fragmented"/> uses
/// <c>mp4mux fragment-mode=first-moov-then-finalise</c> so a crash leaves fragments up to the last
/// <c>moof</c> recoverable (operator runs <c>mp4recover</c>); clean stop rewrites the full
/// <c>moov</c> via the EOS-then-NULL flow in <see cref="StopAsync"/>.
/// </para>
///
/// <para>
/// <b>Lifecycle.</b> <see cref="Build"/> creates + attaches mux + filesink. They must reach
/// <c>PLAYING</c> before the first buffer (the pipeline is already <c>PLAYING</c> when
/// <c>BranchManager.AttachStreamAsync</c> runs), so each is synced via
/// <see cref="SyncStateWithParent"/>. <see cref="StopAsync"/> drains EOS-then-NULL: inject queue-sink
/// EOS → await filesink EOS via pad probe (5 s) → caller sets pipeline <c>NULL</c>.
/// </para>
///
/// <para>
/// <b>Recording invariant.</b> Per §Startup gates, recording MUST NOT drop buffers (overflow is a
/// hard fail). The upstream queue (<c>leaky=0</c>, 10 s cap) BLOCKS upstream when full rather than
/// dropping. Disk-full surfaces via filesink element-error → bus → <c>failed</c> with
/// <see cref="ErrorCodes.RecordingDiskFull"/>.
/// </para>
/// </summary>
internal sealed class RecordingBranch : IAsyncDisposable
{
    /// <summary>Event-ID range 7400–7499 reserved for Receiver recording branch.</summary>
    private static readonly EventId RecordingBuildEvent = new(7401, "Recording-build");
    private static readonly EventId RecordingAttachEvent = new(7402, "Recording-attach");
    private static readonly EventId RecordingStopBeginEvent = new(7403, "Recording-stop-begin");
    private static readonly EventId RecordingStopDoneEvent = new(7404, "Recording-stop-done");
    private static readonly EventId RecordingEosTimeoutEvent = new(7405, "Recording-eos-timeout");
    /// <summary>Emitted when <see cref="StopAsync"/> finds the muxer already finalized by an upstream-initiated EOS (ADR-0047), so it skips redundant EOS injection.</summary>
    private static readonly EventId RecordingDrainSkipEvent = new(7406, "Recording-drain-skip");

    /// <summary>5 s budget for the EOS to propagate from the first queue sink through the muxer to filesink. Matches phase-2-plan §C3 pseudo-code.</summary>
    private static readonly TimeSpan EosDrainTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Disk-space pre-check threshold for <c>runtime/start</c>. Conservative because a full disk
    /// produces a hard mid-recording failure, not a soft warning.
    /// </summary>
    private const long MinimumFreeBytes = 1L * 1024 * 1024 * 1024;

    private readonly ILogger<RecordingBranch> _logger;
    private readonly Pipeline _pipeline;
    private readonly RecordingContainer _container;
    private readonly string _filePath;
    private readonly Element _mux;

    // _inputs is touched concurrently from rtspsrc pad-added handlers (one streaming thread per
    // stream). List<T>.Add is not thread-safe (an unlocked race once logged `inputs=1` for two
    // attaches). StopAsync injects EOS by iterating _mux.Sinkpads (authoritative), so the list is
    // diagnostic-only — but a wrong logged Count misleads, so the lock stays.
    private readonly object _inputsLock = new();
    private readonly List<MuxInput> _inputs = new();
    private int _videoPadCount;
    private int _audioPadCount;
    private int _stopped;

    /// <summary>
    /// Completes when EOS reaches <c>recording_filesink</c>'s sink pad (muxer trailer written +
    /// EOS forwarded). Latched by a build-time probe (<see cref="InstallDrainLatch"/>) so it fires
    /// even for an upstream-initiated EOS that drains BEFORE <see cref="StopAsync"/> runs (abrupt
    /// Source death — rtspsrc pushes EOS on fatal error; ADR-0047). <see cref="StopAsync"/> reads
    /// it to choose "already finalized → return" vs "graceful → inject EOS and wait".
    /// </summary>
    private readonly TaskCompletionSource _drainTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private RecordingBranch(
        ILogger<RecordingBranch> logger,
        Pipeline pipeline,
        RecordingContainer container,
        string filePath,
        Element mux)
    {
        _logger = logger;
        _pipeline = pipeline;
        _container = container;
        _filePath = filePath;
        _mux = mux;
    }

    /// <summary>Absolute path of the recording file currently being written. Surfaces in <see cref="ReceiverRuntimeStatus.Recording"/>.</summary>
    public string FilePath => _filePath;

    /// <summary>
    /// Build the mux + filesink chain for <paramref name="cfg"/> and add them to
    /// <paramref name="pipeline"/>. Caller (BranchManager) then calls
    /// <see cref="AttachStream"/> per elementary stream as <c>rtspsrc</c> emits pads.
    /// </summary>
    /// <exception cref="DirectoryNotFoundException">When <c>cfg.Recording.Root</c> contains <c>..</c>, is absolute, or cannot be created (preflight error → bus emits <see cref="ErrorCodes.RecordingRootMissing"/> at the orchestrator layer).</exception>
    /// <exception cref="IOException">When the target directory has &lt; <see cref="MinimumFreeBytes"/> free (preflight error → <see cref="ErrorCodes.RecordingDiskFull"/>).</exception>
    /// <exception cref="InvalidOperationException">When the mux or filesink cannot be created (GStreamer plugin missing) — surfaces as <see cref="ErrorCodes.PipelineBuildFailed"/>.</exception>
    public static RecordingBranch Build(
        ILogger<RecordingBranch> logger,
        Pipeline pipeline,
        ReceiverConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(cfg);

        var rootDir = ResolveRoot(cfg.Recording.Root);
        EnsureFreeSpace(rootDir);

        var extension = cfg.Recording.Container switch
        {
            RecordingContainer.Matroska => "mkv",
            RecordingContainer.Mp4Fragmented => "mp4",
            // Closed enum at compile time, but the switch is exhaustive so the
            // RecordingContainerUnsupported error stays reachable via JSON parse only.
            _ => throw new InvalidOperationException(
                $"Unknown RecordingContainer value '{cfg.Recording.Container}'. Maps to {ErrorCodes.RecordingContainerUnsupported} at the orchestrator boundary."),
        };

        // UTC timestamp in the operator-visible filename — ISO 8601 with `:`/`.` → `-` for Windows.
        // System.DateTime explicitly (Gst.DateTime is also imported via `using Gst`).
        var stamp = System.DateTime.UtcNow.ToString("yyyy-MM-ddTHH-mm-ssZ");
        var filePath = Path.Combine(rootDir, $"recording-{stamp}.{extension}");

        var mux = cfg.Recording.Container switch
        {
            RecordingContainer.Matroska => BuildMatroskaMux(),
            RecordingContainer.Mp4Fragmented => BuildMp4FragmentedMux(),
            _ => throw new InvalidOperationException("Unreachable — guarded above."),
        };

        var filesink = ElementFactory.Make("filesink", "recording_filesink")
            ?? throw new InvalidOperationException(
                "ElementFactory.Make('filesink') returned null — gst-plugins-good missing.");
        filesink.Prop("location", filePath);
        // sync=false / async=false: the muxer drives timing; filesink must not gate on clock
        // or preroll.
        filesink.Prop("sync", false);
        filesink.Prop("async", false);

        pipeline.Add(mux, filesink);

        if (!mux.Link(filesink))
        {
            throw new InvalidOperationException(
                $"Link failed: {mux.Name} → {filesink.Name} (recording branch). Container={cfg.Recording.Container}");
        }

        // Pipeline is already PLAYING at attach time; mux + filesink must reach PLAYING before
        // the first request-pad buffers arrive or the recording loses its front edge.
        if (!mux.SyncStateWithParent())
        {
            throw new InvalidOperationException($"SyncStateWithParent failed on {mux.Name}.");
        }
        if (!filesink.SyncStateWithParent())
        {
            throw new InvalidOperationException($"SyncStateWithParent failed on {filesink.Name}.");
        }

        logger.Log(LogLevel.Information, RecordingBuildEvent,
            exception: null,
            state: (cfg.Recording.Container, filePath),
            formatter: (s, _) => $"recording-build · container={s.Item1} path={s.Item2}");

        var branch = new RecordingBranch(logger, pipeline, cfg.Recording.Container, filePath, mux);

        // Install the EOS drain latch on the LEAF sink at build time (ADR-0047) — before any EOS
        // can flow — so it catches an upstream-initiated EOS (abrupt Source death) that finalizes
        // the muxer before StopAsync runs (a stop-time probe would miss it → false drain-timeout).
        var filesinkSinkPad = filesink.GetStaticPad("sink")
            ?? throw new InvalidOperationException($"{filesink.Name} has no static 'sink' pad.");
        branch.InstallDrainLatch(filesinkSinkPad);

        return branch;
    }

    /// <summary>
    /// Request a sink pad on the mux for an elementary stream and link
    /// <paramref name="upstreamSrc"/> into it. Called from <c>BranchManager.AttachStreamAsync</c>
    /// once per parser-output pad.
    /// </summary>
    /// <param name="media">Either <c>"video"</c> or <c>"audio"</c> — drives mux pad template selection.</param>
    /// <param name="encoding">RTP encoding-name (<c>"H264"</c>/<c>"AV1"</c>/<c>"OPUS"</c>/<c>"MPEG4-GENERIC"</c>). Diagnostic only; pad template is media-driven.</param>
    /// <param name="upstreamSrc">Source pad of the recording-side queue inside <c>BranchManager</c>. Must be unlinked at call time.</param>
    public void AttachStream(string media, string encoding, Pad upstreamSrc)
    {
        ArgumentNullException.ThrowIfNull(upstreamSrc);

        // Both matroskamux and mp4mux use video_%u / audio_%u; the muxer assigns the %u index
        // 0..N-1 in arrival order.
        var template = string.Equals(media, "video", StringComparison.Ordinal) ? "video_%u" : "audio_%u";
        var muxSink = _mux.RequestPadSimple(template)
            ?? throw new InvalidOperationException(
                $"Mux {_mux.Name} refused request pad '{template}' for recording stream (media={media} encoding={encoding}).");

        var linkResult = upstreamSrc.Link(muxSink);
        if (linkResult != PadLinkReturn.Ok)
        {
            throw new InvalidOperationException(
                $"Link failed: queue.src → {_mux.Name}.{muxSink.Name} for recording stream (media={media} encoding={encoding}) · result={linkResult}");
        }

        lock (_inputsLock)
        {
            if (string.Equals(media, "video", StringComparison.Ordinal)) _videoPadCount++;
            else _audioPadCount++;

            // Diagnostic only (the "inputs=N" log line); StopAsync uses _mux.Sinkpads, not this.
            _inputs.Add(new MuxInput(media, encoding, upstreamSrc, muxSink));
        }

        _logger.Log(LogLevel.Information, RecordingAttachEvent,
            exception: null,
            state: (media, encoding, muxSink.Name),
            formatter: (s, _) => $"recording-attach · media={s.Item1} encoding={s.Item2} muxPad={s.Item3}");
    }

    /// <summary>
    /// Finalise the mux. Two paths (ADR-0047):
    /// <list type="bullet">
    ///   <item><description><b>Already drained</b> — if the build-time latch on
    ///     <c>filesink.sink</c> (<see cref="InstallDrainLatch"/>) has already fired, an
    ///     upstream-initiated EOS finalized the muxer before stop ran (abrupt Source death:
    ///     rtspsrc emits EOS on its fatal error). Return immediately — no injection, no
    ///     wait.</description></item>
    ///   <item><description><b>Graceful</b> — otherwise (Source still alive) push EOS into each
    ///     mux sink pad so the trailer is written, then wait up to <see cref="EosDrainTimeout"/>
    ///     for the latch to flip.</description></item>
    /// </list>
    /// Pipeline transition to <c>NULL</c> is the caller's responsibility.
    /// </summary>
    /// <remarks>
    /// Matroska needs no rewrite-on-stop (clusters written incrementally). mp4-fragmented writes the
    /// initial <c>moov</c> upfront and rewrites it with full duration on EOS; an EOS-drain timeout
    /// still leaves a recoverable file (initial <c>moov</c> + complete <c>moof</c>s up to the last boundary).
    /// </remarks>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Guard against double-stop: Dispose calls Stop, and the orchestrator may
        // schedule Stop ahead of Dispose. Interlocked CAS gives idempotency.
        if (Interlocked.Exchange(ref _stopped, 1) == 1)
        {
            return;
        }

        int inputCount;
        lock (_inputsLock) inputCount = _inputs.Count;
        _logger.Log(LogLevel.Information, RecordingStopBeginEvent,
            exception: null,
            state: (inputCount, _filePath),
            formatter: (s, _) => $"recording-stop-begin · inputs={s.Item1} path={s.Item2}");

        // If the muxer already finalized — the upstream delivered a natural EOS that drained all
        // the way to filesink BEFORE stop ran (abrupt Source death: rtspsrc pushes EOS on its
        // fatal error; ADR-0047) — there is nothing to inject. Re-sending EOS into already-EOS
        // pads is rejected by gst_pad_send_event AND double-unrefs the event (the historical
        // `gst_mini_object_unref REFCOUNT>0` CRITICAL), and waiting for a drain that already
        // happened would burn the full EosDrainTimeout as a FALSE "drain-timeout". The build-time
        // latch on filesink.sink (InstallDrainLatch) records that finalization already completed.
        if (_drainTcs.Task.IsCompleted)
        {
            _logger.Log(LogLevel.Information, RecordingDrainSkipEvent,
                exception: null,
                state: _filePath,
                formatter: (p, _) => $"recording-stop · muxer already finalized by upstream EOS — skipping injection · path={p}");
            return;
        }

        // Graceful stop (Source still alive, no upstream EOS yet): inject EOS into EVERY sink pad
        // of the muxer so matroskamux/mp4mux writes its trailer. Per GstPad docs a downstream EOS
        // is sent to a SINK pad. The mux emits its OWN downstream EOS only after ALL its sink pads
        // have seen EOS — miss one and the trailer is never written (= broken mp4 with truncated
        // moov; observed in operator test 2026-05-18 11:25:46 where inputs=1 was reported despite
        // 2 attaches: race on the non-thread-safe `_inputs` List between concurrent pad-added
        // handlers).
        //
        // Iterating the mux's actual pads via Element.Sinkpads (gstreamer-sharp spells it with a
        // single lowercase 'p'; the GLib.List binding yields non-generic `object` castable to
        // Gst.Pad) is the authoritative enumeration of the request sink pads at finalise time,
        // independent of any managed tracking list.
        var muxSinkPads = new List<Pad>();
        foreach (var item in _mux.Sinkpads)
        {
            if (item is Pad pad) muxSinkPads.Add(pad);
        }

        _logger.LogInformation(
            "recording-stop · injecting EOS into {Count} mux sink pad(s)", muxSinkPads.Count);

        // Construct a fresh EOS event per pad — gst_pad_send_event takes ownership, so sharing
        // one instance across N pads would double-free in native.
        foreach (var muxSink in muxSinkPads)
        {
            if (!muxSink.SendEvent(GstEvent.NewEos()))
            {
                _logger.LogWarning(
                    "recording-stop · SendEvent(EOS) returned false on mux sink {Pad}; muxer may not finalize cleanly.",
                    muxSink.Name);
            }
        }

        // Wait for EOS to reach filesink, or time out. Two cancellation sources:
        //   - the caller's token (RtspIngestPipeline.TeardownAsync's drainCts, typically
        //     5 s as well — we shadow that budget here).
        //   - our own EosDrainTimeout (5 s).
        // When the linked timeout fires, OperationCanceledException's CancellationToken
        // matches the LINKED token (not the outer one), so the `when` filter on the
        // outer caller's token won't help. Use IsCancellationRequested on our local
        // timeout source instead.
        var timeoutOnly = new CancellationTokenSource(EosDrainTimeout);
        try
        {
            using var combined = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, timeoutOnly.Token);
            await _drainTcs.Task.WaitAsync(combined.Token).ConfigureAwait(false);
            _logger.Log(LogLevel.Information, RecordingStopDoneEvent,
                exception: null,
                state: _filePath,
                formatter: (p, _) => $"recording-stop-done · path={p}");
        }
        catch (OperationCanceledException)
        {
            // Either our internal timeout OR the caller cancelled. Both cases: muxer
            // didn't finalise in time. Log and return; pipeline NULL transition by
            // caller still produces a partially-valid file (matroska clusters are
            // self-contained; mp4-fragmented recoverable up to last completed moof per
            // the fragment-mode contract). Distinguish in the message so operators can
            // tell whether to raise the budget or look upstream.
            var reason = timeoutOnly.IsCancellationRequested ? "drain-timeout" : "caller-cancel";
            _logger.Log(LogLevel.Warning, RecordingEosTimeoutEvent,
                exception: null,
                state: (_container, _filePath, EosDrainTimeout.TotalSeconds, reason),
                formatter: (s, _) => $"recording-eos-timeout · container={s.Item1} path={s.Item2} budget={s.Item3:F0}s · reason={s.Item4} · proceeding to NULL");
        }
        finally
        {
            timeoutOnly.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Best-effort stop on dispose; swallow exceptions because the disposal path has
        // no recipient for failure (process shutdown / fault recovery).
        try
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "RecordingBranch.DisposeAsync swallowed stop failure.");
        }
    }

    /// <summary>
    /// Path safety + creation. <c>cfg.Recording.Root</c> is treated as relative to
    /// <c>wwwroot/</c>; rooted paths (e.g. <c>C:\foo</c>) and traversal segments
    /// (<c>..</c>) are rejected so an operator-edited config cannot escape the served
    /// content tree.
    /// </summary>
    private static string ResolveRoot(string configRoot)
    {
        if (string.IsNullOrWhiteSpace(configRoot))
        {
            throw new DirectoryNotFoundException(
                $"Recording.Root is empty. Set a relative path under wwwroot/ (e.g. 'recordings'). Maps to {ErrorCodes.RecordingRootMissing}.");
        }
        if (Path.IsPathRooted(configRoot))
        {
            throw new DirectoryNotFoundException(
                $"Recording.Root '{configRoot}' must be relative to wwwroot/, not absolute. Maps to {ErrorCodes.RecordingRootMissing}.");
        }
        // Normalised segments check: catches "..", "../escape", "x/..", "x\..\y", etc.
        var segments = configRoot.Split('/', '\\', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg == "..")
            {
                throw new DirectoryNotFoundException(
                    $"Recording.Root '{configRoot}' contains traversal segment '..'. Maps to {ErrorCodes.RecordingRootMissing}.");
            }
        }

        // Resolve under wwwroot — Receiver.Host uses Content Root + "wwwroot/" by default.
        // AppContext.BaseDirectory is the host bin directory; wwwroot lives next to the
        // host exe so we navigate one level up from bin / under publish layout.
        var wwwroot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "wwwroot"));
        var resolved = Path.GetFullPath(Path.Combine(wwwroot, configRoot));
        if (!resolved.StartsWith(wwwroot, StringComparison.OrdinalIgnoreCase))
        {
            throw new DirectoryNotFoundException(
                $"Recording.Root '{configRoot}' resolved outside wwwroot/. Maps to {ErrorCodes.RecordingRootMissing}.");
        }

        Directory.CreateDirectory(resolved);
        return resolved;
    }

    /// <summary>Fail-fast disk-space pre-check. Phase 2 baseline: 1 GB free per phase-2-plan §C3 step 3.</summary>
    private static void EnsureFreeSpace(string rootDir)
    {
        // DriveInfo on the volume containing rootDir. Path.GetPathRoot returns
        // "C:\" / "D:\" / similar; DriveInfo accepts that directly.
        var driveRoot = Path.GetPathRoot(rootDir);
        if (string.IsNullOrEmpty(driveRoot)) return; // UNC paths or unrooted — skip (best-effort).

        var info = new DriveInfo(driveRoot);
        if (info.AvailableFreeSpace < MinimumFreeBytes)
        {
            throw new IOException(
                $"Recording root '{rootDir}' has {info.AvailableFreeSpace / (1024 * 1024)} MB free; need at least {MinimumFreeBytes / (1024 * 1024)} MB. Maps to {ErrorCodes.RecordingDiskFull}.");
        }
    }

    /// <summary>
    /// matroskamux for file output:
    /// <list type="bullet">
    ///   <item><description><c>streamable=false</c> — filesink IS seekable, so on EOS the
    ///     muxer seeks back to the Info element and writes the actual <c>Duration</c> +
    ///     SeekHead. Operator test 2026-05-18 surfaced that <c>streamable=true</c>
    ///     (originally in phase-2-plan §C3 as a "crash-resilient" choice) was wrong for
    ///     file output: matroskamux's documented contract is that
    ///     <c>streamable=true</c> SKIPS the duration update entirely, which produced
    ///     <c>ffprobe duration=N/A</c> on a 32 MB recording that was otherwise valid.
    ///     Clusters are written incrementally regardless of this setting, so crash
    ///     replayability is preserved either way.</description></item>
    ///   <item><description><c>writing-app</c> identifier — surfaced via <c>mkvinfo</c> for
    ///     forensic triage.</description></item>
    ///   <item><description><c>min/max-cluster-duration</c> in nanoseconds bound clusters
    ///     to 500 ms..2 s — smaller clusters keep crash-truncation loss bounded; larger
    ///     clusters keep header overhead reasonable.</description></item>
    /// </list>
    /// </summary>
    private static Element BuildMatroskaMux()
    {
        var mux = ElementFactory.Make("matroskamux", "recording_matroskamux")
            ?? throw new InvalidOperationException(
                "ElementFactory.Make('matroskamux') returned null — gst-plugins-good missing.");
        // streamable=false: matroskamux WILL update Info.Duration via filesink seek on EOS.
        // See class docstring above for the rationale.
        mux.Prop("streamable", false);
        mux.Prop("writing-app", "RizoCast/Receiver");
        // Nanosecond units; values picked per phase-2-plan §C3 (500 ms floor, 2 s ceiling).
        mux.Prop("min-cluster-duration", 500_000_000UL);
        mux.Prop("max-cluster-duration", 2_000_000_000UL);
        // offset-to-zero=true: matroskamux subtracts the first accepted buffer's PTS from
        // all cluster timecodes so the recorded MKV's start_time is 0 regardless of
        // upstream timing. Replaces the W2.3-era identity.src PTS rebase probe retired
        // 2026-05-21 per ADR-0033 §Implementation notes — that probe combined with the
        // new cmafmux-confirmation latch introduced a mid-stream PTS discontinuity that
        // broke cmafmux's start-time-selection=first anchor. matroskamux's built-in
        // offset is race-free because the muxer applies it deterministically on its
        // own first-buffer event. Property added in matroskamux 1.18; safe on our 1.29.
        mux.Prop("offset-to-zero", true);
        return mux;
    }

    /// <summary>
    /// mp4mux with crash-survival switches:
    /// <c>fragment-duration=2000</c> (ms) aligns with the LL-DASH segment cadence and the
    /// Source-side GOP (contracts.md §Derived encoder values) so each fragment boundary
    /// lands on a key frame; <c>fragment-mode=2</c> = <c>GST_MP4_MUX_FRAGMENT_MODE_FIRST_MOOV_THEN_FINALISE</c>
    /// writes a usable <c>moov</c> after the first fragment then rewrites the full
    /// <c>moov</c> on EOS — gives operator a recoverable file even on crash;
    /// <c>presentation-time=true</c> keeps PTS information in track metadata.
    /// </summary>
    private static Element BuildMp4FragmentedMux()
    {
        var mux = ElementFactory.Make("mp4mux", "recording_mp4mux")
            ?? throw new InvalidOperationException(
                "ElementFactory.Make('mp4mux') returned null — gst-plugins-good missing.");
        // fragment-duration: milliseconds (gst-plugins-good mp4mux property unit). >0
        // forces fragmented output; 0 means non-fragmented (= regular MP4, which we never
        // want — see ReceiverConfig docstring on RecordingContainer.Mp4Fragmented).
        mux.Prop("fragment-duration", 2000U);
        // fragment-mode enum (GstQTMuxFragmentMode in gst-plugins-good 1.29.1, verified
        // 2026-05-18 via `gst-inspect-1.0 mp4mux`):
        //   0 = dash-or-mss               (DASH/Smoothstreaming layout: tiny initial moov,
        //                                  per-fragment moof+mdat, no full-moov rewrite
        //                                  on EOS).
        //   1 = first-moov-then-finalise  (write usable moov AFTER fragment 0 then
        //                                  REWRITE full moov on EOS).
        // We want (1) for file output: crash-resilient because the after-fragment-0 moov
        // makes the partial file playable up to the last completed moof, AND a clean
        // stop gets full duration metadata via the finalise rewrite. Prior code passed
        // value `2` (referencing a non-existent enum member in this GStreamer version)
        // which fired GLib-GObject-CRITICAL "value 2 ... is invalid or out of range for
        // property 'fragment-mode'" and the property silently kept its default `0`
        // (operator test 2026-05-18, mp4-fragmented gate showed unstable A/V).
        mux.Prop("fragment-mode", 1);
        mux.Prop("presentation-time", true);
        return mux;
    }

    /// <summary>
    /// Install the one-shot EOS drain latch on the LEAF sink (<paramref name="leafSink"/> =
    /// <c>filesink.sink</c>). Completes <see cref="_drainTcs"/> the first time EOS passes — i.e.
    /// when the muxer has written its trailer and forwarded EOS downstream. Installed at
    /// <see cref="Build"/> time (ADR-0047) so it catches an upstream-initiated EOS that finalizes
    /// the muxer BEFORE <see cref="StopAsync"/> runs (abrupt Source death). One-shot:
    /// <see cref="PadProbeReturn.Remove"/> after the first EOS keeps steady-state cost at zero.
    /// </summary>
    private void InstallDrainLatch(Pad leafSink)
    {
        leafSink.AddProbe(PadProbeType.EventDownstream, (_, info) =>
        {
            var ev = info.Event;
            if (ev is not null && ev.Type == EventType.Eos)
            {
                _drainTcs.TrySetResult();
                return PadProbeReturn.Remove;
            }
            return PadProbeReturn.Ok;
        });
    }

    /// <summary>Tracked mux input pair: the upstream queue.src pad + the mux's matched request sink. Used by <see cref="StopAsync"/> for targeted EOS injection.</summary>
    private readonly record struct MuxInput(string Media, string Encoding, Pad UpstreamSrc, Pad MuxSink);
}
