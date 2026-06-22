using System;
using System.Runtime.InteropServices;
using System.Threading;
using Gst;
using Gst.App;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Source;

namespace RizoCast.MediaCore.Source.Pipeline.Anonymize;

/// <summary>
/// Managed <c>appsink → DSP → appsrc</c> pump applying best-effort voice anonymization on ONE of a
/// virtual device's concatenated audio tracks, between the track's interleave head and the (optional
/// track-0 burst-mix bridge /) encoder feed
/// (<see href="../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057 (c)</see> —
/// device-anchored, one bridge per track; McAdams processes channels independently). The audio
/// analogue of <see cref="!:RizoCast.MediaCore.Source.Confidentiality.FaceBlurBridge"/>
/// (<see href="../../../docs/adr/0036-source-audio-privacy-voice-anonymization.md">ADR-0036</see>).
///
/// <para>
/// <b>Topology.</b> The two elements are declared in the factory launch string
/// (<see cref="DeviceLaunchBuilder"/> — <c>dev_va_sink_t&lt;k&gt;</c>/<c>dev_va_src_t&lt;k&gt;</c>, caps +
/// tuning props inline) because the device pipeline is built by gst-rtsp-server's
/// <c>gst_parse_launch</c>, not managed bin assembly. <see cref="DeviceMediaBinding"/> resolves the
/// pair by name at media-configure and wraps this class around them; the only link between the two
/// sub-graphs is <see cref="OnNewSample"/>. The track PCM is F32LE at the 48 kHz working rate (launch
/// caps pin it), so the DSP reads/writes floats with no conversion. In-place pad-probe mutation
/// remains forbidden (ADR-0036 §Decision 2).
/// </para>
///
/// <para>
/// <b>Timing is load-bearing — manual, not verbatim.</b> Unlike face blur (1 in → 1 out), the
/// block-LPC overlap-add changes the per-buffer sample count, so PTS cannot be copied. The output
/// timeline is anchored to the first input PTS and advanced by the cumulative OUTPUT sample count:
/// <c>Pts = firstInputPts + outSampleIndex · 1e9 / rate</c> (ADR-0036 §Decision 3). Total output ==
/// total input after <see cref="IVoiceAnonymizer.Flush"/>, so no drift accumulates.
/// </para>
///
/// <para>
/// <b>No frame dropping.</b> The appsink does not drop (launch <c>max-buffers=4</c> without
/// <c>drop</c>): if the DSP can't keep up, back-pressure propagates upstream rather than losing
/// samples. Audio is far cheaper than video so this is not expected to bite (ADR-0036 §Consequences).
/// Source-kind-agnostic per ADR-0057 (c): applied whether the track's sources are real mics or
/// test-audio.
/// </para>
/// </summary>
internal sealed class VoiceAnonymizerBridge : IDisposable
{
    private static readonly EventId ConstructedEvent = new(5130, "Voice-anonymizer-constructed");

    // McAdams reference tuning (arXiv:2011.01130 / VoicePrivacy 2022) — used as the fall-back when a
    // config field is absent (System.Text.Json zeroes missing init-properties; see ctor). Mirrors the
    // C# defaults on AudioPrivacyConfig so the effective behaviour matches the contract documentation.
    private const int ReferenceFrameMs = 20;
    private const int ReferenceHopMs = 10;
    private const int ReferenceLpcOrder = 20;
    private const float ReferenceAlphaMin = 0.5f;
    private const float ReferenceAlphaMax = 0.9f;

    private readonly ILogger _logger;
    private readonly int _sampleRate;
    private readonly int _channels;

    private readonly IVoiceAnonymizer[] _anonymizers; // one per channel; share α for multi-channel coherence

    private readonly AppSink _appSink;
    private readonly AppSrc _appSrc;

    // Reusable scratch for the (serial) NewSample streaming thread — no concurrent invocation.
    private float[] _inFloats = System.Array.Empty<float>();        // interleaved input floats
    private float[][] _channelIn;                                   // de-interleaved per-channel input
    private float[] _outInterleaved = System.Array.Empty<float>();  // interleaved anonymized output

    // Manual PTS state.
    private bool _anchorCaptured;
    private ulong _firstInputPts;
    private ulong _outSampleIndex; // cumulative output samples PER CHANNEL (frames)

    /// <summary>Teardown flag (0 = running, 1 = stopping). Stops the appsink handler feeding the appsrc once the media begins tearing down. Set by <see cref="Dispose"/>.</summary>
    private int _stopped;

