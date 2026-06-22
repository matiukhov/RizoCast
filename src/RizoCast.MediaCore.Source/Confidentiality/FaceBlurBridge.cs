using System;
using System.Runtime.InteropServices;
using System.Threading;
using Gst;
using Gst.App;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using RizoCast.Contracts.Source;

namespace RizoCast.MediaCore.Source.Confidentiality;

/// <summary>
/// Managed <c>appsink → OpenCvSharp → appsrc</c> pump applying best-effort face blur on a virtual
/// device's composited video output, between compositor and the (optional) overlay/encoder head
/// (<see href="../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057 (c)</see> —
/// device-anchored: blur runs once per device on the output canvas, which lifted the desktop-source
/// restriction). CV mechanics and the rejection of in-place pad-probe mutation are recorded in
/// <see href="../../../docs/adr/0035-source-confidentiality-face-blur.md">ADR-0035</see> §Decision 2.
///
/// <para>
/// <b>Topology.</b> The two elements are declared in the factory launch string
/// (<see cref="!:RizoCast.MediaCore.Source.Pipeline.DeviceLaunchBuilder"/> — <c>dev_blur_sink</c>/<c>dev_blur_src</c>,
/// BGR canvas caps + tuning props inline) because the device pipeline is built by gst-rtsp-server's
/// <c>gst_parse_launch</c>, not managed bin assembly.
/// <see cref="!:RizoCast.MediaCore.Source.Pipeline.DeviceMediaBinding"/> resolves the pair by name at
/// media-configure and wraps this class around them; the only link between the two sub-graphs is the
/// <see cref="OnNewSample"/> handler. The launch pins <c>BGR</c> at device output W×H on both elements
/// — BGR is the OpenCvSharp-native layout (<see cref="FaceBlurProcessor"/> uses a <c>CV_8UC3</c> Mat),
/// so the pump blurs with zero per-frame format conversion.
/// </para>
///
/// <para>
/// <b>Timing is load-bearing.</b> The pushed buffer copies <c>Pts/Dts/Duration</c> verbatim (1 in →
/// 1 out), keeping video in the same running-time domain as the device's audio so A/V stays valid
/// (ADR-0035 §Decision 3).
/// </para>
///
/// <para>
/// <b>No frame dropping.</b> On the device's main video path: the appsink does not drop (launch
/// <c>max-buffers=2</c> without <c>drop</c>), so if blur can't keep up backpressure propagates
/// upstream — the documented overload mode (ADR-0035 §Consequences), not silent gaps. Cost is bounded
/// by the device output canvas (ADR-0057 (c)).
/// </para>
///
/// <para>
/// <b>Fail-fast model guard.</b> The detector is constructed first: a missing ONNX/Haar model asset
/// under <c>{BaseDirectory}/models/</c> throws here (<c>pipeline_build_failed</c>) at media-configure,
/// so the mount soft-fails loudly instead of streaming an unblurred feed.
/// </para>
/// </summary>
internal sealed class FaceBlurBridge : IDisposable
{
    private static readonly EventId ConstructedEvent = new(5120, "Face-blur-bridge-constructed");

    private readonly ILogger _logger;
    private readonly int _width;
    private readonly int _height;

    private readonly IFaceDetector _detector;
    private readonly FaceBlurProcessor _processor;

    private readonly AppSink _appSink;
    private readonly AppSrc _appSrc;

    /// <summary>Teardown flag (0 = running, 1 = stopping); checked in <see cref="OnNewSample"/> so the
    /// appsink streaming thread stops feeding the appsrc once teardown begins.</summary>
    private int _stopped;

