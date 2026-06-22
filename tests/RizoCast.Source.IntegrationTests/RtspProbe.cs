using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Gst;
using Gst.App;
// Disambiguate against Gst.Task — System.Threading.Tasks.Task is the one we want.
using Task = System.Threading.Tasks.Task;

namespace RizoCast.Source.IntegrationTests;

/// <summary>
/// Minimal gstreamer-sharp RTSP probe used for routing-tone verification (Wave 4) and
/// — once <c>BurstDetector</c> + <c>VideoFrameRingBuffer</c> land — burst-aligned frame
/// capture (Wave 5).
///
/// <para>
/// <b>Topology.</b> One <c>rtspsrc</c> at the configured URL, then dynamic per-pad
/// branches based on the SDP-advertised payload type:
/// <list type="bullet">
/// <item><b>audio (MPEG4-GENERIC / AAC):</b> <c>rtpmp4gdepay → aacparse → avdec_aac →
/// audioconvert ! audio/x-raw,format=F32LE → appsink</c>. The appsink's NewSample
/// handler de-interleaves the buffer and appends per-channel samples to the
/// accumulators exposed by <see cref="GetAudioChannelSamples"/>.</item>
/// <item><b>audio (OPUS):</b> identical chain with <c>rtpopusdepay → opusparse →
/// opusdec</c>. Wave 4 only exercises AAC, but the OPUS path is here so the smoke
/// AV1+Opus case (test #8 in the default suite) can light up without re-touching
/// the probe.</item>
/// <item><b>video:</b> the depayloader is auto-selected per encoding-name; output
/// goes to a <c>fakesink</c> for Wave 4 — discarded so the pipeline doesn't
/// back-pressure on un-pulled buffers. Wave 5 replaces this with the
/// <c>VideoFrameRingBuffer</c> appsink for burst-aligned capture.</item>
/// </list>
/// </para>
///
/// <para>
/// <b>Thread model.</b> rtspsrc's streaming threads call <c>OnAudioSample</c> /
/// <c>OnVideoSample</c> off the main test thread; we accumulate samples under a per-
/// channel lock. <see cref="StopAsync"/> tears the pipeline down deterministically so
/// no in-flight callback fires after <see cref="DisposeAsync"/> returns.
/// </para>
/// </summary>
internal sealed class RtspProbe : IAsyncDisposable
{
    private readonly string _rtspUrl;
    private readonly Pipeline _pipeline;
    private readonly Element _rtspSrc;
    private readonly object _audioLock = new();
    private readonly List<List<float>> _audioChannelSamples = new();
    private int _audioChannelCount;
    private int _audioSampleRate;
    private string? _audioEncoding;
    private string? _videoEncoding;
    private int _videoFrameCount;
    private bool _stopped;
    // Wave 5: burst-aligned frame capture. Both fields are optional; when non-null the
    // probe pushes decoded video frames into the ring buffer and feeds audio samples
    // into the burst detector. The detector's OnBurst event triggers a BMP+JSON write
    // via the BurstCapture orchestrator passed in.
    private readonly VideoFrameRingBuffer? _videoRingBuffer;
    private readonly BurstCapture? _burstCapture;
    private readonly BurstDetector? _burstDetector;
    private long _lastAudioPtsNs;

    public RtspProbe(string rtspUrl) : this(rtspUrl, null, null) { }

    public RtspProbe(string rtspUrl, VideoFrameRingBuffer? videoRingBuffer, BurstCapture? burstCapture)
    {
        GstTestRuntime.EnsureInitialized();
        _rtspUrl = rtspUrl;
        _pipeline = new Pipeline("rtsp_probe_pipeline");
        _rtspSrc = ElementFactory.Make("rtspsrc", "src")
            ?? throw new InvalidOperationException("Failed to create 'rtspsrc' — gstrtsp.dll missing?");
        _rtspSrc.Prop("location", _rtspUrl);
        // 200 ms jitter buffer matches RizoCast's typical playback target. Larger
        // values delay burst detection (Wave 5); smaller values risk underrun on a
        // contested local network.
        _rtspSrc.Prop("latency", 200);
        // protocols=tcp (0x4 = GST_RTSP_LOWER_TRANS_TCP). RizoCast Source RTSP is
        // TCP-only per ADR-0019; UDP would never connect.
        _rtspSrc.Prop("protocols", 0x4);
        _pipeline.Add(_rtspSrc);
        _rtspSrc.PadAdded += OnRtspPadAdded;

        _videoRingBuffer = videoRingBuffer;
        _burstCapture = burstCapture;
        if (_burstCapture is not null)
        {
            // Burst frequency must match production BurstMixBridge.BurstFrequencyHz (3 kHz —
            // lowered from 8 kHz so it stays audible on 16 kHz-narrowband monitoring paths). The
            // detector is fed channel-0 samples in OnAudioSample; multi-channel burst presence is
            // identical (the bridge sums the same burst on every channel) so monitoring ch0 alone
            // is sufficient.
            _burstDetector = new BurstDetector(sampleRate: 48000, targetFrequencyHz: 3000);
            _burstDetector.OnBurst += OnBurstFired;
        }
    }