    /// <param name="format">The track's PCM shape — F32LE at the 48 kHz working rate with the track's channel count (the launch-declared bridge caps pin exactly this, see <see cref="DeviceLaunchBuilder"/>). Supplies sample rate / channel count for the DSP framing.</param>
    /// <param name="cfg">Audio-privacy config (<c>devices[].processing.audioPrivacy</c>); <see cref="AudioPrivacyConfig.Enabled"/> is already known true (the launch only declares the pair under the same gate).</param>
    /// <param name="logger">Borrowed host logger.</param>
    /// <param name="appSink">Launch-declared read-side <c>appsink</c> (<c>emit-signals=true</c> in the launch — this ctor only subscribes the handler).</param>
    /// <param name="appSrc">Launch-declared write-side <c>appsrc</c> the pump pushes anonymized buffers into.</param>
    /// <exception cref="InvalidOperationException">Channel count is non-positive, or the DSP rejected the parameters (e.g. LpcOrder&lt;1, FrameMs≤HopMs) — surfaces as <c>pipeline_build_failed</c> at media-configure (ADR-0036 fail-fast).</exception>
    public VoiceAnonymizerBridge(AudioFormat format, AudioPrivacyConfig cfg, ILogger logger, AppSink appSink, AppSrc appSrc)
    {
        ArgumentNullException.ThrowIfNull(format);
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(appSink);
        ArgumentNullException.ThrowIfNull(appSrc);
        _logger = logger;
        _sampleRate = format.SampleRate;
        _channels = format.ChannelCount;
        if (_channels <= 0)
        {
            throw new InvalidOperationException($"VoiceAnonymizerBridge requires positive channel count; got {_channels}.");
        }

        // Fall back to McAdams reference defaults when a field is absent/non-positive. JSON
        // deserialization leaves missing init-properties at default(T)=0, so a minimal
        // `{ "enabled": true }` arrives with zeroed tunables; flooring here keeps such hand-authored
        // configs runnable (same consumption-time hardening FaceBlurBridge applies on video).
        // Contradictory PRESENT values (e.g. FrameMs ≤ HopMs) are NOT silently fixed — they fail fast
        // in the DSP ctor.
        var frameMs = cfg.FrameMs > 0 ? cfg.FrameMs : ReferenceFrameMs;
        var hopMs = cfg.HopMs > 0 ? cfg.HopMs : ReferenceHopMs;
        var lpcOrder = cfg.LpcOrder >= 1 ? cfg.LpcOrder : ReferenceLpcOrder;
        var alphaMin = cfg.McAdamsAlphaMin > 0f ? cfg.McAdamsAlphaMin : ReferenceAlphaMin;
        var alphaMax = cfg.McAdamsAlphaMax > 0f ? cfg.McAdamsAlphaMax : ReferenceAlphaMax;

        // Per-session α randomization (ADR-0036 §Decision 5): one draw from [min, max] shared across
        // all channels so a multi-channel voice shifts coherently and there is no fixed inverse.
        var lo = Math.Min(alphaMin, alphaMax);
        var hi = Math.Max(alphaMin, alphaMax);
        var alpha = hi > lo ? lo + Random.Shared.NextDouble() * (hi - lo) : lo;

        var dspParams = new AnonymizerParams(
            SampleRate: _sampleRate,
            FrameMs: frameMs,
            HopMs: hopMs,
            LpcOrder: lpcOrder,
            Alpha: alpha,
            PitchSemitones: cfg.PitchSemitones);

        // Construct the DSP first — the most likely failure (bad params) should throw before the
        // pump is attached, so a failed media-configure attaches nothing.
        _anonymizers = new IVoiceAnonymizer[_channels];
        for (var ch = 0; ch < _channels; ch++)
        {
            _anonymizers[ch] = VoiceAnonymizerFactory.Create(cfg.Method, dspParams);
        }
        _channelIn = new float[_channels][];
        for (var ch = 0; ch < _channels; ch++)
        {
            _channelIn[ch] = System.Array.Empty<float>();
        }

        // Elements + their caps/tuning props are declared in the factory launch string; this class
        // only attaches the pump. Caller must attach BEFORE the media reaches PLAYING so no sample
        // is emitted without a subscribed handler.
        _appSink = appSink;
        _appSrc = appSrc;
        _appSink.NewSample += (_, args) => { args.RetVal = OnNewSample(); };

        _logger.Log(LogLevel.Information, ConstructedEvent,
            exception: null,
            state: (_sampleRate, _channels, cfg.Method, alpha, frameMs, hopMs, lpcOrder),
            formatter: (s, _) => $"voice-anonymizer-constructed · sampleRate={s.Item1} channels={s.Item2} method={s.Item3} alpha={s.Item4:F3} frameMs={s.Item5} hopMs={s.Item6} lpcOrder={s.Item7}");
    }

    /// <summary>
    /// Pull one buffer, anonymize per channel, and push a fresh buffer with manually-stamped PTS.
    /// Returns the <see cref="FlowReturn"/> for the appsink's <c>new-sample</c> signal. Tolerates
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
            if (!inBuf.Map(out var map, MapFlags.Read))
            {
                return FlowReturn.Error;
            }

            int frames;
            try
            {
                var floatCount = (int)map.Size / sizeof(float);
                if (floatCount <= 0 || map.DataPtr == IntPtr.Zero)
                {
                    return FlowReturn.Ok;
                }
                if (!_anchorCaptured)
                {
                    // Anchor the output timeline to the first input PTS (running-time domain).
                    _firstInputPts = inBuf.Pts;
                    _anchorCaptured = true;
                }
                if (_inFloats.Length < floatCount)
                {
                    _inFloats = new float[floatCount];
                }
                // F32LE on little-endian Windows → direct float copy out of the mapped memory.
                Marshal.Copy(map.DataPtr, _inFloats, 0, floatCount);
                frames = floatCount / _channels;
            }
            finally
            {
                inBuf.Unmap(map);
            }