    /// <param name="width">Device output canvas width (<c>devices[].output.width</c>) — the launch-declared bridge caps pin exactly this.</param>
    /// <param name="height">Device output canvas height (<c>devices[].output.height</c>).</param>
    /// <param name="cfg">Confidentiality config; <see cref="ConfidentialityConfig.Enabled"/> is already known true (the launch only declares the pair under the same gate).</param>
    /// <param name="logger">Borrowed host logger.</param>
    /// <param name="appSink">Launch-declared read-side <c>appsink</c> (<c>emit-signals=true</c> in the launch — this ctor only subscribes the handler).</param>
    /// <param name="appSrc">Launch-declared write-side <c>appsrc</c> the pump pushes blurred frames into.</param>
    /// <exception cref="InvalidOperationException">Frame dimensions are non-positive, or the detector
    /// model asset is missing (<see cref="FaceDetectorFactory"/>) — surfaces as
    /// <c>pipeline_build_failed</c> at media-configure (mount soft-fail, never silent disable).</exception>
    public FaceBlurBridge(int width, int height, ConfidentialityConfig cfg, ILogger logger, AppSink appSink, AppSrc appSrc)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(appSink);
        ArgumentNullException.ThrowIfNull(appSrc);
        _logger = logger;
        _width = width;
        _height = height;
        if (_width <= 0 || _height <= 0)
        {
            throw new InvalidOperationException(
                $"FaceBlurBridge requires positive frame dimensions; got {_width}x{_height}.");
        }

        // Fall back to ConfidentialityConfig defaults when a field is absent/non-positive. JSON
        // deserialization leaves properties missing from the document at default(T)=0 (record C#
        // initializers are not applied), so a minimal `{ "enabled": true }` arrives with zeroed
        // tunables that would otherwise floor to detect-EVERY-frame at FULL canvas width (~17 MB/s
        // native OpenCV DNN working-set growth). Consumption-time hardening, not save-time
        // validation (ADR-0010 untouched).
        if (cfg.DetectEveryNFrames < 1 || cfg.DownscaleWidth < 1)
        {
            cfg = cfg with
            {
                DetectEveryNFrames = cfg.DetectEveryNFrames < 1 ? 4 : cfg.DetectEveryNFrames,
                DownscaleWidth = cfg.DownscaleWidth < 1 ? 320 : cfg.DownscaleWidth,
            };
        }

        // Detector + processor first — the most likely failure (missing model asset) should throw
        // before the pump is attached, so a failed media-configure attaches nothing.
        _detector = FaceDetectorFactory.Create(cfg, AppContext.BaseDirectory);
        try
        {
            _processor = new FaceBlurProcessor(_detector, cfg);

            // Elements + their caps/tuning props are declared in the factory launch string; this
            // class only attaches the pump. Caller must attach BEFORE the media reaches PLAYING so
            // no sample is emitted without a subscribed handler.
            _appSink = appSink;
            _appSrc = appSrc;
            _appSink.NewSample += (_, args) => { args.RetVal = OnNewSample(); };
        }
        catch
        {
            // Dispose the detector's native model handle if pump attachment fails after the
            // detector opened (leak guard).
            _detector.Dispose();
            throw;
        }