    /// <summary>Encoding name from the audio SDP (e.g. "MPEG4-GENERIC", "OPUS"). Null until the audio pad has been linked.</summary>
    public string? AudioEncoding => _audioEncoding;

    /// <summary>Encoding name from the video SDP (e.g. "H264", "AV1"). Null until the video pad has been linked.</summary>
    public string? VideoEncoding => _videoEncoding;

    /// <summary>Channel count detected from the audio depayloader's negotiated caps. 0 until the audio sink starts emitting samples.</summary>
    public int AudioChannelCount => Volatile.Read(ref _audioChannelCount);

    /// <summary>Audio sample rate. 0 until the audio sink starts emitting samples.</summary>
    public int AudioSampleRate => Volatile.Read(ref _audioSampleRate);

    /// <summary>Decoded video frame count (incremented per appsink/fakesink buffer).</summary>
    public int VideoFrameCount => Volatile.Read(ref _videoFrameCount);

    /// <summary>
    /// Snapshot the accumulated samples for one audio channel. Returns a copy so the
    /// caller can iterate without holding the accumulator lock.
    /// </summary>
    public float[] GetAudioChannelSamples(int channelIndex)
    {
        lock (_audioLock)
        {
            if (channelIndex < 0 || channelIndex >= _audioChannelSamples.Count)
            {
                return System.Array.Empty<float>();
            }
            return _audioChannelSamples[channelIndex].ToArray();
        }
    }

    /// <summary>
    /// Move the pipeline to PLAYING. Returns when the state-change has acknowledged
    /// (or after <paramref name="timeout"/>). Subsequent samples flow through the
    /// callbacks until <see cref="StopAsync"/>.
    /// </summary>
    public async Task StartAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var ret = _pipeline.SetState(State.Playing);
        if (ret == StateChangeReturn.Failure)
        {
            throw new InvalidOperationException("RTSP probe pipeline failed to enter PLAYING.");
        }
        // The async path is when rtspsrc still needs to negotiate; wait for the
        // pipeline to actually reach PLAYING (StateChange may be ASYNC). Poll the
        // state up to the timeout so we don't deadlock if the server is unreachable.
        var deadline = System.DateTime.UtcNow + timeout;
        while (System.DateTime.UtcNow < deadline)
        {
            _pipeline.GetState(out var state, out _, 100_000_000UL); // 100 ms internal poll
            if (state == State.Playing)
            {
                return;
            }
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
        throw new TimeoutException($"RTSP probe pipeline did not reach PLAYING within {timeout.TotalSeconds:F1}s.");
    }

    public async Task StopAsync()
    {
        if (_stopped) return;
        _stopped = true;
        _pipeline.SetState(State.Null);
        // Brief drain pause — rtspsrc tear-down occasionally needs a moment to flush
        // its pending RTP packets. Without it the next test's spawn of Source.Host
        // can race a still-closing TCP connection on the dynamic RTSP port. 200 ms is
        // empirically enough on the dev box.
        await Task.Delay(200).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _pipeline.Dispose();
    }

