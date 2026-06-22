using System;
using System.Runtime.InteropServices;
using System.Threading;
using Gst;
using Gst.App;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Lifecycle;
using RizoCast.MediaCore.Source.Preview;
using GstPipeline = Gst.Pipeline;
using Task = System.Threading.Tasks.Task;
using ValueTask = System.Threading.Tasks.ValueTask;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// One open device-preview connection's pipeline
/// (<see href="../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057</see> (d)):
/// a standalone <c>Parse.Launch</c> of <see cref="DeviceLaunchBuilder.BuildForPreview"/> — the SAME
/// composited + PROCESSED device output the RTSP mount streams (compositor, face-blur, overlay,
/// voice-anon, burst), terminated in <c>jpegenc → appsink</c> instead of encoders. JPEG frames latch
/// into <see cref="Frames"/>; the HTTP endpoint streams them as <c>multipart/x-mixed-replace</c>
/// (ADR-0021 mechanics).
///
/// <para>
/// <b>Audio-only device (ADR-0058).</b> A device with 0 video sources has no jpeg appsink (levels-only)
/// — this host skips the MJPEG read side and only the level tap publishes. The preview endpoint gates
/// audio-only devices with <c>device_video_absent</c> before reaching here, so this path is defensive;
/// it stays valid either way.
/// </para>
///
/// <para>
/// <b>Lifecycle = the HTTP connection.</b> Created per <c>GET /api/devices/{name}/preview</c> via
/// <see cref="DevicePreviewFactory"/>. <see cref="StartAsync"/> acquires one <c>"compose"</c> refcount
/// per distinct device source (so a preview next to a live RTSP client opens the shared producers ONCE
/// — refcount by sourceId, ADR-0011/0042) and drives the pipeline to PLAYING; <see cref="DisposeAsync"/>
/// tears it down NULL→dispose and releases the handles (last release per source arms its 15 s grace).
/// The wiring is the REUSED <see cref="DeviceMediaBinding"/>: it never touches pipeline state, so it
/// binds this self-built pipeline exactly as a gst-rtsp-server media.
/// </para>
///
/// <para>
/// <b>Known cost.</b> A preview next to a live RTSP mount runs a SECOND compositor + processing pass
/// (it does NOT double the encode — the preview graph has no encoder).
/// </para>
///
/// <para>
/// <b>GLib MainLoop (ADR-0028).</b> This pipeline's managed wrappers rely on the process MainLoop for
/// finalizer drain — Source.Host always has one via <c>RtspServerHost</c>'s loop thread.
/// </para>
/// </summary>
public sealed class DevicePreviewHost : IAsyncDisposable
{
    private static readonly EventId PreviewStartEvent = new(5720, "Device-preview-start");
    private static readonly EventId PreviewStopEvent = new(5721, "Device-preview-stop");
    private static readonly EventId PreviewFaultEvent = new(5722, "Device-preview-fault");

    private readonly SourceConfig _config;
    private readonly VirtualDevice _device;
    private readonly ICapturePipelineHost _pipelineHost;
    private readonly ICaptureLifecycle _lifecycle;
    private readonly DeviceLevelsSnapshotStore _levelsStore;
    private readonly ILogger _logger;

    private GstPipeline? _pipeline;
    private DeviceMediaBinding? _binding;
    private DeviceLevelTap? _levelTap;
    private AppSink? _appSink;
    /// <summary>GC root for the appsink's NewSample handler — the native signal holds a function pointer into it for the pipeline's lifetime (ADR-0028 bug class).</summary>
    private NewSampleHandler? _newSampleHandler;
    private int _disposed;

