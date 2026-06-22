using System;
using System.Threading;
using Gst;
using Gst.App;
using Microsoft.Extensions.Logging;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// Managed <c>appsink → CopyRegion + stamp → appsrc</c> pump attaching the producer-running-time
/// <c>GstReferenceTimestampMeta</c> (<see href="../../../docs/adr/0061-unified-producer-time-overlay.md">ADR-0061</see>)
/// to each composited frame, immediately UPSTREAM of <c>dev_overlay_time</c> (<c>timeoverlay
/// time-mode=reference-timestamp</c>). Sits after the face-blur point (if any) and before the overlay, so
/// the overlay renders producer time and the timestamp is never blurred (ADR-0057 (c)).
///
/// <para>
/// <b>Why a bridge and not a pad probe.</b> A pad probe cannot stamp the meta: the post-compositor buffer
/// is NOT writable — GstVideoAggregator keeps a reference to its output buffer, so the buffer arriving at
/// the overlay has refcount &gt; 1 and <c>gst_buffer_add_meta</c> would assert. gstreamer-sharp also cannot
/// SWAP the buffer in a probe (its <c>PadProbeInfo</c> is marshalled by value). So a fresh, writable buffer
/// is produced here: <c>CopyRegion(GST_BUFFER_COPY_ALL)</c> is a SHALLOW clone (refcount 1, writable)
/// sharing the refcounted <c>GstMemory</c> — no frame bytes copied (the RawFanout idiom, ADR-0043) — onto
/// which the meta is added before the push.
/// </para>
///
/// <para>
/// <b>Timing is verbatim.</b> Strictly 1-in → 1-out; <c>CopyRegion</c> with the TIMESTAMPS flag carries
/// <c>Pts/Dts/Duration</c> unchanged, so sync / latency / RTP timing are exactly as without the bridge
/// (display-only stage). The stamped value is the SHARED producer running-time = <c>device-rebased PTS +
/// DeviceRebaseState.OffsetNs</c> (ADR-0059/0060): identical across the preview pipeline and every RTSP
/// client because they all rebase the SAME producer stream.
/// </para>
///
/// <para>
/// <b>Always forwards.</b> On the MAIN video path, so every buffer is pushed through — even before the
/// rebase offset latches (in that brief window the clone is forwarded WITHOUT a meta; the overlay shows 0
/// for those first frames only).
/// </para>
///
/// <para>
/// <b>Lifecycle.</b> The two elements (<c>dev_overlay_meta_sink</c>/<c>dev_overlay_meta_src</c>) are
/// declared in the factory launch string; this class only attaches the pump. The blocking-push deadlock
/// and its flush-start fix are identical to <see cref="BurstMixBridge"/> — see <see cref="Quiesce"/>.
/// </para>
/// </summary>
internal sealed class ProducerTimeStampBridge : IDisposable
{
    private static readonly EventId ConstructedEvent = new(5120, "Overlay-meta-bridge-constructed");
    private static readonly EventId StampEvent = new(5121, "Overlay-meta-bridge-stamp");

    private readonly ILogger _logger;
    private readonly string _device;
    private readonly DeviceRebaseState _rebaseState;
    private readonly Caps _referenceCaps;
    private readonly AppSink _appSink;
    private readonly AppSrc _appSrc;

    /// <summary>Teardown flag (0 = running, 1 = stopping); read at the top and just before the push so the
    /// pump stops feeding the appsrc once the media begins tearing down. Set by <see cref="Quiesce"/>.</summary>
    private int _stopped;

    /// <summary>Last caps handle pushed to the appsrc — set the appsrc caps only when the upstream caps change
    /// (compositor-native in the plain path, BGR after the blur bridge), avoiding per-buffer renegotiation churn.</summary>
    private IntPtr _lastCapsHandle;

    /// <summary>One-shot guard so the first successful stamp logs the producer-time value (diagnostic for ADR-0061).</summary>
    private bool _stampLogged;

    /// <param name="device">Device name (logging only).</param>
    /// <param name="rebaseState">The device's shared rebase state (ADR-0060) — supplies the latched offset to
    /// reconstruct producer running-time from the rebased buffer PTS.</param>
    /// <param name="referenceCaps">The reference caps tagging the meta; MUST equal the overlay's
    /// <c>reference-timestamp-caps</c> property (<see cref="DeviceLaunchBuilder.ProducerTimeReferenceCaps"/>).</param>
    /// <param name="logger">Borrowed host logger.</param>
    /// <param name="appSink">Launch-declared read-side <c>appsink</c> (<c>emit-signals=true</c> set in the launch).</param>
    /// <param name="appSrc">Launch-declared write-side <c>appsrc</c> the pump pushes stamped clones into.</param>
    public ProducerTimeStampBridge(string device, DeviceRebaseState rebaseState, Caps referenceCaps,
        ILogger logger, AppSink appSink, AppSrc appSrc)
    {
        ArgumentNullException.ThrowIfNull(rebaseState);
        ArgumentNullException.ThrowIfNull(referenceCaps);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(appSink);
        ArgumentNullException.ThrowIfNull(appSrc);
        _device = device;
        _rebaseState = rebaseState;
        _referenceCaps = referenceCaps;
        _logger = logger;
        _appSink = appSink;
        _appSrc = appSrc;
        _appSink.NewSample += (_, args) => { args.RetVal = OnNewSample(); };

        _logger.Log(LogLevel.Information, ConstructedEvent, exception: null,
            state: device, formatter: (s, _) => $"overlay-meta-bridge-constructed · device={s}");
    }

