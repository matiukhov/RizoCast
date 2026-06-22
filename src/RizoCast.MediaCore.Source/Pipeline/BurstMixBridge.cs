using System;
using System.Runtime.InteropServices;
using System.Threading;
using Gst;
using Gst.App;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Source;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// Managed <c>appsink → sum → appsrc</c> pump adding the diagnostic instrumentation burst onto a
/// virtual device's audio track 0, between the track's interleave head and its encoder
/// (<see href="../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057 (c)</see> —
/// device-anchored; one burst per device, not per track). Replaced the old <c>audiomixer + burst
/// appsrc</c> path whose 200 ms aggregator latency put audio ~150 ms behind video
/// (<see href="../../../docs/adr/0056-burst-mix-bridge-eliminate-av-skew.md">ADR-0056</see>).
///
/// <para>
/// <b>Topology.</b> The two elements are declared in the factory launch string
/// (<see cref="DeviceLaunchBuilder"/> — <c>dev_burst_sink_t0</c>/<c>dev_burst_src_t0</c>, caps + tuning
/// props inline) because the device pipeline is built by gst-rtsp-server's <c>gst_parse_launch</c>, not
/// managed bin assembly. <see cref="DeviceMediaBinding"/> resolves the pair by name at media-configure
/// and wraps this class around them; the only link between the two sub-graphs is <see cref="OnNewSample"/>.
/// The track PCM is F32LE at the 48 kHz working rate (launch caps pin it).
/// </para>
///
/// <para>
/// <b>Timing is verbatim.</b> Strictly 1-in → 1-out with the same sample count (summing does not change
/// framing), so <c>Pts/Dts/Duration</c> are copied verbatim. No aggregator, no second live source, no
/// added latency. The burst WINDOW is keyed off SHARED producer running-time (<c>device-rebased PTS +
/// DeviceRebaseState.OffsetNs</c>, <see href="../../../docs/adr/0061-unified-producer-time-overlay.md">ADR-0061</see>)
/// so it stays aligned with the producer-time <c>timeoverlay</c> (00:10/00:20/… marks); keying off the
/// raw rebased PTS instead drifted bursts later by the latched offset.
/// </para>
///
/// <para>
/// <b>No in-place mutation.</b> The handler copies the mapped bytes into a fresh <c>byte[]</c>, sums the
/// burst in, and pushes <c>new Gst.Buffer(byte[])</c> — the fresh-buffer pattern of face-blur / voice-anon
/// (ADR-0035/0036, ADR-0022 refleak fix), sidestepping the wrapper-to-native refcount failures of
/// in-place pad-probe mutation.
/// </para>
///
/// <para>
/// <b>No frame dropping.</b> The appsink does not drop (launch <c>max-buffers=4</c> without <c>drop</c>):
/// a slow handler back-pressures rather than losing audio (recording can't tolerate gaps).
/// Source-kind-agnostic per ADR-0057 (c): inserted at track 0 regardless of whether the track's sources
/// are real mics or test-audio.
/// </para>
/// </summary>
internal sealed class BurstMixBridge : IDisposable
{
    private static readonly EventId ConstructedEvent = new(5110, "Burst-mix-bridge-constructed");
    private static readonly EventId BurstFiredEvent = new(5112, "Burst-mix-bridge-burst");

    /// <summary>
    /// Burst signal carrier frequency. 3 kHz: above the routing-tone plan
    /// (<c>CaptureSourceFactory.RoutingToneFrequencies</c>, ≤ 1.7 kHz) with &gt; 1 kHz of guard band so a
    /// Goertzel filter discriminates burst events from routing tones, yet inside the narrowband band
    /// (&lt; 3.4 kHz) so it survives audibly on 16 kHz monitoring paths (BT/HFP headset output, Nyquist
    /// 8 kHz). An earlier 8 kHz carrier sat AT that Nyquist edge and was attenuated to near-silence
    /// there. This is the REQUESTED frequency — the ctor clamps the effective value to
    /// <c>min(this, sampleRate/4)</c> (never bites at 48 kHz). The integration-test <c>BurstDetector</c>
    /// target frequency MUST track this value.
    /// </summary>
    internal const double BurstFrequencyHz = 3000.0;