    internal DevicePreviewHost(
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

    /// <summary>
    /// Single-JPEG-frame latch the appsink writes into and the MJPEG endpoint awaits on
    /// (<see cref="PreviewFrameStore.WaitForUpdateAsync"/> — shared-TCS pulse). <see cref="PreviewFrameStore.Clear"/>
    /// doubles as the "stream ended" signal on fault/teardown, so the endpoint loop exits without polling.
    /// </summary>
    public PreviewFrameStore Frames { get; } = new();

    /// <summary>
    /// Build + wire + start the preview pipeline. Blocking acquire semantics mirror
    /// <see cref="DeviceMediaBinding.WireAndAcquire"/> (bounded producer opens — this runs on an
    /// ASP.NET request thread, never the GLib loop). On any failure the partial state is torn down
    /// before the throw propagates, so a failed preview never leaks source acquires.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var launch = DeviceLaunchBuilder.BuildForPreview(_config, _device);
            _logger.Log(LogLevel.Information, PreviewStartEvent, exception: null,
                state: (_device.Name, launch),
                formatter: (s, _) => $"device-preview-start · device={s.Name} · launch={s.launch}");

            // Same parser the RTSP factory uses, so a preview-validated topology matches the mount minus
            // the sink stage (ADR-0044).
            _pipeline = (GstPipeline)Parse.Launch(launch);

            // The REUSED RTSP wiring (acquire compose handles, register cell/mic appsrcs on fan-outs, link
            // dynamic deinterleave pads, attach blur/voice-anon/burst pumps). Must run BEFORE PLAYING so no
            // appsink emits unhandled and no pad-added fires unsubscribed.
            _binding = new DeviceMediaBinding(_config, _device, _pipelineHost, _lifecycle, _levelsStore, _logger);
            _binding.WireAndAcquire(_pipeline, cancellationToken);
            // Level-publishing tap: attached HERE (not in WireAndAcquire) because the RTSP media's bus is
            // only stable post-prepare (see DeviceMediaBinding.AttachLevelTap). This standalone pipeline is
            // never re-parented, so its bus is already final.
            _binding.AttachLevelTap(_pipeline);

            // Audio-only preview (ADR-0058): the levels-only launch carries NO jpeg appsink, so skip the
            // MJPEG read side; the publishing level tap above is the preview's only output.
            if (_device.VideoSourceIds.Count > 0)
            {
                _appSink = (AppSink?)_pipeline.GetByName(DeviceLaunchBuilder.PreviewSinkName)
                    ?? throw new InvalidOperationException(
                        $"Device '{_device.Name}' preview: appsink '{DeviceLaunchBuilder.PreviewSinkName}' not found (launch/host drift).");
                _appSink.EmitSignals = true;
                _newSampleHandler = OnNewSample;
                _appSink.NewSample += _newSampleHandler;
            }

            // The binding already attached the PUBLISHING tap for audio-carrying devices (same bus). This
            // pipeline has no other bus consumer, so errors would vanish silently — attach a second,
            // ERROR-ONLY tap that faults the stream. Sync-message emission is refcounted, so they coexist.
            _levelTap = new DeviceLevelTap(_pipeline.Bus, _device.Name, _levelsStore, _logger, onError: Fault, publishLevels: false);

            var setRet = _pipeline.SetState(State.Playing);
            if (setRet == StateChangeReturn.Failure)
            {
                throw new InvalidOperationException($"device-preview pipeline state→Playing failed (device '{_device.Name}').");
            }
            // No GetState wait: the graph is live (is-live appsrcs ⇒ NO_PREROLL) and producers confirmed
            // their first buffer during acquire — the first JPEG in Frames is the readiness signal, and a
            // wedged graph surfaces through the error tap (Fault → Frames.Clear).
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// appsink <c>new-sample</c> handler: copy the JPEG payload out of the GStreamer buffer and latch
    /// it. The byte[] is the only per-frame allocation; sample/buffer wrappers are disposed
    /// deterministically so native refs never wait on the GC.
    /// </summary>
    private void OnNewSample(object? o, NewSampleArgs args)
    {
        try
        {
            using var sample = _appSink?.PullSample();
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
            if (!buffer.Map(out var mapInfo, MapFlags.Read))
            {
                args.RetVal = FlowReturn.Error;
                return;
            }
            try
            {
                var size = (int)mapInfo.Size;
                if (size > 0 && mapInfo.DataPtr != IntPtr.Zero)
                {
                    var bytes = new byte[size];
                    Marshal.Copy(mapInfo.DataPtr, bytes, 0, size);
                    Frames.Set(bytes);
                }
            }
            finally
            {
                buffer.Unmap(mapInfo);
            }
            args.RetVal = FlowReturn.Ok;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "device-preview NewSample handler threw — dropping frame · device={Device}", _device.Name);
            args.RetVal = FlowReturn.Error;
        }
    }