    /// <summary>
    /// Pull one buffer, shallow-clone it (writable, shared memory), stamp the producer-time meta onto the clone,
    /// and push it. Returns the <see cref="FlowReturn"/> for the appsink's <c>new-sample</c> signal. Tolerates
    /// teardown (Flushing/Eos) and never lets an exception escape the streaming thread.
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

            // Shallow clone (GST_BUFFER_COPY_ALL): refcount-1 (writable) clone sharing the refcounted
            // GstMemory (no frame-byte copy), carrying Pts/Dts/Duration verbatim (the RawFanout idiom,
            // ADR-0043). Disposing inBuf below is safe — the clone holds its own ref to the memory.
            var clone = inBuf.CopyRegion(
                BufferCopyFlags.Flags | BufferCopyFlags.Timestamps | BufferCopyFlags.Meta | BufferCopyFlags.Memory,
                0, unchecked((ulong)-1L));
            try
            {
                var pts = clone.Pts;
                var offset = _rebaseState.OffsetNs;
                if (pts != Gst.Constants.CLOCK_TIME_NONE && offset >= 0)
                {
                    // Shared producer running-time: identical across preview / RTSP because both rebase the SAME stream.
                    var producerTime = (ulong)((long)pts + offset);
                    clone.AddReferenceTimestampMeta(_referenceCaps, producerTime, Gst.Constants.CLOCK_TIME_NONE);
                    if (!_stampLogged)
                    {
                        _stampLogged = true;
                        _logger.Log(LogLevel.Information, StampEvent, exception: null,
                            state: (Device: _device, Pts: pts, Offset: offset, ProducerTime: producerTime),
                            formatter: (s, _) => $"overlay-meta-bridge-stamp OK · device={s.Device} pts={s.Pts} offset={s.Offset} producerTime={s.ProducerTime}");
                    }
                }
                // else: offset not yet latched — forward unstamped (overlay shows 0 for these first frames only).

                // Propagate the upstream caps to the appsrc on change (plain path = compositor-native; after the
                // blur bridge = BGR). A GstBuffer carries no caps, so the appsrc must declare them itself.
                var caps = sample.Caps;
                if (caps is not null && caps.Handle != _lastCapsHandle)
                {
                    _appSrc.Caps = caps;
                    _lastCapsHandle = caps.Handle;
                }

                if (Volatile.Read(ref _stopped) != 0)
                {
                    return FlowReturn.Ok;
                }
                var flow = _appSrc.PushBuffer(clone);
                // Flushing/Eos are normal during teardown — report OK so the streaming thread does not
                // surface a spurious error while the pipeline NULLs.
                return flow is FlowReturn.Ok or FlowReturn.Flushing or FlowReturn.Eos ? FlowReturn.Ok : flow;
            }
            finally
            {
                clone.Dispose();
            }
        }
        catch (Exception ex)
        {
            // Return Ok, not Error: Error marks the appsink errored and stops it draining — on a no-drop
            // sink that permanently stalls the device's video path. A dropped frame is the lesser harm
            // for a display-only diagnostic stage.
            _logger.LogError(ex, "overlay-meta-bridge sample handler threw — dropping frame · device={Device}", _device);
            return FlowReturn.Ok;
        }
    }

    /// <summary>
    /// Stop the pump AND unblock any in-flight blocking push so the owning pipeline can reach NULL — identical
    /// to <see cref="BurstMixBridge.Quiesce"/>: the pump runs on the appsink streaming thread, so a push blocked
    /// in the <c>block=true</c> appsrc would pin that thread and wedge the NULL transition. flush-start (not
    /// SetState(Null), which would join the src task) signals the appsrc flushing so the blocked push returns
    /// <c>FLOW_FLUSHING</c>. MUST be called BEFORE the owning pipeline starts its NULL transition. Idempotent.
    /// </summary>
    public void Quiesce()
    {
        Volatile.Write(ref _stopped, 1);
        try { _appSrc.SendEvent(Gst.Event.NewFlushStart()); }
        catch { /* element may already be torn down — the flag alone stops new pushes */ }
    }

    /// <summary>Quiesce (see <see cref="Quiesce"/>). The two pipeline elements are owned by the gst-rtsp-server
    /// media / preview pipeline; the bridge holds only managed state.</summary>
    public void Dispose() => Quiesce();
}