    /// <summary>
    /// Burst duration in milliseconds. 100 ms is long enough for a 50 ms Goertzel integration
    /// window to capture the burst cleanly with overlap on either side, and short enough that
    /// bursts at 10 s intervals look like discrete events rather than a modulated signal.
    /// </summary>
    internal const int BurstDurationMs = 100;

    /// <summary>
    /// Burst-tone amplitude (linear, 1.0 = full-scale) ≈ -4 dBFS — +6 dB above the 0.3 routing-tone
    /// amplitude. Summing this onto a live capture buffer can clip if the captured sample is already
    /// near full scale; the bridge clamps post-sum to the format range. Worst case: 100 ms of mild
    /// clipping every <c>IntervalSec</c> — acceptable for diagnostic instrumentation.
    /// </summary>
    internal const double BurstAmplitude = 0.7;

    private readonly ILogger _logger;
    private readonly int _sampleRate;
    private readonly int _channels;
    private readonly SampleFormat _format;
    private readonly int _bytesPerSample;
    private readonly int _intervalSec;
    private readonly double _burstDurationSec;
    private readonly int _burstSamples;
    private readonly double _effectiveBurstFreq;
    private readonly float[] _burstSine;

    private readonly AppSink _appSink;
    private readonly AppSrc _appSrc;

    /// <summary>
    /// The device's shared rebase state (<see href="../../../docs/adr/0060-per-device-timeline-rebase.md">ADR-0060</see>).
    /// The buffer PTS here is device-rebased (timeline ~0), but the diagnostic <c>timeoverlay</c> renders
    /// SHARED producer running-time (<see href="../../../docs/adr/0061-unified-producer-time-overlay.md">ADR-0061</see>)
    /// = <c>device-rebased PTS + OffsetNs</c>. The burst window is keyed off the SAME producer running-time
    /// so bursts land on whole-<c>IntervalSec</c> marks of the overlay clock; keying off the raw rebased
    /// PTS made them drift later by the latched offset (the producer uptime at first buffer).
    /// </summary>
    private readonly DeviceRebaseState _rebaseState;

    /// <summary>Teardown flag (0 = running, 1 = stopping); checked in <see cref="OnNewSample"/> so the appsink streaming thread stops feeding the appsrc once teardown begins.</summary>
    private int _stopped;

    private long _burstWindowCount;