    /// <summary>Bus-error path: log + end the stream. <see cref="PreviewFrameStore.Clear"/> wakes the endpoint's frame wait with null, which closes the HTTP response and disposes this host.</summary>
    private void Fault(string message)
    {
        _logger.Log(LogLevel.Error, PreviewFaultEvent, exception: null,
            state: (_device.Name, message),
            formatter: (s, _) => $"device-preview-fault · device={s.Name} · {s.message}");
        Frames.Clear();
    }

    /// <summary>
    /// Teardown in load-bearing order (ADR-0028 / ADR-0043 §Decision 4): detach the appsink pump and
    /// error tap, release the binding (stops the processing-bridge pumps FIRST, unregisters the fan-out
    /// consumers, then releases the compose handles → 15 s grace per source), and only then drive the
    /// pipeline NULL → dispose. Idempotent via CAS.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
        {
            return;
        }

        if (_appSink is not null && _newSampleHandler is not null)
        {
            try { _appSink.NewSample -= _newSampleHandler; } catch { /* signal already severed */ }
        }
        _newSampleHandler = null;
        // Drop the appsink wrapper before the pipeline is torn down — the callback is already severed, so
        // no native ref outlives the pipeline (ADR-0028: clear handles before NULL, not after).
        _appSink = null;

        _levelTap?.Dispose();
        _levelTap = null;

        if (_binding is not null)
        {
            await _binding.ReleaseAsync().ConfigureAwait(false);
            _binding = null;
        }

        if (_pipeline is not null)
        {
            try { _pipeline.SetState(State.Null); }
            catch (Exception ex) { _logger.LogError(ex, "device-preview SetState(Null) threw · device={Device}", _device.Name); }
            _pipeline.Dispose();
            _pipeline = null;
        }

        // Wake any endpoint still awaiting a frame so the HTTP response ends deterministically.
        Frames.Clear();

        _logger.Log(LogLevel.Information, PreviewStopEvent, exception: null,
            state: _device.Name, formatter: (n, _) => $"device-preview-stop · device={n} (compose handles released → grace)");
    }
}

/// <summary>
/// DI factory bundling the internal media-plane dependencies a <see cref="DevicePreviewHost"/> needs,
/// so the API layer can create per-connection preview hosts without referencing internal types
/// (<c>ICapturePipelineHost</c> is internal by design — Source → MediaCore.Source through public seams).
/// </summary>
public sealed class DevicePreviewFactory
{
    private readonly ICapturePipelineHost _pipelineHost;
    private readonly ICaptureLifecycle _lifecycle;
    private readonly DeviceLevelsSnapshotStore _levelsStore;
    private readonly ILogger _logger;

    internal DevicePreviewFactory(
        ICapturePipelineHost pipelineHost,
        ICaptureLifecycle lifecycle,
        DeviceLevelsSnapshotStore levelsStore,
        ILoggerFactory loggerFactory)
    {
        _pipelineHost = pipelineHost;
        _lifecycle = lifecycle;
        _levelsStore = levelsStore;
        _logger = loggerFactory.CreateLogger<DevicePreviewHost>();
    }

    /// <summary>Create a NOT-yet-started preview host for one connection. Caller owns it: <see cref="DevicePreviewHost.StartAsync"/> then <see cref="DevicePreviewHost.DisposeAsync"/> in a finally.</summary>
    public DevicePreviewHost Create(SourceConfig config, VirtualDevice device)
        => new(config, device, _pipelineHost, _lifecycle, _levelsStore, _logger);
}