            if (frames <= 0)
            {
                return FlowReturn.Ok;
            }

            // De-interleave into per-channel buffers.
            for (var ch = 0; ch < _channels; ch++)
            {
                if (_channelIn[ch].Length < frames)
                {
                    _channelIn[ch] = new float[frames];
                }
            }
            for (var n = 0; n < frames; n++)
            {
                var basei = n * _channels;
                for (var ch = 0; ch < _channels; ch++)
                {
                    _channelIn[ch][n] = _inFloats[basei + ch];
                }
            }

            // Anonymize each channel; all channels emit the same count (identical framing + input).
            // EVERY channel's Process() MUST run on EVERY buffer — including while channel 0 is still
            // filling its first frame (outFrames == 0). Returning early mid-loop lets other channels'
            // OLA accumulators fall behind channel 0 → a permanent per-channel length mismatch that
            // throws later (multi-channel only; mono never desyncs). So the "nothing to emit yet"
            // early-return happens AFTER the loop.
            var outFrames = -1;
            for (var ch = 0; ch < _channels; ch++)
            {
                var outSpan = _anonymizers[ch].Process(_channelIn[ch].AsSpan(0, frames));
                if (ch == 0)
                {
                    outFrames = outSpan.Length;
                    if (outFrames > 0 && _outInterleaved.Length < outFrames * _channels)
                    {
                        _outInterleaved = new float[outFrames * _channels];
                    }
                }
                else if (outSpan.Length != outFrames)
                {
                    // Channels must stay phase-aligned; with all channels fed identical-length input
                    // every call, a mismatch means a real framing bug, not the skipped-Process desync.
                    throw new InvalidOperationException(
                        $"VoiceAnonymizerBridge channel {ch} emitted {outSpan.Length} samples but channel 0 emitted {outFrames}.");
                }
                // No-op while filling (outFrames == 0); interleaves this channel's hop(s) otherwise.
                for (var n = 0; n < outFrames; n++)
                {
                    _outInterleaved[n * _channels + ch] = outSpan[n];
                }
            }

            // All channels filled their first frame in lock-step — nothing to emit yet.
            if (outFrames <= 0)
            {
                return FlowReturn.Ok;
            }

            if (Volatile.Read(ref _stopped) != 0)
            {
                return FlowReturn.Ok;
            }

            return PushOutput(outFrames);
        }
        catch (Exception ex)
        {
            // Return Ok, not Error: Error from new-sample marks the appsink errored and stops it
            // draining — on a no-drop sink that permanently stalls the device's audio path. A dropped
            // buffer is the lesser harm for a best-effort privacy stage (ADR-0036).
            _logger.LogError(ex, "voice-anonymizer-bridge sample handler threw — dropping buffer");
            return FlowReturn.Ok;
        }
    }

    /// <summary>
    /// Copy the interleaved anonymized samples into a fresh <see cref="Gst.Buffer"/>, stamp the manual
    /// monotonic PTS/Duration, and push it through the appsrc. <paramref name="outFrames"/> is the
    /// per-channel output sample count.
    /// </summary>
    private FlowReturn PushOutput(int outFrames)
    {
        var byteCount = outFrames * _channels * sizeof(float);
        // Fresh byte[] per push — the ADR-0022 refleak fix makes `new Gst.Buffer(byte[])` safe and the
        // push is transfer-full (downstream owns it). BlockCopy is valid F32LE on little-endian targets.
        var bytes = new byte[byteCount];
        System.Buffer.BlockCopy(_outInterleaved, 0, bytes, 0, byteCount);

        var ptsNs = _firstInputPts + _outSampleIndex * 1_000_000_000UL / (ulong)_sampleRate;
        var durationNs = (ulong)outFrames * 1_000_000_000UL / (ulong)_sampleRate;

        var outBuf = new Gst.Buffer(bytes);
        try
        {
            outBuf.Pts = ptsNs;
            outBuf.Duration = durationNs;
            _outSampleIndex += (ulong)outFrames;
            var flow = _appSrc.PushBuffer(outBuf);
            // Flushing/Eos are normal during teardown — report OK so the streaming thread does not
            // surface a spurious error while the pipeline transitions to NULL.
            return flow is FlowReturn.Ok or FlowReturn.Flushing or FlowReturn.Eos ? FlowReturn.Ok : flow;
        }
        finally
        {
            outBuf.Dispose();
        }
    }

    /// <summary>
    /// Stop the pump AND unblock any in-flight blocking push (see
    /// <see cref="BurstMixBridge.Quiesce"/> for the full mechanism: a push blocked in the
    /// <c>block=true</c> appsrc pins the streaming thread's stream locks and deadlocks the pipeline's
    /// NULL transition). MUST run BEFORE the owning pipeline's NULL transition. Idempotent.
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
    /// gst-rtsp-server media / preview pipeline; the DSP holds only managed state.</summary>
    public void Dispose() => Quiesce();
}
