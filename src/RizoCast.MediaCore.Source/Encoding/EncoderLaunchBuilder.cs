using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using RizoCast.Contracts.Source;

namespace RizoCast.MediaCore.Source.Encoding;

/// <summary>
/// Builds <c>gst-launch</c>-style fragments for the video + audio encoder + RTP payloader branches mounted
/// under <see cref="Pipeline.DeviceLaunchBuilder"/>'s per-device launch string.
///
/// <para>
/// <b>Launch strings, not managed bin construction.</b> Per
/// <see href="../../../../docs/adr/0016-gst-rtsp-server-via-pinvoke.md">ADR-0016</see>, <c>Gst.RtspServer</c>
/// managed bindings are absent; the RTSP media factory is fed a <c>gst_parse_launch</c> string via P/Invoke.
/// The text matches a known-good reference template (timestamp shape, AAC pay choice).
/// </para>
///
/// <para>
/// <b>Critical: bitrate units.</b> <c>x264enc</c>/<c>nv*</c>/<c>qsv*</c> take <c>bitrate</c> in <b>kbps</b>;
/// <c>rav1enc</c>/<c>opusenc</c>/<c>avenc_aac</c> take it in <b>bps</b>. Mixing units silently yields a 1000×
/// wrong bitrate. <see cref="VideoBitrateUnits"/> is the single source of truth.
/// </para>
///
/// <para>
/// <b>mfh264enc re-enabled per ADR-0050</b> (the ADR-0024 CUDA-ABI crash is now contained by ADR-0048's
/// out-of-process probe). Zero-install hardware-ish H.264 (vendor GPU MFT, software-MFT fallback); <c>bitrate</c>
/// in kbps, keyframe property <c>gop-size</c>.
/// </para>
/// </summary>
internal static class EncoderLaunchBuilder
{
    /// <summary>
    /// Per-element bitrate unit, keyed by element factory name. Missing entries trigger
    /// <see cref="EncoderUnavailableException"/> (fail fast rather than guess the unit).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, BitrateUnit> VideoBitrateUnits = new Dictionary<string, BitrateUnit>(StringComparer.Ordinal)
    {
        ["x264enc"] = BitrateUnit.Kbps,
        ["nvav1enc"] = BitrateUnit.Kbps,
        ["nvh264enc"] = BitrateUnit.Kbps,
        ["qsvav1enc"] = BitrateUnit.Kbps,
        ["qsvh264enc"] = BitrateUnit.Kbps,
        // rav1enc uses bps (gst-plugins-rs rav1e binding).
        ["rav1enc"] = BitrateUnit.Bps,
        // mfh264enc bitrate in kbps (ADR-0050).
        ["mfh264enc"] = BitrateUnit.Kbps,
    };