        _logger.Log(Microsoft.Extensions.Logging.LogLevel.Information, ConstructedEvent,
            exception: null,
            state: (_width, _height, cfg.Detector, cfg.Method),
            formatter: (s, _) => $"face-blur-bridge-constructed · canvas={s.Item1}x{s.Item2} detector={s.Item3} method={s.Item4}");
    }

    /// <summary>
    /// Pull one frame, blur it in place (on the managed copy), and push a fresh buffer with the
    /// original timing. Returns the <see cref="FlowReturn"/> for the appsink's <c>new-sample</c>
    /// signal. Tolerates teardown (Flushing/Eos) and never lets an exception escape the streaming
    /// thread.
    /// </summary>
    private FlowReturn OnNewSample()
    {
        if (Volatile.Read(ref _stopped) != 0)
        {
            return FlowReturn.Ok;
        }
        try
        {
            using var sample = _appSink.PullSample();
            if (sample is null)
            {
                return FlowReturn.Eos;
            }
            using var inBuf = sample.Buffer;
            if (inBuf is null)
            {
                return FlowReturn.Ok;
            }
            if (!inBuf.Map(out var map, MapFlags.Read))
            {
                return FlowReturn.Error;
            }

            byte[] bytes;
            ulong pts, dts, dur;
            int step;
            try
            {
                var size = (int)map.Size;
                bytes = new byte[size];
                Marshal.Copy(map.DataPtr, bytes, 0, size);
                pts = inBuf.Pts;
                dts = inBuf.Dts;
                dur = inBuf.Duration;
                // BGR rows may be padded to a 4-byte boundary, so derive the real stride from the
                // buffer size instead of assuming width*3 (FromPixelData needs it).
                step = _height > 0 && size % _height == 0 ? size / _height : _width * 3;
            }
            finally
            {
                inBuf.Unmap(map);
            }

            // Wrap the pinned bytes as a BGR Mat header (no copy) and blur in place. Pin across
            // Process so the GC can't move the array under the native Mat view.
            var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                using var frame = Mat.FromPixelData(_height, _width, MatType.CV_8UC3, handle.AddrOfPinnedObject(), step);
                _processor.Process(frame);
            }
            finally
            {
                handle.Free();
            }

            if (Volatile.Read(ref _stopped) != 0)
            {
                return FlowReturn.Ok;
            }

            // Fresh buffer, never in-place mutation (ADR-0035 §Decision 2). Timing copied verbatim.
            var outBuf = new Gst.Buffer(bytes);
            try
            {
                outBuf.Pts = pts;
                outBuf.Dts = dts;
                outBuf.Duration = dur;
                var flow = _appSrc.PushBuffer(outBuf);
                // Flushing/Eos are normal during teardown — report OK so the streaming thread does
                // not surface a spurious error while the pipeline NULLs.
                return flow is FlowReturn.Ok or FlowReturn.Flushing or FlowReturn.Eos ? FlowReturn.Ok : flow;
            }
            finally
            {
                outBuf.Dispose();
            }
        }
        catch (Exception ex)
        {
            // Return Ok, not Error: returning Error from new-sample marks the appsink errored and
            // stops it draining — on this no-drop max-buffers=2 sink that is a PERMANENT stall of
            // the whole device compositor (every RTSP client freezes). A single dropped frame is
            // the lesser harm for a best-effort blur stage (ADR-0035 §Consequences).
            _logger.LogError(ex, "faceblur-bridge sample handler threw — dropping frame");
            return FlowReturn.Ok;
        }
    }

    /// <summary>
    /// Stop the pump AND unblock any in-flight blocking push (see
    /// <see cref="Pipeline.BurstMixBridge.Quiesce"/> for the full mechanism: a push blocked in the
    /// <c>block=true</c> appsrc pins the streaming thread's stream locks and deadlocks the pipeline's
    /// NULL transition). MUST run BEFORE the owning pipeline's NULL transition. Idempotent; does NOT
    /// dispose the detector (frames may still be in flight until the pipeline quiesces — Dispose does).
    /// </summary>
    public void Quiesce()
    {
        Volatile.Write(ref _stopped, 1);
        // flush-start (NOT SetState(Null)): SetState joins the appsrc's src-pad task, which may itself
        // be executing a DOWNSTREAM bridge's pump blocked in the next appsrc — a join would just move
        // the deadlock. flush-start marks the source flushing and signals its queue cond without
        // joining; the blocked push returns FLOW_FLUSHING and tasks wind down when the pipeline NULLs.
        try { _appSrc.SendEvent(Gst.Event.NewFlushStart()); }
        catch { /* element may already be torn down — the flag alone stops new pushes */ }
    }

    /// <summary>Quiesce (see <see cref="Quiesce"/>) and dispose the detector's native model. The two
    /// pipeline elements are owned by the gst-rtsp-server media / preview pipeline; the bridge holds
    /// only the detector's native handle.</summary>
    public void Dispose()
    {
        Quiesce();
        _detector.Dispose();
    }
}