    private void OnRtspPadAdded(object sender, Gst.PadAddedArgs args)
    {
        var pad = args.NewPad;
        using var caps = pad.CurrentCaps;
        if (caps is null || caps.Size == 0)
        {
            return;
        }
        var s = caps.GetStructure(0);
        var media = s.GetString("media");
        var encoding = s.GetString("encoding-name");
        if (string.IsNullOrEmpty(media) || string.IsNullOrEmpty(encoding))
        {
            return;
        }

        try
        {
            if (string.Equals(media, "audio", StringComparison.Ordinal))
            {
                BuildAudioBranch(pad, encoding);
            }
            else if (string.Equals(media, "video", StringComparison.Ordinal))
            {
                BuildVideoBranch(pad, encoding);
            }
        }
        catch (Exception ex)
        {
            // Surface per-branch construction failures via xUnit test output (Console
            // is captured by the runner). Swallow so a missing decoder (e.g. avdec_av1
            // absent on the bundle) doesn't take down the entire probe — the caller
            // will see VideoFrameCount==0 or AudioChannelCount==0 and assert against
            // that rather than an opaque pipeline error.
            System.Console.Error.WriteLine($"[RtspProbe] {media}/{encoding} branch build FAILED: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void BuildAudioBranch(Pad srcPad, string encoding)
    {
        _audioEncoding = encoding;

        // Depayloader + parser + decoder triplet by encoding-name. The set is closed
        // to what RizoCast's EncoderLaunchBuilder emits — anything else is a contract
        // change that wants a new branch here too.
        var (depayName, parserName, decoderName) = encoding switch
        {
            "MPEG4-GENERIC" => ("rtpmp4gdepay", "aacparse", "avdec_aac"),
            "OPUS" => ("rtpopusdepay", "opusparse", "opusdec"),
            _ => throw new InvalidOperationException($"Unsupported audio encoding '{encoding}'."),
        };

        var depay = ElementFactory.Make(depayName, $"audio_depay")
            ?? throw new InvalidOperationException($"Failed to create '{depayName}'.");
        var parser = ElementFactory.Make(parserName, $"audio_parser")
            ?? throw new InvalidOperationException($"Failed to create '{parserName}'.");
        var decoder = ElementFactory.Make(decoderName, $"audio_decoder")
            ?? throw new InvalidOperationException($"Failed to create '{decoderName}'.");
        var convert = ElementFactory.Make("audioconvert", "audio_convert")
            ?? throw new InvalidOperationException("Failed to create 'audioconvert'.");
        var capsFilter = ElementFactory.Make("capsfilter", "audio_capsfilter")
            ?? throw new InvalidOperationException("Failed to create 'capsfilter'.");
        using (var probeCaps = Caps.FromString("audio/x-raw,format=F32LE,layout=interleaved"))
        {
            capsFilter.Prop("caps", probeCaps);
        }
        var sink = new AppSink("audio_appsink");
        sink.EmitSignals = true;
        sink.MaxBuffers = 4u;
#pragma warning disable CS0612
        sink.Drop = false;  // Audio routing needs sample continuity; never drop.
#pragma warning restore CS0612
        sink.Sync = false;  // Process as fast as upstream delivers — wall-clock pacing happens at rtspsrc.

        _pipeline.Add(depay, parser, decoder, convert, capsFilter, sink);

        // The dynamic rtspsrc pad links to depay's static sink pad. depay → parser →
        // decoder → convert → capsfilter → sink is a static chain we can Link() now;
        // the linked-from-rtspsrc end happens in the explicit pad.Link below.
        if (!depay.Link(parser) || !parser.Link(decoder) || !decoder.Link(convert)
            || !convert.Link(capsFilter) || !capsFilter.Link(sink))
        {
            throw new InvalidOperationException("Audio probe chain link failed (depay→parse→decode→convert→sink).");
        }

        using var depaySinkPad = depay.GetStaticPad("sink")
            ?? throw new InvalidOperationException("Audio depayloader has no static sink pad.");
        var linkResult = srcPad.Link(depaySinkPad);
        if (linkResult != PadLinkReturn.Ok)
        {
            throw new InvalidOperationException($"rtspsrc audio pad → depayloader link failed ({linkResult}).");
        }

        // Sync the freshly-added elements with the pipeline's current state. Without
        // this they stay in NULL and the pad-link above never produces buffers.
        depay.SyncStateWithParent();
        parser.SyncStateWithParent();
        decoder.SyncStateWithParent();
        convert.SyncStateWithParent();
        capsFilter.SyncStateWithParent();
        sink.SyncStateWithParent();

        sink.NewSample += OnAudioSample;
    }

    private void BuildVideoBranch(Pad srcPad, string encoding)
    {
        _videoEncoding = encoding;

        var (depayName, parserName, decoderName) = encoding switch
        {
            "H264" => ("rtph264depay", "h264parse", "avdec_h264"),
            // AV1 decoder is the libav fallback; the rs-based dav1ddec would be a
            // future swap when bundled.
            "AV1" => ("rtpav1depay", "av1parse", "avdec_av1"),
            _ => throw new InvalidOperationException($"Unsupported video encoding '{encoding}'."),
        };

        var depay = ElementFactory.Make(depayName, "video_depay")
            ?? throw new InvalidOperationException($"Failed to create '{depayName}'.");
        var parser = ElementFactory.Make(parserName, "video_parser")
            ?? throw new InvalidOperationException($"Failed to create '{parserName}'.");
        var decoder = ElementFactory.Make(decoderName, "video_decoder")
            ?? throw new InvalidOperationException($"Failed to create '{decoderName}'.");
        var convert = ElementFactory.Make("videoconvert", "video_convert")
            ?? throw new InvalidOperationException("Failed to create 'videoconvert'.");

        // Wave 5 picks one of two sinks based on whether a ring buffer was passed in:
        //   - AppSink (RGB) when burst-aligned frame capture is active
        //   - fakesink otherwise (Wave 4 routing-only path)
        // The AppSink path pulls every decoded frame's RGB bytes + PTS into the ring
        // buffer; the fakesink path discards the bytes but still emits handoff events
        // for VideoFrameCount tracking.
        if (_videoRingBuffer is not null)
        {
            var capsFilter = ElementFactory.Make("capsfilter", "video_capsfilter")
                ?? throw new InvalidOperationException("Failed to create 'capsfilter'.");
            using (var rgbCaps = Caps.FromString("video/x-raw,format=RGB"))
            {
                capsFilter.Prop("caps", rgbCaps);
            }
            var appSink = new AppSink("video_appsink");
            appSink.EmitSignals = true;
            appSink.MaxBuffers = 4u;
#pragma warning disable CS0612
            appSink.Drop = true;  // Burst capture only needs the most recent frames; older drops are tolerable.
#pragma warning restore CS0612
            appSink.Sync = false;

            _pipeline.Add(depay, parser, decoder, convert, capsFilter, appSink);
            if (!depay.Link(parser) || !parser.Link(decoder) || !decoder.Link(convert)
                || !convert.Link(capsFilter) || !capsFilter.Link(appSink))
            {
                throw new InvalidOperationException("Video probe chain link failed (with AppSink).");
            }

            using var depaySinkPad = depay.GetStaticPad("sink")
                ?? throw new InvalidOperationException("Video depayloader has no static sink pad.");
            var linkResult = srcPad.Link(depaySinkPad);
            if (linkResult != PadLinkReturn.Ok)
            {
                throw new InvalidOperationException($"rtspsrc video pad → depayloader link failed ({linkResult}).");
            }

            depay.SyncStateWithParent();
            parser.SyncStateWithParent();
            decoder.SyncStateWithParent();
            convert.SyncStateWithParent();
            capsFilter.SyncStateWithParent();
            appSink.SyncStateWithParent();

            appSink.NewSample += OnVideoSample;
        }
        else
        {
            var sink = ElementFactory.Make("fakesink", "video_sink")
                ?? throw new InvalidOperationException("Failed to create 'fakesink'.");
            sink.Prop("sync", false);
            sink.Prop("signal-handoffs", true);

            _pipeline.Add(depay, parser, decoder, convert, sink);
            if (!depay.Link(parser) || !parser.Link(decoder) || !decoder.Link(convert) || !convert.Link(sink))
            {
                throw new InvalidOperationException("Video probe chain link failed.");
            }

            using var depaySinkPad = depay.GetStaticPad("sink")
                ?? throw new InvalidOperationException("Video depayloader has no static sink pad.");
            var linkResult = srcPad.Link(depaySinkPad);
            if (linkResult != PadLinkReturn.Ok)
            {
                throw new InvalidOperationException($"rtspsrc video pad → depayloader link failed ({linkResult}).");
            }

            depay.SyncStateWithParent();
            parser.SyncStateWithParent();
            decoder.SyncStateWithParent();
            convert.SyncStateWithParent();
            sink.SyncStateWithParent();

            sink.Connect("handoff", (object _, GLib.SignalArgs _) =>
            {
                Interlocked.Increment(ref _videoFrameCount);
            });
        }
    }

    private void OnVideoSample(object sender, NewSampleArgs args)
    {
        var sink = (AppSink)sender;
        try
        {
            using var sample = sink.PullSample();
            if (sample is null)
            {
                args.RetVal = FlowReturn.Eos;
                return;
            }
            using var buffer = sample.Buffer;
            using var caps = sample.Caps;
            if (buffer is null || caps is null || caps.Size == 0)
            {
                args.RetVal = FlowReturn.Ok;
                return;
            }

            var s = caps.GetStructure(0);
            s.GetInt("width", out var width);
            s.GetInt("height", out var height);
            // RGB is 3 bytes per pixel; we ignored stride-pad by pinning the capsfilter
            // to video/x-raw,format=RGB which standard videoconvert emits packed.
            if (!buffer.Map(out var mapInfo, MapFlags.Read))
            {
                args.RetVal = FlowReturn.Error;
                return;
            }
            try
            {
                var expectedSize = width * height * 3;
                if (mapInfo.Size >= (ulong)expectedSize && mapInfo.DataPtr != IntPtr.Zero)
                {
                    var rgb = new byte[expectedSize];
                    Marshal.Copy(mapInfo.DataPtr, rgb, 0, expectedSize);
                    var ptsNs = (long)buffer.Pts;
                    _videoRingBuffer!.Push(new VideoFrameRingBuffer.Frame(
                        RtpPtsNs: ptsNs,
                        ArrivedAtUtc: System.DateTimeOffset.UtcNow,
                        RgbPixels: rgb,
                        Width: width,
                        Height: height));
                    Interlocked.Increment(ref _videoFrameCount);
                }
            }
            finally
            {
                buffer.Unmap(mapInfo);
            }
            args.RetVal = FlowReturn.Ok;
        }
        catch
        {
            args.RetVal = FlowReturn.Error;
        }
    }

    private void OnBurstFired(BurstDetector.BurstEvent e)
    {
        if (_burstCapture is null) return;
        // The detector fires *after* the integration window completes. The audio PTS
        // we want is the one corresponding to the last sample in the window — which is
        // the most recent PTS we observed in OnAudioSample. Using _lastAudioPtsNs is
        // approximate (drift up to one buffer = ~21 ms at 1024-sample buffers) but
        // sufficient for matching against the video ring buffer's PTS granularity.
        _burstCapture.Record(_lastAudioPtsNs, System.DateTimeOffset.UtcNow);
    }

    private void OnAudioSample(object sender, NewSampleArgs args)
    {
        var sink = (AppSink)sender;
        try
        {
            using var sample = sink.PullSample();
            if (sample is null)
            {
                args.RetVal = FlowReturn.Eos;
                return;
            }
            using var buffer = sample.Buffer;
            using var caps = sample.Caps;
            if (buffer is null || caps is null || caps.Size == 0)
            {
                args.RetVal = FlowReturn.Ok;
                return;
            }

            // Read channels + rate from the negotiated caps. F32LE means 4 bytes per
            // sample per channel, interleaved. Structure.GetInt returns bool + out-param;
            // we trust the negotiation populated these (anything else would have failed
            // upstream during caps fixation).
            var s = caps.GetStructure(0);
            s.GetInt("channels", out var channels);
            s.GetInt("rate", out var rate);
            EnsureChannelAccumulators(channels);
            Volatile.Write(ref _audioChannelCount, channels);
            Volatile.Write(ref _audioSampleRate, rate);

            if (!buffer.Map(out var mapInfo, MapFlags.Read))
            {
                args.RetVal = FlowReturn.Error;
                return;
            }
            try
            {
                var byteCount = (int)mapInfo.Size;
                if (byteCount == 0 || mapInfo.DataPtr == IntPtr.Zero)
                {
                    args.RetVal = FlowReturn.Ok;
                    return;
                }
                var totalSamples = byteCount / 4;            // F32LE = 4 bytes per sample
                var framesPerChannel = totalSamples / channels;
                // Marshal.Copy lifts the native F32LE block into a managed float[].
                // Per-channel de-interleave happens below into the per-channel accumulators.
                var floats = new float[totalSamples];
                Marshal.Copy(mapInfo.DataPtr, floats, 0, totalSamples);
                _lastAudioPtsNs = (long)buffer.Pts;
                lock (_audioLock)
                {
                    for (var ch = 0; ch < channels; ch++)
                    {
                        var acc = _audioChannelSamples[ch];
                        for (var f = 0; f < framesPerChannel; f++)
                        {
                            acc.Add(floats[f * channels + ch]);
                        }
                    }
                }
                // Wave 5: feed the burst detector with channel-0 samples. The burst
                // appears identically on every channel (the test-mode appsrc adds the
                // 8 kHz tone to all channels in lockstep), so ch0 alone is sufficient.
                if (_burstDetector is not null && channels > 0)
                {
                    var ch0 = new float[framesPerChannel];
                    for (var f = 0; f < framesPerChannel; f++)
                    {
                        ch0[f] = floats[f * channels];
                    }
                    _burstDetector.Feed(ch0);
                }
            }
            finally
            {
                buffer.Unmap(mapInfo);
            }
            args.RetVal = FlowReturn.Ok;
        }
        catch
        {
            args.RetVal = FlowReturn.Error;
        }
    }

    private void EnsureChannelAccumulators(int channels)
    {
        lock (_audioLock)
        {
            while (_audioChannelSamples.Count < channels)
            {
                _audioChannelSamples.Add(new List<float>(48_000 * 8)); // 8 s pre-alloc
            }
        }
    }
}