    /// <param name="format">The track's PCM shape — F32LE at the 48 kHz working rate with the track's channel count (the launch-declared bridge caps pin exactly this, see <see cref="DeviceLaunchBuilder"/>). Supplies sample rate / channel count for the burst math.</param>
    /// <param name="intervalSec">Burst interval in seconds; the caller guarantees &gt; 0 (gated on <c>Instrumentation.Burst.IntervalSec &gt; 0</c>).</param>
    /// <param name="logger">Borrowed host logger.</param>
    /// <param name="appSink">Launch-declared read-side <c>appsink</c> (<c>emit-signals=true</c> in the launch — this ctor only subscribes the handler).</param>
    /// <param name="appSrc">Launch-declared write-side <c>appsrc</c> the pump pushes summed buffers into.</param>
    /// <exception cref="InvalidOperationException"><paramref name="intervalSec"/> ≤ 0 or an unsupported <see cref="SampleFormat"/> — surfaces as <c>pipeline_build_failed</c> fail-fast.</exception>
    public BurstMixBridge(AudioFormat format, int intervalSec, DeviceRebaseState rebaseState, ILogger logger, AppSink appSink, AppSrc appSrc)
    {
        ArgumentNullException.ThrowIfNull(appSink);
        ArgumentNullException.ThrowIfNull(appSrc);
        ArgumentNullException.ThrowIfNull(format);
        ArgumentNullException.ThrowIfNull(rebaseState);
        ArgumentNullException.ThrowIfNull(logger);
        if (intervalSec <= 0)
        {
            throw new InvalidOperationException(
                $"BurstMixBridge requires IntervalSec > 0; got {intervalSec}. Caller must not construct the bridge when Burst.Enabled=false or IntervalSec=0.");
        }
        _logger = logger;
        _rebaseState = rebaseState;
        _sampleRate = format.SampleRate;
        _channels = format.ChannelCount;
        _format = format.SampleFormat;
        _intervalSec = intervalSec;
        _burstDurationSec = BurstDurationMs / 1000.0;

        // Clamp effective frequency to min(BurstFrequencyHz, sampleRate/4): at exactly Nyquist the sine
        // samples to zero and the burst is inaudible. At 48 kHz the clamp does not bite.
        _effectiveBurstFreq = Math.Min(BurstFrequencyHz, _sampleRate / 4.0);
        _burstSamples = (int)Math.Round(_burstDurationSec * _sampleRate);

        // Precompute one full burst's sine (amplitude folded in), allocated once. Each burst window
        // indexes this from 0 (a zero crossing) — stateless per sample.
        _burstSine = new float[_burstSamples];
        for (var i = 0; i < _burstSamples; i++)
        {
            var t = i / (double)_sampleRate;
            _burstSine[i] = (float)(BurstAmplitude
                * Math.Sin(2.0 * Math.PI * _effectiveBurstFreq * t));
        }

        // GStreamer S24LE is packed 24-bit (3 bytes); S16=2, S32/F32=4. All four members of the closed
        // SampleFormat enum are handled in MixBurstWindow; a new member fails loud here and there.
        _bytesPerSample = _format switch
        {
            SampleFormat.S16Le => sizeof(short),
            SampleFormat.S24Le => 3,
            SampleFormat.S32Le => sizeof(int),
            SampleFormat.F32Le => sizeof(float),
            _ => throw new InvalidOperationException($"BurstMixBridge bytesPerSample missing for {_format} — widen the switch when a new SampleFormat is added to the closed enum."),
        };

        // Elements + their caps/tuning props are declared in the factory launch string; this class
        // only attaches the pump. Caller must attach BEFORE the media reaches PLAYING.
        _appSink = appSink;
        _appSrc = appSrc;
        _appSink.NewSample += (_, args) => { args.RetVal = OnNewSample(); };

        _logger.Log(LogLevel.Information, ConstructedEvent,
            exception: null,
            state: (_sampleRate, _channels, _format, _intervalSec, _effectiveBurstFreq),
            formatter: (s, _) => $"burst-mix-bridge-constructed · sampleRate={s.Item1} channels={s.Item2} format={s.Item3} intervalSec={s.Item4} burstFreqHz={s.Item5:F0}");
    }

    /// <summary>
    /// Pull one buffer, sum the burst into a copy of its samples, and push a fresh buffer with the
    /// original timing. Returns the <see cref="FlowReturn"/> for the appsink's <c>new-sample</c> signal.
    /// Tolerates teardown (Flushing/Eos) and never lets an exception escape the streaming thread.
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
            try
            {
                var size = (int)map.Size;
                bytes = new byte[size];
                Marshal.Copy(map.DataPtr, bytes, 0, size);
                pts = inBuf.Pts;
                dts = inBuf.Dts;
                dur = inBuf.Duration;
            }
            finally
            {
                inBuf.Unmap(map);
            }

            // Sum the burst onto copied samples whose running-time falls inside a burst window. The PTS
            // here is device-rebased (timeline ~0), but timeoverlay renders SHARED producer running-time
            // = rebased PTS + OffsetNs (ADR-0061). Key the window off the SAME producer running-time so
            // bursts land on whole-IntervalSec overlay marks; the raw rebased PTS drifted them later by
            // OffsetNs. If the offset has not latched yet (-1), fall back to the rebased PTS.
            var offset = _rebaseState.OffsetNs;
            var burstPts = offset >= 0 ? (ulong)((long)pts + offset) : pts;
            MixBurstWindow(bytes, burstPts);