    /// <summary>
    /// Per-element keyframe-interval property name (most vendors use <c>gop-size</c>; <c>x264enc</c> uses
    /// <c>key-int-max</c>; <c>rav1enc</c> uses <c>max-key-frame-interval</c>). Values in <em>frames</em> via
    /// <see cref="ComputeGopFrames"/>.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> KeyframeProps = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["x264enc"] = "key-int-max",
        ["rav1enc"] = "max-key-frame-interval",
        ["nvav1enc"] = "gop-size",
        ["nvh264enc"] = "gop-size",
        ["qsvav1enc"] = "gop-size",
        ["qsvh264enc"] = "gop-size",
        // mfh264enc uses gop-size in frames (ADR-0050).
        ["mfh264enc"] = "gop-size",
    };

    /// <summary>
    /// Q1+Q2+Q3 combined: append the video encoder + parser + RTP payloader chain to a
    /// <see cref="StringBuilder"/> already containing the upstream source caps. The caller
    /// owns the leading <c>!</c> separator (or pipeline-open paren) per gst-launch syntax.
    /// </summary>
    /// <param name="launch">Target builder; appended directly.</param>
    /// <param name="codec">Device video codec (ADR-0057 (f) — replaces the deleted <c>EncoderPreset</c>). Drives downstream parser/pay selection + element cross-check.</param>
    /// <param name="encoderElement">Operator-configured GStreamer element name (must be present in <see cref="VideoBitrateUnits"/>).</param>
    /// <param name="bitrateKbps">Per-device bitrate (<c>devices[].video.bitrateKbps</c>). Converted to bps inline for <c>rav1enc</c>.</param>
    /// <param name="frameRate">Rational <c>"num/den"</c>. Drives GOP via <see cref="ComputeGopFrames"/>.</param>
    /// <param name="gopSeconds">Per-device encoder keyframe interval (<c>devices[].video.gopSeconds</c>, ADR-0057 (f)). Default 1.6 in the contract per ADR-0029.</param>
    /// <exception cref="EncoderUnavailableException">Element not in unit table or unknown codec/element pairing.</exception>
    /// <exception cref="EncoderParamInvalidException">Frame rate parse failure, zero denominator, or non-positive GOP duration.</exception>
    public static void AppendVideoEncoderAndPayloader(
        StringBuilder launch,
        DeviceVideoCodec codec,
        string encoderElement,
        int bitrateKbps,
        string frameRate,
        double gopSeconds)
    {
        var wantsH264 = AppendVideoEncoderCore(launch, codec, encoderElement, bitrateKbps, frameRate, gopSeconds);
        AppendVideoParserAndPayloader(launch, wantsH264);
    }

    /// <summary>
    /// Phase 10 W10.3 device-composition file-validation variant of
    /// <see cref="AppendVideoEncoderAndPayloader"/>: emits the SAME encoder core (validation + videoconvert +
    /// element + tuning) but terminates the chain at <c>! &lt;parser&gt; ! &lt;muxName&gt;.</c> instead of an
    /// RTP payloader, so the device composition can be smoke-tested to an mp4 file
    /// (<see cref="Pipeline.DeviceLaunchBuilder.BuildForFile"/>, verification ladder §3). Not used on the
    /// RTSP path — gst-rtsp-server requires the <c>payN</c> payloader form.
    /// </summary>
    /// <param name="launch">Target builder (already carrying the compositor output caps).</param>
    /// <param name="codec">Device video codec (ADR-0057 (f)). Drives parser/mux tail + element cross-check.</param>
    /// <param name="encoderElement">Node-global element for the codec (<c>encoder.&lt;codec&gt;.element</c>).</param>
    /// <param name="bitrateKbps">Device output video bitrate.</param>
    /// <param name="frameRate">Pinned compositor output frame rate (<c>num/den</c>) — drives the GOP.</param>
    /// <param name="gopSeconds">Per-device encoder keyframe interval (<c>devices[].video.gopSeconds</c>, ADR-0057 (f)).</param>
    /// <param name="muxName">gst-launch name of the mux element to terminate into (e.g. <c>rzmux</c>).</param>
    public static void AppendVideoEncoderToMuxTail(
        StringBuilder launch,
        DeviceVideoCodec codec,
        string encoderElement,
        int bitrateKbps,
        string frameRate,
        double gopSeconds,
        string muxName)
    {
        ArgumentException.ThrowIfNullOrEmpty(muxName);
        var presetWantsH264 = AppendVideoEncoderCore(launch, codec, encoderElement, bitrateKbps, frameRate, gopSeconds);
        // Parser only (no payloader), then into the named mux. mp4mux accepts both H.264 (parsed AU) and
        // AV1 (parsed TU) tracks. byte-stream/au is fine for mp4mux's h264 input; av1parse output muxes too.
        if (presetWantsH264)
        {
            launch.Append("! h264parse config-interval=-1 disable-passthrough=true ");
            launch.Append(CultureInfo.InvariantCulture, $"! {muxName}. ");
        }
        else
        {
            launch.Append("! av1parse ");
            launch.Append(CultureInfo.InvariantCulture, $"! {muxName}. ");
        }
    }

    /// <summary>
    /// Shared encoder core: validates the element↔codec pairing, appends <c>videoconvert</c> + the encoder
    /// element with its bitrate/keyframe/tuning properties. Returns whether the codec is H.264 (so the
    /// caller appends the matching parser + tail). Extracted so the RTP-payloader and mp4-mux tails (W10.3)
    /// share one source of truth for encoder selection + tuning.
    /// </summary>
    /// <returns><c>true</c> when the codec/element is the H.264 family; <c>false</c> for AV1.</returns>
    private static bool AppendVideoEncoderCore(
        StringBuilder launch,
        DeviceVideoCodec codec,
        string encoderElement,
        int bitrateKbps,
        string frameRate,
        double gopSeconds)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentException.ThrowIfNullOrEmpty(encoderElement);
        ArgumentException.ThrowIfNullOrEmpty(frameRate);

        if (!VideoBitrateUnits.TryGetValue(encoderElement, out var unit))
        {
            throw new EncoderUnavailableException(encoderElement,
                "no bitrate-unit map entry. Allowed: x264enc, rav1enc, nvav1enc, nvh264enc, qsvav1enc, qsvh264enc, mfh264enc.");
        }

        // Codec gate (ADR-0057 (f)): AV1 elements only for the av1 device codec, H.264 elements only
        // for h264. The codec map UI prevents most mismatches, but operator-edited configs (manual
        // file edit) reach pipeline build with arbitrary combinations — fail fast, never substitute.
        var elementIsH264 = encoderElement.Contains("h264", StringComparison.OrdinalIgnoreCase);
        var elementIsAv1 = encoderElement.Contains("av1", StringComparison.OrdinalIgnoreCase) || encoderElement == "rav1enc";
        var presetWantsH264 = codec == DeviceVideoCodec.H264;
        var presetWantsAv1 = codec == DeviceVideoCodec.Av1;
        if (elementIsH264 && !presetWantsH264)
        {
            throw new EncoderUnavailableException(encoderElement, $"element produces H.264 but the device video codec is '{codec}'.");
        }
        if (elementIsAv1 && !presetWantsAv1)
        {
            throw new EncoderUnavailableException(encoderElement, $"element produces AV1 but the device video codec is '{codec}'.");
        }

        // GOP duration is PER-DEVICE (ADR-0057 (f)); contract default 1.6 s for both codecs (ADR-0029:
        // cmafmux needs GOP ≤ fragment-duration to start each fragment on a keyframe). Config isn't validated
        // at save (ADR-0010), so guard the one mathematically nonsensical case here.
        if (gopSeconds <= 0)
        {
            throw new EncoderParamInvalidException("gopSeconds",
                gopSeconds.ToString(CultureInfo.InvariantCulture),
                "GOP duration must be > 0 seconds (devices[].video.gopSeconds).");
        }
        var gopFrames = ComputeGopFrames(frameRate, gopSeconds);
        var bitrateForProperty = unit == BitrateUnit.Kbps ? bitrateKbps : bitrateKbps * 1000;
        var keyframePropName = KeyframeProps.TryGetValue(encoderElement, out var kp) ? kp : "gop-size";

        // videoconvert with NO downstream format capsfilter: let the encoder's sink template drive negotiation.
        // Encoders accept different formats (NVENC/QSV want NV12, x264enc many, rav1enc planar-only); forcing
        // one format breaks whichever encoder lacks it in sink caps (a prior I420 hardcode killed NV12-only qsvh264enc).
        // Exception: rav1enc is planar-only, so pin I420 (cheapest planar) since upstream may emit NV12.
        if (encoderElement == "rav1enc")
        {
            launch.Append("! videoconvert ! video/x-raw,format=I420 ");
        }
        else
        {
            launch.Append("! videoconvert ");
        }

        // Element + properties on one gst-launch token group (gst-launch attaches properties to the most
        // recently introduced element, so keyframe/bitrate/tuning must stay under the same token).
        launch.Append(CultureInfo.InvariantCulture, $"! {encoderElement} name=rz_video_encoder {keyframePropName}={gopFrames} bitrate={bitrateForProperty} ");

        // Per-element low-latency / speed tuning.
        switch (encoderElement)
        {
            case "x264enc":
                // tune=zerolatency + ultrafast + sliced threads. cabac=false and bframes=0 are mandatory for
                // VLC ingest stability (reference).
                launch.Append("tune=zerolatency speed-preset=ultrafast vbv-buf-capacity=300 sliced-threads=true threads=0 cabac=false bframes=0 byte-stream=true aud=true ");
                break;
            case "rav1enc":
                // gst-plugins-rs rav1e binding, fastest deliverable path:
                //   speed-preset=10  — rav1e max speed (0..10).
                //   low-latency=true — disables look-ahead rate smoothing; emit each frame as soon as encodable.
                //   tile-cols/rows=2 — 4 tiles → up to 4 parallel threads; without tiles rav1e is effectively
                //                      single-threaded. 2×2 is conservative (diminishing returns past 4 tiles).
                // rdo-lookahead-frames is NOT set: the element exposes it but never writes it through to
                // rav1e::Config (verified against imp.rs), so it has no effect.
                // Operator note: rav1e is sub-realtime on consumer CPUs (~21 fps at 480p on an 8-core laptop);
                // encode spikes stall the shared pipeline and correlate with Opus audio gaps. H.264+AAC is the
                // first-run default; AV1 stays supported for hardware AV1 (nvav1enc/qsvav1enc) or with SVT-AV1.
                launch.Append("low-latency=true speed-preset=10 tile-cols=2 tile-rows=2 ");
                break;
            case "nvav1enc":
            case "nvh264enc":
                // preset=3 (low-latency-hq, NVENC "live encode"); rc-mode=cbr keeps bitrate near target for RTSP.
                launch.Append("preset=3 rc-mode=cbr ");
                break;
            case "qsvav1enc":
            case "qsvh264enc":
                // low-latency forces the hardware path; QSV software fallback isn't worth shipping over x264enc/rav1enc.
                launch.Append("low-latency=true ");
                break;
            case "mfh264enc":
                // rc-mode=cbr near target for RTSP (default uvbr drifts off-target); low-latency for live. ADR-0050.
                launch.Append("rc-mode=cbr low-latency=true ");
                break;
        }

        return presetWantsH264;
    }

    /// <summary>
    /// Append the parser + caps + RTP payloader (<c>pay0</c>) for the video lane, given whether the encoder
    /// core emitted H.264 (<paramref name="presetWantsH264"/>) or AV1. Extracted from
    /// <see cref="AppendVideoEncoderAndPayloader"/> so the encoder-core helper can be shared with the
    /// mp4-mux tail (W10.3 file validation).
    /// </summary>
    private static void AppendVideoParserAndPayloader(StringBuilder launch, bool presetWantsH264)
    {
        // Parser + caps + RTP payloader. AV1 payloader is in gst-plugins-rs (gstrsrtp, bundle-whitelisted).
        if (presetWantsH264)
        {
            // config-interval=-1 + disable-passthrough re-emits SPS/PPS at every IDR (VLC needs this for
            // mid-stream rejoin). byte-stream/au matches rtph264pay's input.
            launch.Append("! h264parse config-interval=-1 disable-passthrough=true ");
            // No profile= constraint: forcing constrained-baseline broke QSV (qsvh264enc only emits
            // baseline/main/high); each encoder's native default plays in VLC and Receiver MSE equally.
            launch.Append("! video/x-h264,stream-format=byte-stream,alignment=au ");
            launch.Append("! rtph264pay config-interval=-1 name=pay0 pt=96 ");
        }
        else
        {
            // AV1: av1parse normalises OBU framing to TU alignment (what rtpav1pay expects).
            launch.Append("! av1parse ");
            launch.Append("! video/x-av1,stream-format=obu-stream,alignment=tu ");
            launch.Append("! rtpav1pay name=pay0 pt=96 ");
        }
    }

    /// <summary>
    /// Append the audio encoder + parser + RTP payloader chain for ONE logical track. Caller owns the preceding
    /// matrix / channel-mask caps.
    ///
    /// <para>
    /// <b>AAC: rtpmp4gpay, not rtpmp4apay.</b> <c>rtpmp4apay</c> (MP4A-LATM) was unstable for multi-channel
    /// (VLC silently fell back to stereo or lost audio); <c>rtpmp4gpay</c> (MPEG4-GENERIC) stayed stable.
    /// </para>
    /// </summary>
    /// <param name="launch">Target builder.</param>
    /// <param name="codec">Device audio codec (ADR-0057 (f) — replaces the deleted <c>EncoderPreset</c>).</param>
    /// <param name="encoderElement">Node-global element for the codec (opusenc / avenc_aac / fdkaacenc).</param>
    /// <param name="audioBitrateKbps">Per-device bitrate (<c>devices[].audio.bitrateKbps</c>). Converted to bps unconditionally — both opusenc and avenc_aac take bps.</param>
    /// <param name="payIndex">Zero-based RTSP pay element index. Caller is responsible for
    /// global numbering across video + audio tracks per ADR-0026: when video is also
    /// present, audio starts at 1 (video=pay0, audio track 0 = pay1, audio track 1 = pay2);
    /// when audio runs alone, the first audio track is pay0. Payload type = 96 + payIndex
    /// (96 reserved for the video lane, 97+ for audio when both present; audio-only
    /// path starts at 96).</param>
    public static void AppendAudioEncoderAndPayloader(
        StringBuilder launch,
        DeviceAudioCodec codec,
        string encoderElement,
        int audioBitrateKbps,
        int payIndex)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentException.ThrowIfNullOrEmpty(encoderElement);
        if (payIndex < 0) throw new ArgumentOutOfRangeException(nameof(payIndex), payIndex, "Pay index must be non-negative.");

        var audioBitrateBps = audioBitrateKbps * 1000;
        var payElementName = $"pay{payIndex}";
        var payloadType = 96 + payIndex;

        // Cross-check element vs the device codec (ADR-0057 (f)) to fail fast on misconfigured ops files.
        var elementIsOpus = encoderElement == "opusenc";
        var elementIsAvencAac = encoderElement == "avenc_aac";
        var elementIsFdkAac = encoderElement == "fdkaacenc";
        var elementIsAac = elementIsAvencAac || elementIsFdkAac;
        if (!elementIsOpus && !elementIsAac)
        {
            throw new EncoderUnavailableException(encoderElement,
                "audio encoder must be one of 'opusenc', 'avenc_aac', 'fdkaacenc'.");
        }
        if (elementIsOpus && codec != DeviceAudioCodec.Opus)
        {
            throw new EncoderUnavailableException(encoderElement, $"opusenc with device audio codec '{codec}'; expected 'opus'.");
        }
        if (elementIsAac && codec != DeviceAudioCodec.Aac)
        {
            throw new EncoderUnavailableException(encoderElement, $"{encoderElement} with device audio codec '{codec}'; expected 'aac'.");
        }

        if (elementIsAac)
        {
            if (elementIsFdkAac)
            {
                // fdkaacenc (Fraunhofer FDK AAC via gst-plugins-bad). Properties differ
                // from avenc_aac:
                //   - bitrate is in bps (same as avenc_aac).
                //   - afterburner=true enables FDK's higher-quality (but slower) encoding
                //     mode. Live broadcast use is well inside FDK's real-time envelope on
                //     consumer CPUs; the quality bump is worth the cycles.
                //   - no aac-pce property: FDK's PCE behaviour is driven by the input
                //     channel-mask + count rather than a boolean. The device path now feeds
                //     the codec-CANONICAL mask (PositionedRelabelStage → ChannelMaskFor):
                //     4-channel AAC = 4.0 surround (mask 0x107 = FL+FR+FC+RC), so FDK emits a
                //     STANDARD AAC stream with channel_configuration=4 instead of the earlier
                //     non-standard channel_configuration=0 + PCE (quad mask 0x33). The standard
                //     4.0 layout plays in VLC AND Chrome MSE LL-DASH (verified 2026-06-17) —
                //     supplying the canonical AAC mask fixed the earlier 4ch-Chrome breakage.
                //     See ChannelMaskFor's XML-doc.
                launch.Append(CultureInfo.InvariantCulture, $"! fdkaacenc bitrate={audioBitrateBps} afterburner=true ");
            }
            else
            {
                // avenc_aac (gst-libav ffmpeg backend). aac-pce=false suppresses Program
                // Config Element generation; with PCE on, some receivers reject the
                // stream because the PCE precedes the audio payload in an unexpected
                // order. The encoder hard-codes channel_configuration from channel COUNT
                // (not from channel-mask), so 4-channel output is MPEG 4.0 surround
                // (channel_configuration=4) — this plays in VLC and Chrome MSE LL-DASH
                // (verified 2026-06-17, both AAC encoders).
                launch.Append(CultureInfo.InvariantCulture, $"! avenc_aac bitrate={audioBitrateBps} aac-pce=false ");
            }
            launch.Append("! aacparse ");
            // base-profile=lc is the only AAC profile we ship; broader receiver compat
            // (Receiver Phase 2 LL-DASH AdaptationSets, Chrome MSE) and matches the codec
            // map UI's documented capability matrix.
            launch.Append("! audio/mpeg,mpegversion=4,base-profile=lc,stream-format=raw ");
            // MP4A-LATM (rtpmp4apay) is REJECTED here — see XML-doc rationale.
            launch.Append(CultureInfo.InvariantCulture, $"! rtpmp4gpay name={payElementName} pt={payloadType} ");
            return;
        }

        // Opus path. opusenc bitrate is in bps and accepts 4000..650000 — Phase 1b's
        // typical 128 kbps lands well inside the range. inband-fec + dtx are out of
        // scope for live RTSP (FEC needs explicit packet-loss percentage tuning that we
        // don't have observability for in Phase 1b).
        launch.Append(CultureInfo.InvariantCulture, $"! opusenc bitrate={audioBitrateBps} ");
        launch.Append(CultureInfo.InvariantCulture, $"! rtpopuspay name={payElementName} pt={payloadType} ");
    }

    /// <summary>
    /// Phase 10 W10.3 device-composition file-validation variant of
    /// <see cref="AppendAudioEncoderAndPayloader"/>: emits the SAME audio encoder (+ AAC parser) but
    /// terminates at <c>! &lt;muxName&gt;.</c> instead of an RTP payloader, so the device composition's
    /// first audio track can be muxed into the validation mp4
    /// (<see cref="Pipeline.DeviceLaunchBuilder.BuildForFile"/>, verification ladder §3). Opus muxes into
    /// mp4 as <c>Opus</c> sample entries (mp4mux supports it). Not used on the RTSP path.
    /// </summary>
    /// <param name="launch">Target builder (already carrying the track's channel caps + convert/resample).</param>
    /// <param name="codec">Device audio codec (ADR-0057 (f)). Drives the cross-check against <paramref name="encoderElement"/>.</param>
    /// <param name="encoderElement">Node-global element for the codec (opusenc / avenc_aac / fdkaacenc).</param>
    /// <param name="audioBitrateKbps">Device audio bitrate (kbps; converted to bps inline).</param>
    /// <param name="muxName">gst-launch name of the mux element to terminate into (e.g. <c>rzmux</c>).</param>
    public static void AppendAudioEncoderToMuxTail(
        StringBuilder launch,
        DeviceAudioCodec codec,
        string encoderElement,
        int audioBitrateKbps,
        string muxName)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentException.ThrowIfNullOrEmpty(encoderElement);
        ArgumentException.ThrowIfNullOrEmpty(muxName);

        var audioBitrateBps = audioBitrateKbps * 1000;

        // Same element↔codec cross-check as the payloader form (fail fast on misconfigured ops files).
        var elementIsOpus = encoderElement == "opusenc";
        var elementIsAvencAac = encoderElement == "avenc_aac";
        var elementIsFdkAac = encoderElement == "fdkaacenc";
        var elementIsAac = elementIsAvencAac || elementIsFdkAac;
        if (!elementIsOpus && !elementIsAac)
        {
            throw new EncoderUnavailableException(encoderElement,
                "audio encoder must be one of 'opusenc', 'avenc_aac', 'fdkaacenc'.");
        }
        if (elementIsOpus && codec != DeviceAudioCodec.Opus)
        {
            throw new EncoderUnavailableException(encoderElement, $"opusenc with device audio codec '{codec}'; expected 'opus'.");
        }
        if (elementIsAac && codec != DeviceAudioCodec.Aac)
        {
            throw new EncoderUnavailableException(encoderElement, $"{encoderElement} with device audio codec '{codec}'; expected 'aac'.");
        }

        if (elementIsAac)
        {
            if (elementIsFdkAac)
            {
                launch.Append(CultureInfo.InvariantCulture, $"! fdkaacenc bitrate={audioBitrateBps} afterburner=true ");
            }
            else
            {
                launch.Append(CultureInfo.InvariantCulture, $"! avenc_aac bitrate={audioBitrateBps} aac-pce=false ");
            }
            launch.Append("! aacparse ");
            launch.Append("! audio/mpeg,mpegversion=4,base-profile=lc,stream-format=raw ");
            launch.Append(CultureInfo.InvariantCulture, $"! {muxName}. ");
            return;
        }

        // Opus into mp4 (mp4mux Opus sample entry). opusparse normalises framing for mp4mux — it requires a
        // PARSED stream (mirrors aacparse on the AAC path / h264parse on the video path); without it mp4mux
        // fails caps negotiation at runtime.
        launch.Append(CultureInfo.InvariantCulture, $"! opusenc bitrate={audioBitrateBps} ");
        launch.Append("! opusparse ");
        launch.Append(CultureInfo.InvariantCulture, $"! {muxName}. ");
    }

    /// <summary>
    /// Q3 keyframe interval derivation: <c>gop = ceil(gopSeconds × fpsNum / fpsDen)</c>.
    /// <paramref name="gopSeconds"/> is per-device (<c>devices[].video.gopSeconds</c>,
    /// ADR-0057 (f)); the contract default is <b>1.6 s</b> for both codec families per
    /// ADR-0029 (2026-05-26 sample-grid alignment revision).
    /// <para>
    /// <b>Coupling invariant.</b> For LL-DASH alignment <paramref name="gopSeconds"/> SHOULD equal
    /// Receiver's <c>DashConfig.SegmentDurationMs / 1000</c> (or be a divisor of it). cmafmux starts
    /// each fragment on a keyframe — when GOP &gt; fragment-duration cmafmux buffers
    /// input waiting for the next keyframe, producing uneven fragments and rebuffer-prone
    /// playback. With the contract default and the Receiver default both at 1.6 s the coupling
    /// holds automatically; deviating per device is the operator's explicit trade (the UI hints
    /// it). The runtime check (Receiver→Source probe at <c>runtime/start</c>) remains deferred.
    /// </para>
    /// <para>
    /// <b>Precondition.</b> The caller guarantees <paramref name="gopSeconds"/> &gt; 0 — the guard in
    /// <see cref="AppendVideoEncoderCore"/> is load-bearing. A negative value would flow through
    /// <c>Math.Ceiling</c> to a negative frame count (e.g. <c>key-int-max=-1</c>), which x264enc
    /// silently treats as "no periodic keyframes", breaking LL-DASH fragmenting with no error.
    /// This method does not re-validate.
    /// </para>
    /// </summary>
    /// <param name="frameRate">Rational <c>"num/den"</c> — the device compositor's pinned output rate.</param>
    /// <param name="gopSeconds">Target GOP duration in seconds (per-device, ADR-0057 (f); default 1.6 per ADR-0029).</param>
    /// <exception cref="EncoderParamInvalidException">
    /// Frame rate string is not <c>num</c> or <c>num/den</c>, or denominator is zero
    /// (division by zero would silently produce <see cref="int.MaxValue"/>).
    /// </exception>
    internal static int ComputeGopFrames(string frameRate, double gopSeconds)
    {
        ArgumentException.ThrowIfNullOrEmpty(frameRate);

        var slash = frameRate.IndexOf('/');
        int num, den;
        if (slash < 0)
        {
            if (!int.TryParse(frameRate, NumberStyles.Integer, CultureInfo.InvariantCulture, out num))
            {
                throw new EncoderParamInvalidException("frameRate", frameRate, "not parseable as integer or 'num/den'.");
            }
            den = 1;
        }
        else
        {
            if (!int.TryParse(frameRate.AsSpan(0, slash), NumberStyles.Integer, CultureInfo.InvariantCulture, out num)
                || !int.TryParse(frameRate.AsSpan(slash + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out den))
            {
                throw new EncoderParamInvalidException("frameRate", frameRate, "numerator/denominator not parseable.");
            }
        }
        if (den == 0)
        {
            throw new EncoderParamInvalidException("frameRate", frameRate, "denominator is zero.");
        }
        if (num <= 0)
        {
            throw new EncoderParamInvalidException("frameRate", frameRate, "numerator is non-positive.");
        }
        return (int)Math.Ceiling(gopSeconds * num / den);
    }

    private enum BitrateUnit
    {
        Kbps,
        Bps,
    }
}