            if (Volatile.Read(ref _stopped) != 0)
            {
                return FlowReturn.Ok;
            }

            // Fresh buffer, never in-place mutation (ADR-0035/0036). Timing copied verbatim — 1-in-1-out.
            var outBuf = new Gst.Buffer(bytes);
            try
            {
                outBuf.Pts = pts;
                outBuf.Dts = dts;
                outBuf.Duration = dur;
                var flow = _appSrc.PushBuffer(outBuf);
                // Flushing/Eos are normal during teardown — report OK so the streaming thread does not
                // surface a spurious error while the pipeline NULLs.
                return flow is FlowReturn.Ok or FlowReturn.Flushing or FlowReturn.Eos ? FlowReturn.Ok : flow;
            }
            finally
            {
                outBuf.Dispose();
            }
        }
        catch (Exception ex)
        {
            // Return Ok, not Error: Error from new-sample marks the appsink errored and stops it
            // draining — on a no-drop sink that permanently stalls the device's audio path. A dropped
            // buffer is the lesser harm for a diagnostics-only stage (ADR-0056).
            _logger.LogError(ex, "burst-mix-bridge sample handler threw — dropping buffer");
            return FlowReturn.Ok;
        }
    }

    /// <summary>
    /// Sum the precomputed burst sine onto every channel of each frame whose running-time sits in a burst
    /// window <c>[k·intervalSec, k·intervalSec + 100 ms)</c> for integer <c>k ≥ 1</c> (k=0 skipped — no
    /// burst at session start). Read-modify-write with per-format clamp; frames outside every window pass
    /// through untouched.
    /// </summary>
    private void MixBurstWindow(byte[] bytes, ulong ptsNs)
    {
        var frames = bytes.Length / (_channels * _bytesPerSample);
        var tSecBase = ptsNs / 1_000_000_000.0;
        var sampleStepSec = 1.0 / _sampleRate;
        var fired = false;
        for (var i = 0; i < frames; i++)
        {
            var tSec = tSecBase + i * sampleStepSec;
            if (tSec < _intervalSec) continue;             // k = 0 window skip
            var phase = tSec % _intervalSec;
            if (phase >= _burstDurationSec) continue;       // outside the 100 ms window

            fired = true;
            var sineIdx = (int)(phase * _sampleRate);
            if (sineIdx >= _burstSamples) sineIdx = _burstSamples - 1;
            var burst = _burstSine[sineIdx];

            // Burst added to EVERY channel (BurstDetector triggers on any probed channel). Sum into the
            // existing sample, then clamp to the format range.
            var offsetBytes = i * _channels * _bytesPerSample;
            switch (_format)
            {
                case SampleFormat.S16Le:
                {
                    var add = (int)(burst * short.MaxValue);
                    for (var ch = 0; ch < _channels; ch++)
                    {
                        var idx = offsetBytes + ch * sizeof(short);
                        var s = (short)(bytes[idx] | (bytes[idx + 1] << 8));
                        var sum = s + add;
                        if (sum > short.MaxValue) sum = short.MaxValue;
                        else if (sum < short.MinValue) sum = short.MinValue;
                        bytes[idx] = (byte)(sum & 0xFF);
                        bytes[idx + 1] = (byte)((sum >> 8) & 0xFF);
                    }
                    break;
                }
                case SampleFormat.S24Le:
                {
                    // Packed 24-bit signed, range ±(2^23−1). Read 3 bytes, sign-extend bit 23, add, clamp.
                    var add = (int)(burst * 8388607.0);
                    for (var ch = 0; ch < _channels; ch++)
                    {
                        var idx = offsetBytes + ch * 3;
                        var v = bytes[idx] | (bytes[idx + 1] << 8) | (bytes[idx + 2] << 16);
                        if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000); // sign-extend
                        var sum = v + add;
                        if (sum > 8388607) sum = 8388607;
                        else if (sum < -8388608) sum = -8388608;
                        bytes[idx] = (byte)(sum & 0xFF);
                        bytes[idx + 1] = (byte)((sum >> 8) & 0xFF);
                        bytes[idx + 2] = (byte)((sum >> 16) & 0xFF);
                    }
                    break;
                }
                case SampleFormat.S32Le:
                {
                    // long accumulator avoids int overflow at full-scale input + burst.
                    var add = (long)(burst * (double)int.MaxValue);
                    for (var ch = 0; ch < _channels; ch++)
                    {
                        var idx = offsetBytes + ch * sizeof(int);
                        var v = bytes[idx] | (bytes[idx + 1] << 8) | (bytes[idx + 2] << 16) | (bytes[idx + 3] << 24);
                        var sum = v + add;
                        if (sum > int.MaxValue) sum = int.MaxValue;
                        else if (sum < int.MinValue) sum = int.MinValue;
                        var s32 = (int)sum;
                        bytes[idx] = (byte)(s32 & 0xFF);
                        bytes[idx + 1] = (byte)((s32 >> 8) & 0xFF);
                        bytes[idx + 2] = (byte)((s32 >> 16) & 0xFF);
                        bytes[idx + 3] = (byte)((s32 >> 24) & 0xFF);
                    }
                    break;
                }
                case SampleFormat.F32Le:
                {
                    // F32LE summing CAN exceed [-1, 1] (mic + burst) → clamp.
                    for (var ch = 0; ch < _channels; ch++)
                    {
                        var idx = offsetBytes + ch * sizeof(float);
                        var bits = bytes[idx] | (bytes[idx + 1] << 8) | (bytes[idx + 2] << 16) | (bytes[idx + 3] << 24);
                        var f = BitConverter.Int32BitsToSingle(bits);
                        var sum = f + burst;
                        if (sum > 1f) sum = 1f;
                        else if (sum < -1f) sum = -1f;
                        var outBits = BitConverter.SingleToInt32Bits(sum);
                        bytes[idx] = (byte)(outBits & 0xFF);
                        bytes[idx + 1] = (byte)((outBits >> 8) & 0xFF);
                        bytes[idx + 2] = (byte)((outBits >> 16) & 0xFF);
                        bytes[idx + 3] = (byte)((outBits >> 24) & 0xFF);
                    }
                    break;
                }
                default:
                    throw new InvalidOperationException($"BurstMixBridge sample-write missing case for {_format}.");
            }
        }

        if (fired)
        {
            // Diagnostic at Debug (per-buffer when a window overlaps) — operators raise the
            // RizoCast.MediaCore.Source.Pipeline category to Debug to verify bursts in real time.
            var n = Interlocked.Increment(ref _burstWindowCount);
            _logger.Log(LogLevel.Debug, BurstFiredEvent,
                exception: null,
                state: (n, ptsNs),
                formatter: (s, _) => $"burst-mix-bridge-burst #{s.Item1} · ptsNs={s.Item2}");
        }
    }

    /// <summary>
    /// Stop the pump AND unblock any in-flight blocking push: the pump runs on the appsink's streaming
    /// thread, so a push blocked in the full <c>block=true</c> appsrc pins that thread's stream locks —
    /// the pipeline's NULL transition (bins NULL sinks first) then waits on it forever. flush-start
    /// releases the blocked push (<c>FLOW_FLUSHING</c>). MUST be called BEFORE the owning pipeline starts
    /// its NULL transition (RTSP media: the host's <c>target-state</c> hook; preview:
    /// <c>DevicePreviewHost.DisposeAsync</c>). Idempotent.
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

    /// <summary>Quiesce (see <see cref="Quiesce"/>). The two pipeline elements are owned by the
    /// gst-rtsp-server media / preview pipeline; the bridge holds only managed state.</summary>
    public void Dispose() => Quiesce();
}
