using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Encoding;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// Per-device composition launch-string + topology authority
/// (<see href="../../../docs/adr/0043-inprocess-raw-fanout-composition.md">ADR-0043</see> §Decision 2-3,
/// <see href="../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057</see> (e)/(f)).
/// Emits a <c>gst_parse_launch</c> string that composites a <see cref="VirtualDevice"/>'s 1..4 video
/// sources into a COMPUTED grid (<see cref="VirtualDeviceLayout.ComputedLayout"/>, quadrant = index in
/// <see cref="VirtualDevice.VideoSourceIds"/>) and concatenates its audio sources' channels into
/// ≤4-channel tracks (<c>deinterleave</c>→<c>interleave</c>), re-encoded at the per-device settings and
/// terminated in RTP payloaders. Pay numbering: with video, <c>pay0</c> is video and audio is
/// <c>pay1..payN</c>; an audio-only device (0 video) has no video lane and audio occupies
/// <c>pay0..payN-1</c> (ADR-0058).
///
/// <para>
/// <b>Dual use (ADR-0044).</b> The same string is BOTH a standalone <c>gst_parse_launch</c> pipeline
/// (validation) AND the gst-rtsp-server factory launch — the appsrc cells are fed by the
/// <see cref="RawFanout"/> at media-configure, and the payloaders satisfy gst-rtsp-server's <c>payN</c>
/// contract. <see cref="DeviceMediaBinding"/> owns the managed lifecycle (fan-out wiring + dynamic
/// <c>deinterleave</c> pad linking + refcount acquire + the processing-bridge pumps).
/// </para>
///
/// <para>
/// <b>Why a launch string and not managed bin assembly.</b> gst-rtsp-server's media factory takes a
/// <c>gst_parse_launch</c> string (ADR-0016), so building the composition the same way makes the
/// standalone-validated topology byte-identical to what the mount factory runs.
/// </para>
///
/// <para>
/// <b>Static topology vs dynamic linking (ADR-0043 §Decision 3).</b> <c>deinterleave</c> exposes its mono
/// <c>src_%u</c> pads DYNAMICALLY, so a static launch string cannot link the splits. This builder declares
/// the appsrc→audioconvert→deinterleave chains AND, per track, the <c>interleave</c> with one
/// statically-linked decoupling <c>queue</c> per member (see <see cref="AppendTrackMemberQueues"/> for WHY
/// the queue is load-bearing); <see cref="DeviceMediaBinding"/> wires the deinterleave src pads into those
/// queues on pad-added using the map from <see cref="PlanAudioTracks"/>.
/// </para>
///
/// <para>
/// <b>Processing stages (ADR-0057 (c)).</b> Per-device processing is expressed as named anchors that
/// <see cref="DeviceMediaBinding"/> pumps with managed bridges at media-configure. Video:
/// <c>compositor → face-blur pair (FaceBlurBridge, ADR-0035) → timeoverlay/clockoverlay → encoder</c>
/// (overlay AFTER the blur point so timestamps are never blurred). Audio per track:
/// <c>interleave → voice-anon pair (ADR-0036) → burst pair (track 0 only, ADR-0056) → encoder feed</c>
/// (burst after voice-anon so the marker lands on the ANONYMIZED signal). Each pair is declared only when
/// its config gate is on; a launch-declared but unpumped pair stalls preroll forever, which is WHY
/// <see cref="BuildForFile"/> never declares any pair.
/// </para>
/// </summary>
internal static class DeviceLaunchBuilder
{
    /// <summary>Maximum channels per audio track — encoders apply LFE/surround filtering at ≥5 channels, so we cap each <c>1×C</c> track at 4 (ADR-0043 §Decision 3).</summary>
    internal const int MaxChannelsPerTrack = 4;

    /// <summary>
    /// One audio track in the device's concatenated audio: the contiguous slice of ordered mono channels
    /// (add-order across audio sources) that feed one <c>interleave</c>+encoder+payloader chain. Produced by
    /// <see cref="PlanAudioTracks"/>; consumed by both the launch builder (to size the <c>interleave</c>
    /// caps + name the elements) and <see cref="DeviceMediaBinding"/> (to map dynamic
    /// <c>deinterleave</c> pads onto <c>interleave</c> sink slots).
    /// </summary>
    /// <param name="TrackIndex">Zero-based track index (drives the <c>il_t&lt;k&gt;</c> element name +
    /// <c>pay&lt;videoPayBase+k&gt;</c>, where <c>videoPayBase</c>=1 for a device with a video lane and 0
    /// for an audio-only device whose audio occupies <c>pay0</c> onward — ADR-0058; ADR-0026 pay numbering).</param>
    /// <param name="ChannelCount">Number of mono channels in this track (1..4).</param>
    /// <param name="Members">Ordered (sourceId, channelWithinSource) pairs feeding this track's interleave sinks, sink slot = list position.</param>
    internal readonly record struct AudioTrackPlan(int TrackIndex, int ChannelCount, IReadOnlyList<AudioChannelRef> Members);

    /// <summary>One mono channel contributed by an audio source: <paramref name="SourceId"/>'s <paramref name="ChannelIndex"/>-th deinterleave src pad (<c>src_&lt;ChannelIndex&gt;</c>).</summary>
    /// <param name="SourceId">Audio pool source id (the <c>di_&lt;SourceId&gt;</c> deinterleave that emits this channel).</param>
    /// <param name="ChannelIndex">Zero-based channel within that source (matches the <c>deinterleave</c> <c>src_%u</c> ordinal).</param>
    internal readonly record struct AudioChannelRef(string SourceId, int ChannelIndex);

    /// <summary>
    /// Build the RTSP-form device composition launch string: when the device carries video, video →
    /// <c>pay0</c> and audio tracks → <c>pay1..payN</c>; for an audio-only device (0 video iff ≥1 audio,
    /// ADR-0058) the video lane is omitted entirely (no compositor / video encoder / pay0-video) and the
    /// audio tracks occupy <c>pay0..payN-1</c>. This is the form gst-rtsp-server's media factory runs.
    /// </summary>
    /// <param name="cfg">Source config — supplies the per-codec encoder ELEMENT map (ADR-0057 (f)) + the split source pools.</param>
    /// <param name="device">The virtual device to composite (per-device codec/bitrate/fps/GOP settings).</param>
    /// <returns>A <c>gst_parse_launch</c>-syntax string.</returns>
    /// <exception cref="ArgumentException">A device source id does not resolve in its pool (callers gate on <see cref="SourceConfigRunnability.CheckDeviceRunnability"/> first; defensive).</exception>
    /// <exception cref="EncoderUnavailableException">The node-global element for one of the device's codecs is empty or invalid for that codec (<c>encoder_unavailable</c> fail-fast — thrown BEFORE any launch text is assembled).</exception>
    public static string Build(SourceConfig cfg, VirtualDevice device)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(device);

        // Fail fast on missing encoder element selection BEFORE assembling launch text
        // (encoder_unavailable — never silent substitution). Each lane's encoder is resolved ONLY when
        // that lane exists (ADR-0058): an audio-only device needs no video encoder, video-only no audio.
        var hasVideo = device.VideoSourceIds.Count > 0;
        var videoElement = hasVideo ? ResolveVideoEncoderElement(cfg, device) : null;
        var audioElement = device.AudioSourceIds.Count > 0 ? ResolveAudioEncoderElement(cfg, device) : null;

        var sb = new StringBuilder(4096);

        // ── Video lane: compositor canvas + per-quadrant geometry + processing (blur/overlay) + encode
        //    → pay0 + per-cell appsrc chains. Built ONLY when ≥1 video source (ADR-0058): an audio-only
        //    device emits no compositor / video encoder / pay0-video, and audio takes pay0.
        if (hasVideo)
        {
            AppendCompositorAndGeometry(sb, device);
            var frameRate = FrameRateFraction(device);
            AppendVideoProcessing(sb, device, frameRate, includeBridgePairs: true);
            EncoderLaunchBuilder.AppendVideoEncoderAndPayloader(
                sb, device.Video.Codec, videoElement!, device.Video.BitrateKbps, frameRate, device.Video.GopSeconds);
            sb.Append(' ');
            AppendVideoCellChains(sb, device, frameRate);
        }

        // ── Audio lane. Pay base = number of video pays: 1 when a video pay0 exists, else 0 so audio
        //    occupies pay0..payN-1 for an audio-only mount (ADR-0058).
        AppendAudioRtsp(sb, cfg, device, audioElement, videoPayBase: hasVideo ? 1 : 0);

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Validation variant of <see cref="Build"/>: composites identically but terminates video + the FIRST
    /// audio track in <c>mp4mux ! filesink</c> instead of RTP payloaders, so the full
    /// fan-out→compositor→encode path is smoke-testable to a probe-able file. NO bridge pair (face-blur,
    /// voice-anon, burst) is declared — the pairs are pumped by <see cref="DeviceMediaBinding"/>, and an
    /// unpumped pair would stall the standalone pipeline's preroll forever; so this exercises the
    /// UNPROCESSED composition. The overlay stage IS included when enabled (plain launch elements).
    /// </summary>
    /// <param name="cfg">Source config (per-codec element map + split pools).</param>
    /// <param name="device">The device to composite.</param>
    /// <param name="mp4Path">Filesink path (gst-launch syntax — forward slashes, no spaces).</param>
    public static string BuildForFile(SourceConfig cfg, VirtualDevice device, string mp4Path)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(device);
        ArgumentException.ThrowIfNullOrEmpty(mp4Path);

        // Same fail-fast ordering as Build: resolve elements before assembling text. Each lane's encoder
        // resolved ONLY when that lane exists (ADR-0058).
        var hasVideo = device.VideoSourceIds.Count > 0;
        var videoElement = hasVideo ? ResolveVideoEncoderElement(cfg, device) : null;
        var audioElement = device.AudioSourceIds.Count > 0 ? ResolveAudioEncoderElement(cfg, device) : null;

        var sb = new StringBuilder(4096);

        // Shared mux+filesink sink; both lanes target it by name.
        sb.Append(CultureInfo.InvariantCulture, $"mp4mux name=rzmux ! filesink location={mp4Path} ");

        // Video lane: compositor → canvas caps (+ overlay; NO bridge pairs — see XML doc) → ES encode
        // (NO payloader) → parser → mux. Built ONLY when ≥1 video source (ADR-0058).
        if (hasVideo)
        {
            AppendCompositorAndGeometry(sb, device);
            var frameRate = FrameRateFraction(device);
            AppendVideoProcessing(sb, device, frameRate, includeBridgePairs: false);
            EncoderLaunchBuilder.AppendVideoEncoderToMuxTail(
                sb, device.Video.Codec, videoElement!, device.Video.BitrateKbps, frameRate, device.Video.GopSeconds, muxName: "rzmux");
            sb.Append(' ');
            AppendVideoCellChains(sb, device, frameRate);
        }

        // Audio lane: only the FIRST track muxed (single-track mp4 validation).
        if (device.AudioSourceIds.Count > 0)
        {
            AppendAudioDeinterleaveChains(sb, device);
            var plan = PlanAudioTracks(cfg, device);
            AppendInterleaveHead(sb, plan[0]);
            AppendEncoderFeed(sb, plan[0], device.Audio.Codec, EffectiveAudioOutputRate(device));
            EncoderLaunchBuilder.AppendAudioEncoderToMuxTail(
                sb, device.Audio.Codec, audioElement!, device.Audio.BitrateKbps, muxName: "rzmux");
            sb.Append(' ');
            AppendTrackMemberQueues(sb, plan[0]);
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Preview variant of <see cref="Build"/> (ADR-0057 (d)): composites the SAME processed device output
    /// (face-blur / voice-anon / burst pairs + overlay) but terminates video in <c>jpegenc → appsink</c>
    /// (<see cref="PreviewSinkName"/>) and each audio track in <c>level → fakesink</c> (no audio encode).
    /// Unlike <see cref="BuildForFile"/> this DOES declare the bridge pairs: <see cref="DevicePreviewHost"/>
    /// runs the <see cref="DeviceMediaBinding"/> wiring before PLAYING, so every pair gets its pump. No
    /// encoder element is resolved (preview never encodes).
    ///
    /// <para>
    /// <b>Audio-only preview (ADR-0058).</b> 0 video sources → the video lane is omitted and preview is
    /// levels-only (each audio track ends in <c>level → fakesink</c>; the SourceAdminClient renders a
    /// levels-only modal). A device with neither lane throws (defensive — runnability gates it).
    /// </para>
    /// </summary>
    /// <param name="cfg">Source config (split pools; encoder map intentionally unused).</param>
    /// <param name="device">The device to composite.</param>
    public static string BuildForPreview(SourceConfig cfg, VirtualDevice device)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(device);

        var hasVideo = device.VideoSourceIds.Count > 0;
        // Defensive: the preview endpoint gates on CheckDeviceRunnability (≥1 of video/audio, ADR-0058),
        // so a device with neither lane can't reach here — fail loud rather than emit an empty pipeline.
        if (!hasVideo && device.AudioSourceIds.Count == 0)
        {
            throw new ArgumentException(
                $"Device '{device.Name}' has neither video nor audio sources — nothing to preview (runnability should have gated this).",
                nameof(device));
        }

        var sb = new StringBuilder(4096);

        // Video lane: compositor → processing (bridge pairs INCLUDED — the preview host pumps them) →
        // JPEG appsink. quality=70 because this is the operator's only view of the processed output.
        // max-buffers=1 + drop=true: a monitor, not a recording — a slow HTTP client gets the freshest
        // frame and never back-pressures the compositor. sync=false because cell PTS are in the PRODUCER
        // pipelines' clock domain; syncing this standalone appsink against its own base-time would mis-pace.
        // Built ONLY when ≥1 video source (ADR-0058).
        if (hasVideo)
        {
            AppendCompositorAndGeometry(sb, device);
            var frameRate = FrameRateFraction(device);
            AppendVideoProcessing(sb, device, frameRate, includeBridgePairs: true);
            sb.Append(CultureInfo.InvariantCulture,
                $"! videoconvert ! jpegenc quality=70 ! appsink name={PreviewSinkName} max-buffers=1 drop=true sync=false ");
            AppendVideoCellChains(sb, device, frameRate);
        }

        // Audio lane: same per-source deinterleave + per-track interleave + bridge pairs as Build, but
        // each track ends in level → fakesink — levels are the only audio output of the preview graph.
        if (device.AudioSourceIds.Count > 0)
        {
            AppendAudioDeinterleaveChains(sb, device);
            var burst = device.Processing?.Instrumentation?.Burst;
            var burstActive = burst is { Enabled: true, IntervalSec: > 0 };
            var voiceAnonActive = device.Processing?.AudioPrivacy?.Enabled == true;
            var plan = PlanAudioTracks(cfg, device);
            foreach (var track in plan)
            {
                AppendInterleaveHead(sb, track);
                if (voiceAnonActive)
                {
                    AppendVoiceAnonBridgePair(sb, track);
                }
                if (burstActive && track.TrackIndex == 0)
                {
                    AppendBurstBridgePair(sb, track);
                }
                AppendLevelStage(sb, track.TrackIndex);
                // fakesink terminates the track (no encoder in the preview graph). sync=false + async=false
                // — live monitor; the sink must neither pace nor gate preroll.
                sb.Append("! fakesink sync=false async=false ");
                AppendTrackMemberQueues(sb, track);
            }
        }

        return sb.ToString().TrimEnd();
    }

    // ── Video topology ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The device's pinned output frame-rate caps fraction. The operator-facing fps is an INTEGER
    /// (<see cref="DeviceVideoSettings.FrameRateFps"/>); the <c>N/1</c> fraction is a GStreamer wire detail
    /// (ADR-0057 (f) — fractional NTSC rates out of scope).
    /// </summary>
    private static string FrameRateFraction(VirtualDevice device)
        => string.Create(CultureInfo.InvariantCulture, $"{device.Video.FrameRateFps}/1");

    private static void AppendCompositorAndGeometry(StringBuilder sb, VirtualDevice device)
    {
        // compositor = the canvas. background=black so unfilled quadrants / not-yet-flowing sources render
        // black rather than garbage. Named "comp" so per-cell sink-pad props address comp.sink_<padIndex>
        // and the processing splice has a stable upstream anchor.
        sb.Append("compositor name=comp background=black ");

        // Layout COMPUTED from the video source count; quadrant i = VideoSourceIds[i], so pad index ==
        // quadrant == list index (ADR-0057 (e)).
        var layout = VirtualDeviceLayout.ComputedLayout(device.VideoSourceIds.Count);
        var geometry = LayoutGeometry(layout, device.Output.Width, device.Output.Height);
        for (var i = 0; i < device.VideoSourceIds.Count; i++)
        {
            var (x, y, w, h) = geometry(i);
            // Per-request-pad props are written DIRECTLY on the element as `sink_<i>::prop=..` (NOT
            // `comp.sink_<i>::prop`, which the parser rejects as a dangling element reference). xpos/ypos
            // place the cell; width/height define its box. The COMPOSITOR scales each source into its box:
            // sizing-policy=keep-aspect-ratio fits the whole source with preserved aspect ratio, centering
            // and padding (blends into background=black) — letterbox, not stretch/crop. Cell chains feed
            // native frames (no upstream videoscale), so the compositor's scaler does ALL geometry; a
            // pre-scale path with fixed cell caps fought this pad's scaler and cropped the source.
            sb.Append(CultureInfo.InvariantCulture,
                $"sink_{i}::xpos={x} sink_{i}::ypos={y} sink_{i}::width={w} sink_{i}::height={h} sink_{i}::sizing-policy=keep-aspect-ratio ");
        }
    }

    /// <summary>
    /// Append the compositor-output → encoder-feed video segment with the per-device processing stages
    /// (ADR-0057 (c)): the face-blur appsink/appsrc pair when <c>processing.confidentiality.enabled</c>
    /// (and <paramref name="includeBridgePairs"/>), then <c>timeoverlay ! clockoverlay</c> when overlay is
    /// enabled — overlay strictly AFTER the blur point so timestamps are never blurred. The caller appends
    /// the encoder chain (which starts with its own <c>videoconvert</c>).
    ///
    /// <para>
    /// <b>Caps placement.</b> The canvas pin (W×H + device fps) the plain path expresses as a capsfilter
    /// moves ONTO the bridge caps in the blur path (same fields + <c>format=BGR</c>); the pin still
    /// propagates upstream to the compositor so the canvas never renegotiates. BGR is the OpenCvSharp-native
    /// layout (ADR-0035), pinned so the pump does zero per-frame conversion.
    /// </para>
    /// </summary>
    /// <param name="includeBridgePairs">False for the standalone file-validation form
    /// (<see cref="BuildForFile"/>) — an unpumped appsink/appsrc pair would stall preroll forever.</param>
    private static void AppendVideoProcessing(StringBuilder sb, VirtualDevice device, string frameRate, bool includeBridgePairs)
    {
        var blurActive = includeBridgePairs && device.Processing?.Confidentiality?.Enabled == true;
        if (blurActive)
        {
            var caps = BlurBridgeCaps(device, frameRate);
            // Read side. emit-signals for the pump; sync=false (live consumer — upstream paces); async=false
            // so the appsink does not gate preroll; bounded max-buffers WITHOUT drop so a slow blur
            // back-pressures rather than losing frames (ADR-0035 §Consequences).
            sb.Append(CultureInfo.InvariantCulture,
                $"comp. ! videoconvert ! {caps} ! appsink name={BlurSinkName} emit-signals=true sync=false async=false max-buffers=2 ");
            // Write side: re-emits byte-identical caps; PTS copied verbatim so the appsrc must not re-stamp
            // (do-timestamp=false). block=true + ~4 BGR frames of headroom bound memory. A blocking push CAN
            // deadlock pipeline NULL (the pump runs ON the appsink's streaming thread; bins NULL sinks first,
            // so the appsink can't deactivate while its thread waits in the appsrc) — broken by quiescing the
            // bridge (per-element appsrc flush, see Quiesce) BEFORE the pipeline NULLs. leaky-type=downstream
            // was REJECTED: appsrc's leaky dequeue hits a g_assert abort when events interleave the queue.
            var maxBytes = (ulong)device.Output.Width * (ulong)device.Output.Height * 3UL * 4UL;
            sb.Append(CultureInfo.InvariantCulture,
                $"appsrc name={BlurSrcName} is-live=true format=time do-timestamp=false block=true max-bytes={maxBytes} caps=\"{caps}\" ");
        }
        else
        {
            // Plain path: pin the canvas caps directly (blur off, or the file-validation form which
            // never declares bridge pairs).
            sb.Append(CultureInfo.InvariantCulture,
                $"comp. ! videoconvert ! video/x-raw,width={device.Output.Width},height={device.Output.Height},framerate={frameRate} ");
        }

        if (device.Processing?.Instrumentation?.Overlay.Enabled == true)
        {
            // Diagnostic overlay AFTER the blur point, BEFORE the encoder (ADR-0057 (c) — timestamps never
            // blurred). time-mode=reference-timestamp renders a ReferenceTimestampMeta carrying the SHARED
            // producer running-time (ADR-0059): every device pipeline (preview + each RTSP client's shared
            // media) rebases the SAME producer stream, so reconstructed producer-time is IDENTICAL and the
            // burned timestamp matches for a given frame (ADR-0060 Option-A amend). buffer-time would render
            // each pipeline's OWN rebased timeline (zeroed at its own start) and diverge.
            if (includeBridgePairs)
            {
                // The meta MUST be added to a WRITABLE buffer, but the post-compositor frame is non-writable
                // (GstVideoAggregator keeps a ref to its output → refcount > 1) and a pad probe cannot stamp
                // it (gst_buffer_add_meta asserts) nor swap it (gstreamer-sharp PadProbeInfo is by-value). So
                // ProducerTimeStampBridge pumps appsink→CopyRegion(+stamp)→appsrc, producing the writable
                // clone the overlay reads (ADR-0061). Tuning mirrors the blur pair; the appsrc caps are set
                // by the bridge from the upstream sample, so none pinned here.
                var maxBytes = (ulong)device.Output.Width * (ulong)device.Output.Height * 4UL * 4UL;
                sb.Append(CultureInfo.InvariantCulture,
                    $"! appsink name={OverlayMetaSinkName} emit-signals=true sync=false async=false max-buffers=2 ");
                sb.Append(CultureInfo.InvariantCulture,
                    $"appsrc name={OverlayMetaSrcName} is-live=true format=time do-timestamp=false block=true max-bytes={maxBytes} ");
            }
            // reference-timestamp-caps is set in MANAGED code (DeviceMediaBinding) with the same Caps object
            // the bridge stamps — the element defaults to timestamp/x-ntp (no match → zeros) (ADR-0061).
            sb.Append(CultureInfo.InvariantCulture,
                $"! timeoverlay name={OverlayTimeName} valignment=top halignment=left time-mode=reference-timestamp ");
            sb.Append("! clockoverlay name=dev_overlay_clock valignment=bottom halignment=right ");
        }
    }

    /// <summary>
    /// Pinned caps on both face-blur bridge elements: the device canvas (W×H + pinned fps) in BGR —
    /// the OpenCvSharp-native layout (ADR-0035; <c>FaceBlurProcessor</c> wraps the bytes as a
    /// <c>CV_8UC3</c> Mat). Mirrors <see cref="BridgeCaps"/> on the audio side: the appsrc re-advertises
    /// the identical shape downstream so the splice is caps-transparent.
    /// </summary>
    private static string BlurBridgeCaps(VirtualDevice device, string frameRate)
        => string.Create(CultureInfo.InvariantCulture,
            $"video/x-raw,format=BGR,width={device.Output.Width},height={device.Output.Height},framerate={frameRate}");

    private static void AppendVideoCellChains(StringBuilder sb, VirtualDevice device, string frameRate)
    {
        for (var i = 0; i < device.VideoSourceIds.Count; i++)
        {
            // appsrc (fed by the cell source's RawFanout) → queue → videorate (→ device fps) → videoconvert →
            // framerate-only caps → comp.sink_<padIndex>. is-live / format=time / do-timestamp=false make the
            // appsrc carry the buffer's own PTS — the per-device REBASED timeline PTS (ADR-0060: the fan-out
            // subtracts ONE offset shared across all the device's lanes), so cross-cell (and A/V) alignment is
            // preserved while the device timeline starts near 0 (ADR-0043 §Decision 1 + ADR-0060).
            //
            // The cell does NOT pre-scale (no videoscale + no W×H caps): the source's native frame flows
            // straight to the compositor sink pad, which scales it into the pad's box with keep-aspect-ratio.
            // Pre-scaling to an exact W×H upstream of a pad that ALSO carries width/height was the crop bug:
            // the fixed cell capsfilter and the pad's scaler fought over negotiation and the source ended up
            // cropped to the box instead of letterboxed. Desktop/camera native W/H likewise flows in through
            // the fan-out and is scaled by the compositor.
            //
            // appsrc name is keyed by CELL (pad index = quadrant), NOT source id: the same source can feed
            // multiple cells (source reuse), and each compositor sink pad needs its OWN appsrc (one appsrc
            // can't fan a buffer to N pads; duplicate names are a parse error). The host registers EACH cell
            // appsrc with the cell source's single RawFanout, whose N-reader broadcast delivers the same
            // source's frames to every cell (ADR-0043 §Decision 1).
            sb.Append(CultureInfo.InvariantCulture,
                $"appsrc name={CellAppSrcName(i)} is-live=true format=time do-timestamp=false ! queue ! videorate ! videoconvert ! video/x-raw,framerate={frameRate} ! comp.sink_{i} ");
        }
    }

    // ── Audio topology ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Append the audio lane (per-source deinterleave + per-track interleave→processing→encode→payloader).
    /// </summary>
    /// <param name="videoPayBase">Number of video payloaders preceding the audio tracks: 1 when a video
    /// <c>pay0</c> exists (mixed / video-only-with-audio), 0 for an audio-only mount where audio occupies
    /// <c>pay0..payN-1</c> (ADR-0058; ADR-0026 pay numbering). Audio track k → <c>pay&lt;videoPayBase+k&gt;</c>.</param>
    private static void AppendAudioRtsp(StringBuilder sb, SourceConfig cfg, VirtualDevice device, string? audioElement, int videoPayBase)
    {
        if (device.AudioSourceIds.Count == 0)
        {
            return; // Video-only device (ADR-0043 §Decision 3 — AudioSourceIds may be empty).
        }

        AppendAudioDeinterleaveChains(sb, device);

        // Burst gate (ADR-0057 (c)): device-level, track 0 only. IntervalSec=0 with Enabled=true
        // degenerates to off (defensive).
        var burst = device.Processing?.Instrumentation?.Burst;
        var burstActive = burst is { Enabled: true, IntervalSec: > 0 };
        // Voice-anon gate (ADR-0057 (c)): per-track — McAdams processes channels independently, so every
        // ≤4-ch track carries its own bridge pair.
        var voiceAnonActive = device.Processing?.AudioPrivacy?.Enabled == true;

        var plan = PlanAudioTracks(cfg, device);
        foreach (var track in plan)
        {
            AppendInterleaveHead(sb, track);
            if (voiceAnonActive)
            {
                // Voice-anon FIRST, burst second: the burst must mark the ANONYMIZED signal (ADR-0057 (c)
                // audio order). Both pairs sit BEFORE the positioned relabel so the pumps work on the
                // canonical unpositioned PCM.
                AppendVoiceAnonBridgePair(sb, track);
            }
            if (burstActive && track.TrackIndex == 0)
            {
                AppendBurstBridgePair(sb, track);
            }
            // Level meter AFTER voice-anon/burst, BEFORE the encoder feed (ADR-0057 (d)): the levels
            // endpoint must report the PROCESSED signal and work during plain RTSP with no preview open.
            AppendLevelStage(sb, track.TrackIndex);
            AppendEncoderFeed(sb, track, device.Audio.Codec, EffectiveAudioOutputRate(device));
            // Audio track k → pay<videoPayBase + k> (ADR-0058 pay numbering).
            EncoderLaunchBuilder.AppendAudioEncoderAndPayloader(
                sb, device.Audio.Codec, audioElement!, device.Audio.BitrateKbps, payIndex: videoPayBase + track.TrackIndex);
            sb.Append(' ');
            AppendTrackMemberQueues(sb, track);
        }
    }

    /// <summary>
    /// Declare the per-track <c>level</c> meter (ADR-0057 (d)) — a passthrough analysis element inline in
    /// both the RTSP form (before the encoder feed) and the preview form (before the fakesink). Tuning:
    /// <c>interval=50ms</c> posts ~20 readings/s, <c>peak-ttl=300ms</c> holds a hand-clap transient across
    /// at least three snapshots so a 5 Hz UI poll can't miss it, <c>peak-falloff=40dB/s</c> gives a natural
    /// decay.
    /// </summary>
    private static void AppendLevelStage(StringBuilder sb, int trackIndex)
        => sb.Append(CultureInfo.InvariantCulture,
            $"! level name={LevelName(trackIndex)} interval=50000000 peak-ttl=300000000 peak-falloff=40.0 post-messages=true ");

    /// <summary>
    /// The encoder-feeding tail shared by the bridged and un-bridged track paths: positioned relabel
    /// (<see cref="PositionedRelabelStage"/> — encoder wire metadata only) + <c>audioconvert</c> +
    /// <c>audioresample</c> (passthrough when the encoder accepts F32LE/48k directly).
    /// </summary>
    private static void AppendEncoderFeed(StringBuilder sb, AudioTrackPlan track, DeviceAudioCodec codec, int outputRate)
    {
        sb.Append(CultureInfo.InvariantCulture, $"! {PositionedRelabelStage(track.ChannelCount, codec)}audioconvert ! audioresample ");
        // Per-device output sample rate (ADR-0068): the already-present audioresample becomes a real
        // resampler from the constant 48 kHz working rate (ADR-0057 (f)) to the device's chosen rate.
        // Pin it with a caps filter ONLY when it differs from the working rate — at 48000 the resample is
        // a no-op and the cap is omitted so the launch string is byte-identical to the pre-feature one
        // (keeps RTSP recycle-diffing stable for the common case). Opus never reaches a non-48k value:
        // EffectiveAudioOutputRate forces 48000 for it (ADR-0051 — fixed RTP/CMAF clock).
        if (outputRate != AudioPathRates.WorkingRate)
        {
            sb.Append(CultureInfo.InvariantCulture, $"! audio/x-raw,rate={outputRate} ");
        }
    }

    /// <summary>
    /// The device's effective audio ENCODE rate. AAC honours the operator-chosen
    /// <see cref="DeviceAudioSettings.SampleRate"/>; Opus is forced to 48 kHz regardless of the stored
    /// value (<see href="../../../../docs/adr/0051-opus-encoder-output-pinned-48khz.md">ADR-0051</see> — its
    /// RTP clock + CMAF/ISOBMFF timescale are fixed at 48000; a mismatch silently breaks DASH audio). This
    /// is the authoritative override (the UI also locks the field, but trust-operator config edits / legacy
    /// files can carry any value — ADR-0010 — so the launch builder, not validation, enforces it).
    /// </summary>
    private static int EffectiveAudioOutputRate(VirtualDevice device) =>
        device.Audio.Codec == DeviceAudioCodec.Opus ? AudioPathRates.OpusSampleRate : device.Audio.SampleRate;

    /// <summary>
    /// Declare one decoupling <c>queue</c> per track member, statically linked into the interleave's
    /// explicitly-named request pad (<c>il_t&lt;k&gt;.sink_&lt;m&gt;</c> — the parser requests the pad with
    /// that exact name, so slot = plan member index deterministically). <see cref="DeviceMediaBinding"/>
    /// links the dynamic <c>deinterleave</c> src pads into these queues' sink pads on pad-added.
    ///
    /// <para>
    /// <b>WHY a queue per member (preroll-deadlock fix).</b> <c>interleave</c> is a collectpads element:
    /// a sink pad's chain function BLOCKS while that pad's buffer is pending (collection fires only once
    /// EVERY sink pad holds a buffer). <c>deinterleave</c> pushes all of one input buffer's channels
    /// sequentially from ONE thread — so a direct di→il link wedges on the second push to channel 0 while
    /// channel 1's buffer is never delivered: a guaranteed preroll stall for any ≥2-channel source. The
    /// per-member queue gives every interleave sink its own feeding thread (steady-state ~1 buffer/member,
    /// no added latency).
    /// </para>
    /// </summary>
    private static void AppendTrackMemberQueues(StringBuilder sb, AudioTrackPlan track)
    {
        for (var m = 0; m < track.Members.Count; m++)
        {
            sb.Append(CultureInfo.InvariantCulture,
                $"queue name={TrackMemberQueueName(track.TrackIndex, m)} ! {InterleaveName(track.TrackIndex)}.sink_{m} ");
        }
    }

    private static void AppendAudioDeinterleaveChains(StringBuilder sb, VirtualDevice device)
    {
        // One appsrc→audioconvert→deinterleave chain per DISTINCT audio source (add-order preserved).
        // audioconvert BEFORE deinterleave normalizes to a splittable layout (interleave inputs must be
        // mono, ADR-0043 §Decision 3). deinterleave named di_<sourceId> so the host wires its dynamic src
        // pads. Distinct: a duplicate id would declare two elements with the same name (parse error) — one
        // chain per physical source, its channels can still land in multiple tracks via the plan.
        foreach (var sourceId in device.AudioSourceIds.Distinct(StringComparer.Ordinal))
        {
            sb.Append(CultureInfo.InvariantCulture,
                $"appsrc name={MicAppSrcName(sourceId)} is-live=true format=time do-timestamp=false ! audioconvert ! deinterleave name={DeinterleaveName(sourceId)} ");
        }
    }

    private static void AppendInterleaveHead(StringBuilder sb, AudioTrackPlan track)
    {
        // interleave concatenates this track's mono channels in member order. The output channel caps pin
        // the count so the encoder negotiates a fixed shape (no silent downmix). Rate is the constant 48 kHz
        // working rate (ADR-0057 (f)). channel-mask=0x0 leaves the layout unpositioned — concatenated
        // channels have no standard speaker geometry (ADR-0043: concatenation, not surround); opusenc + the
        // AAC encoders accept it. The interleave sink pads are fed by the per-member decoupling queues
        // (AppendTrackMemberQueues); the host wires the deinterleave mono pads into them on pad-added.
        sb.Append(CultureInfo.InvariantCulture,
            $"interleave name={InterleaveName(track.TrackIndex)} ! {TrackChannelCaps(track.ChannelCount)} ");
    }

    /// <summary>Channel-shape caps for a track (no format pin — see <see cref="BridgeCaps"/> for the bridge's pinned form).</summary>
    private static string TrackChannelCaps(int channelCount) => channelCount == 1
        ? string.Create(CultureInfo.InvariantCulture, $"audio/x-raw,channels=1,rate={AudioPathRates.WorkingRate},layout=interleaved")
        : string.Create(CultureInfo.InvariantCulture, $"audio/x-raw,channels={channelCount},rate={AudioPathRates.WorkingRate},layout=interleaved,channel-mask=(bitmask)0x0");

    /// <summary>
    /// Positioned-relabel stage (<c>capssetter</c>) between the track's unpositioned PCM and the
    /// encoder-feeding <c>audioconvert</c>. The concatenated channels are SEMANTICALLY unpositioned
    /// (ADR-0043: concatenation, not surround; track caps carry <c>channel-mask=0x0</c>), but
    /// ffmpeg-backed <c>avenc_aac</c> refuses to initialize without a defined channel layout, and
    /// <c>audioconvert</c> cannot relabel unpositioned→positioned itself (no mapping without an explicit
    /// mix-matrix). <c>capssetter</c> rewrites ONLY the caps field — samples untouched; the mask is the
    /// codec-CANONICAL layout for the count (AAC 4.0 vs Opus quad at 4ch, NOT GStreamer's codec-agnostic
    /// fallback). Mono needs no stage.
    /// </summary>
    /// <param name="channelCount">Channel count for one track (1..<see cref="MaxChannelsPerTrack"/>).</param>
    /// <param name="codec">Device audio codec — selects the canonical mask family (AAC 4.0 vs Opus quad at 4ch).</param>
    /// <returns>Either an empty string (mono) or a <c>capssetter … ! </c> launch fragment (trailing separator included).</returns>
    private static string PositionedRelabelStage(int channelCount, DeviceAudioCodec codec)
    {
        if (channelCount == 1)
        {
            // Mono is unpositioned (mask 0x0) — no relabel needed; ChannelMaskFor returns 0x0 anyway.
            return string.Empty;
        }
        // Codec-CANONICAL mask, not GStreamer's codec-agnostic fallback: at 4ch AAC wants 4.0 surround
        // (0x107 = FL+FR+FC+RC, channel_configuration=4) while Opus wants quad (0x33). A quad mask fed to
        // fdkaacenc produces a non-standard AAC stream (channel_configuration=0 + PCE); the standard 4.0
        // layout plays in VLC and Chrome MSE LL-DASH. ChannelMaskFor throws for counts outside
        // {1,2,3,4,5,6,8}; PlanAudioTracks caps at MaxChannelsPerTrack (4), so raising that fails loudly here.
        var mask = AudioLayoutExtensions.ChannelMaskFor(channelCount, AudioLayoutExtensions.CodecFamilyFor(codec));
        return string.Create(CultureInfo.InvariantCulture,
            $"capssetter caps=\"audio/x-raw,channel-mask=(bitmask)0x{mask:x}\" ! ");
    }

    /// <summary>
    /// Declare the voice-anonymizer bridge pair (ADR-0036, device-anchored per ADR-0057 (c)): a named
    /// <c>appsink</c> off the interleave head and a named <c>appsrc</c> feeding the (track-0 burst /)
    /// encoder tail. NO static link between them — <see cref="DeviceMediaBinding"/> constructs a
    /// <c>VoiceAnonymizerBridge</c> that pumps appsink→DSP→appsrc (fresh buffer, manual monotonic PTS — the
    /// OLA re-frames boundaries, so verbatim PTS copy is impossible; total out == total in). Element tuning
    /// mirrors <see cref="AppendBurstBridgePair"/>.
    /// </summary>
    private static void AppendVoiceAnonBridgePair(StringBuilder sb, AudioTrackPlan track)
    {
        var caps = BridgeCaps(track.ChannelCount);
        sb.Append(CultureInfo.InvariantCulture,
            $"! appsink name={VoiceAnonSinkName(track.TrackIndex)} emit-signals=true sync=false async=false max-buffers=4 caps=\"{caps}\" ");
        sb.Append(CultureInfo.InvariantCulture,
            $"appsrc name={VoiceAnonSrcName(track.TrackIndex)} is-live=true format=time do-timestamp=false block=true caps=\"{caps}\" ");
    }

    /// <summary>
    /// Declare the burst-mix bridge pair: a named <c>appsink</c> terminating the track head and a named
    /// <c>appsrc</c> opening the encode tail. NO static link between them — <see cref="DeviceMediaBinding"/>
    /// constructs a <see cref="BurstMixBridge"/> that pumps appsink→sum→appsrc (ADR-0056: fresh buffer,
    /// verbatim PTS, 1-in-1-out; device-anchored per ADR-0057 (c)).
    /// </summary>
    private static void AppendBurstBridgePair(StringBuilder sb, AudioTrackPlan track)
    {
        var caps = BridgeCaps(track.ChannelCount);
        // Read side. emit-signals so the pump gets new-sample; sync=false (live consumer); async=false so
        // the appsink does not gate preroll; bounded max-buffers WITHOUT drop so a slow pump back-pressures
        // rather than losing audio (recording can't tolerate gaps).
        sb.Append(CultureInfo.InvariantCulture,
            $"! appsink name={BurstSinkName(track.TrackIndex)} emit-signals=true sync=false async=false max-buffers=4 caps=\"{caps}\" ");
        // Write side: re-emits byte-identical caps; PTS copied verbatim so the appsrc must not re-stamp
        // (do-timestamp=false). block=true bounds memory; the NULL-transition deadlock a blocking push can
        // cause is broken by quiescing the bridges (per-element appsrc flush) BEFORE the pipeline NULLs —
        // see the blur appsrc rationale in AppendVideoProcessing (incl. why leaky-type was rejected). The
        // caller appends the encoder feed after this appsrc.
        sb.Append(CultureInfo.InvariantCulture,
            $"appsrc name={BurstSrcName(track.TrackIndex)} is-live=true format=time do-timestamp=false block=true caps=\"{caps}\" ");
    }

    /// <summary>
    /// Pinned caps on both bridge elements. F32LE is the canonical producer working format (ADR-0053) and
    /// the format <see cref="BurstMixBridge"/> sums in; pinning it on the appsink makes the preceding
    /// <c>audioconvert</c> deliver it deterministically. channel-mask mirrors <see cref="TrackChannelCaps"/>.
    /// </summary>
    private static string BridgeCaps(int channelCount) => channelCount == 1
        ? string.Create(CultureInfo.InvariantCulture, $"audio/x-raw,format=F32LE,channels=1,rate={AudioPathRates.WorkingRate},layout=interleaved")
        : string.Create(CultureInfo.InvariantCulture, $"audio/x-raw,format=F32LE,channels={channelCount},rate={AudioPathRates.WorkingRate},layout=interleaved,channel-mask=(bitmask)0x0");

    /// <summary>
    /// Plan the device's audio tracks: flatten every audio source's channels into one ordered list
    /// (add-order across <see cref="VirtualDevice.AudioSourceIds"/>, channel-order within a source), then
    /// GREEDILY chunk into ≤4-channel tracks (full 4s first, remainder last: 8→4+4, 6→4+2 — ADR-0043
    /// §Decision 3). The single source of truth for both the launch string (track count + sizes) and the
    /// host's dynamic-pad wiring. Channel counts resolve against the split audio pool (ADR-0057 (a)).
    /// </summary>
    /// <exception cref="ArgumentException">An id does not resolve in <see cref="SourceConfig.AudioSources"/>
    /// or the resolved source carries no channel count (callers gate on
    /// <see cref="SourceConfigRunnability.CheckDeviceRunnability"/> first; defensive — fail loud rather than
    /// silently dropping a track).</exception>
    internal static IReadOnlyList<AudioTrackPlan> PlanAudioTracks(SourceConfig cfg, VirtualDevice device)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(device);

        // Flatten: for each audio source in add-order, append one AudioChannelRef per channel it carries.
        var flat = new List<AudioChannelRef>();
        foreach (var audioId in device.AudioSourceIds)
        {
            // FirstOrDefault (not Single): ids are not validated for uniqueness at save (ADR-0010);
            // a duplicate id resolves to the first declared, deterministically (matches runnability).
            var source = cfg.AudioSources.FirstOrDefault(s => s.Id == audioId)
                ?? throw new ArgumentException(
                    $"Device '{device.Name}' references audio source '{audioId}' which does not resolve in the audio pool.",
                    nameof(device));
            var channels = source.Kind == AudioSourceKind.TestAudio
                ? source.TestAudio?.ChannelCount ?? 0
                : source.AudioFormat?.ChannelCount ?? 0;
            if (channels < 1)
            {
                throw new ArgumentException(
                    $"Device '{device.Name}' audio source '{audioId}' ({source.Kind}) has no usable channel count — runnability should have gated this.",
                    nameof(device));
            }
            for (var c = 0; c < channels; c++)
            {
                flat.Add(new AudioChannelRef(audioId, c));
            }
        }

        // Greedy ≤4 chunking: split sequentially into groups of 4; the final group carries the remainder
        // (1..4). Each group becomes one interleave track.
        var plans = new List<AudioTrackPlan>();
        for (var i = 0; i < flat.Count; i += MaxChannelsPerTrack)
        {
            var members = flat.GetRange(i, Math.Min(MaxChannelsPerTrack, flat.Count - i));
            plans.Add(new AudioTrackPlan(plans.Count, members.Count, members));
        }
        return plans;
    }

    // ── Encoder element resolution (ADR-0057 (f): element-per-codec, settings per-device) ──────────

    /// <summary>
    /// Resolve the node-global GStreamer element implementing the device's VIDEO codec
    /// (<c>encoder.h264.element</c> / <c>encoder.av1.element</c>). Empty = the operator has not selected an
    /// implementation → <see cref="EncoderUnavailableException"/> (mapped to <c>encoder_unavailable</c> at
    /// the mount soft-fail; CLAUDE.md §Fail fast — never silent substitution).
    /// </summary>
    private static string ResolveVideoEncoderElement(SourceConfig cfg, VirtualDevice device)
    {
        // Codec→(token,element) from the shared EncoderConfig helper — same map the runnability gate
        // uses, so the gate and the launch can never disagree on which element a codec selects.
        var (token, element) = cfg.Encoder.ResolveVideo(device.Video.Codec);
        return string.IsNullOrEmpty(element)
            ? throw new EncoderUnavailableException($"encoder.{token}.element",
                $"no element selected for device '{device.Name}' video codec '{token}' — pick one in the codec map.")
            : element;
    }

    /// <summary>Audio analogue of <see cref="ResolveVideoEncoderElement"/> (<c>encoder.opus.element</c> / <c>encoder.aac.element</c>).</summary>
    private static string ResolveAudioEncoderElement(SourceConfig cfg, VirtualDevice device)
    {
        var (token, element) = cfg.Encoder.ResolveAudio(device.Audio.Codec);
        return string.IsNullOrEmpty(element)
            ? throw new EncoderUnavailableException($"encoder.{token}.element",
                $"no element selected for device '{device.Name}' audio codec '{token}' — pick one in the codec map.")
            : element;
    }

    // ── Layout geometry ───────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Quadrant→(xpos,ypos,width,height) geometry for a layout at canvas <paramref name="w"/>×<paramref name="h"/>
    /// (ADR-0043 §Decision 2). 1-up = one full cell; 2-up = two side-by-side half-width cells; 2x2 = a 2×2
    /// grid of quarter cells. The layout is COMPUTED from the video source count (ADR-0057 (e)) and quadrant
    /// = index in <see cref="VirtualDevice.VideoSourceIds"/>; with 3 sources the fourth quadrant stays
    /// <c>background=black</c>.
    /// </summary>
    internal static Func<int, (int x, int y, int w, int h)> LayoutGeometry(ViewLayout layout, int w, int h)
    {
        var halfW = w / 2;
        var halfH = h / 2;
        return layout switch
        {
            // 1-up: the single cell fills the whole canvas (only quadrant 0 valid).
            ViewLayout.OneUp => _ => (0, 0, w, h),
            // 2-up: two half-width, full-height cells. Quadrant 0 = left, 1 = right.
            ViewLayout.TwoUp => q => q == 0 ? (0, 0, halfW, h) : (halfW, 0, halfW, h),
            // 2x2: quarter cells. 0=TL, 1=TR, 2=BL, 3=BR.
            _ => q => q switch
            {
                0 => (0, 0, halfW, halfH),
                1 => (halfW, 0, halfW, halfH),
                2 => (0, halfH, halfW, halfH),
                _ => (halfW, halfH, halfW, halfH),
            },
        };
    }

    // ── Element naming (stable, host-resolvable) ─────────────────────────────────────────────────

    /// <summary>Cell appsrc element name, keyed by <paramref name="padIndex"/> (= compositor sink-pad index = quadrant
    /// = index in <see cref="VirtualDevice.VideoSourceIds"/>) — NOT by source id, because one source may feed multiple
    /// cells (each needs its own appsrc). The host maps the pad index back to the cell's source id to register with
    /// that source's <see cref="RawFanout"/>.</summary>
    internal static string CellAppSrcName(int padIndex) => $"cell_{padIndex}";

    /// <summary>Audio-source appsrc element name — the host finds it by name to register with the source's <see cref="RawFanout"/>.</summary>
    internal static string MicAppSrcName(string sourceId) => $"mic_{sourceId}";

    /// <summary>Deinterleave element name for an audio source — the host subscribes to its dynamic pad-added to wire mono pads into interleaves.</summary>
    internal static string DeinterleaveName(string sourceId) => $"di_{sourceId}";

    /// <summary>Interleave element name for an audio track — its <c>sink_&lt;m&gt;</c> request pads are linked statically from the per-member queues (<see cref="TrackMemberQueueName"/>).</summary>
    internal static string InterleaveName(int trackIndex) => $"il_t{trackIndex}";

    /// <summary>Per-member decoupling queue name (track <paramref name="trackIndex"/>, member slot <paramref name="slot"/>) —
    /// the host links the matching deinterleave <c>src_&lt;ch&gt;</c> pad into this queue's static sink on pad-added.
    /// See <see cref="AppendTrackMemberQueues"/> for WHY the queue exists (collectpads preroll deadlock).</summary>
    internal static string TrackMemberQueueName(int trackIndex, int slot) => $"ilq_t{trackIndex}_s{slot}";

    /// <summary>Burst-bridge read-side appsink name in track <paramref name="trackIndex"/> — the host attaches the <see cref="BurstMixBridge"/> pump to it (W10.9 element-pair naming; burst lives in track 0 only per ADR-0057 (c)).</summary>
    internal static string BurstSinkName(int trackIndex) => $"dev_burst_sink_t{trackIndex}";

    /// <summary>Burst-bridge write-side appsrc name in track <paramref name="trackIndex"/> — the pump pushes summed buffers into it.</summary>
    internal static string BurstSrcName(int trackIndex) => $"dev_burst_src_t{trackIndex}";

    /// <summary>Voice-anon bridge read-side appsink name in track <paramref name="trackIndex"/> — the host attaches a <c>VoiceAnonymizerBridge</c> pump to it (one per track, ADR-0057 (c)).</summary>
    internal static string VoiceAnonSinkName(int trackIndex) => $"dev_va_sink_t{trackIndex}";

    /// <summary>Voice-anon bridge write-side appsrc name in track <paramref name="trackIndex"/> — the pump pushes anonymized buffers into it.</summary>
    internal static string VoiceAnonSrcName(int trackIndex) => $"dev_va_src_t{trackIndex}";

    /// <summary>Per-track <c>level</c> element name (ADR-0057 (d)) — <see cref="DeviceLevelTap"/> matches
    /// bus messages by this prefix + ordinal to publish into <see cref="DeviceLevelsSnapshotStore"/>.</summary>
    internal static string LevelName(int trackIndex) => $"dev_level_t{trackIndex}";

    /// <summary>Prefix of <see cref="LevelName"/> — the bus-message src filter <see cref="DeviceLevelTap"/> applies.</summary>
    internal const string LevelNamePrefix = "dev_level_t";

    /// <summary>JPEG appsink name in the <see cref="BuildForPreview"/> form — <see cref="DevicePreviewHost"/> pulls MJPEG frames from it.</summary>
    internal const string PreviewSinkName = "dev_preview_sink";

    /// <summary>Face-blur bridge read-side appsink name (one per device — blur runs once on the composited canvas, ADR-0057 (c)) — the host attaches a <c>FaceBlurBridge</c> pump to it.</summary>
    internal const string BlurSinkName = "dev_blur_sink";

    /// <summary>Face-blur bridge write-side appsrc name — the pump pushes blurred frames into it.</summary>
    internal const string BlurSrcName = "dev_blur_src";

    /// <summary>Diagnostic <c>timeoverlay</c> name (<c>time-mode=reference-timestamp</c>) — <see cref="DeviceMediaBinding"/>
    /// stamps each composited frame with a producer-running-time <c>ReferenceTimestampMeta</c> this overlay renders, so
    /// preview and every RTSP client of the device burn an IDENTICAL timeline (ADR-0060 Option-A amend).</summary>
    internal const string OverlayTimeName = "dev_overlay_time";

    /// <summary>Read-side <c>appsink</c> of the producer-time meta-stamp pair (<see cref="ProducerTimeStampBridge"/>),
    /// declared immediately UPSTREAM of <see cref="OverlayTimeName"/> when the overlay is enabled — the bridge
    /// produces the writable buffer the post-compositor frame cannot be (ADR-0061).</summary>
    internal const string OverlayMetaSinkName = "dev_overlay_meta_sink";

    /// <summary>Write-side <c>appsrc</c> of the producer-time meta-stamp pair — feeds <see cref="OverlayTimeName"/>.</summary>
    internal const string OverlayMetaSrcName = "dev_overlay_meta_src";

    /// <summary>
    /// Reference-timestamp caps string shared by the <c>timeoverlay reference-timestamp-caps</c> property and
    /// the <c>ReferenceTimestampMeta</c> <see cref="DeviceMediaBinding"/> stamps. timeoverlay only renders a
    /// reference meta whose caps are a subset of its <c>reference-timestamp-caps</c> (DEFAULTS to
    /// <c>timestamp/x-ntp</c>) — so both sides MUST name this exact caps or the overlay renders zeros (ADR-0061).
    /// </summary>
    internal const string ProducerTimeReferenceCaps = "timestamp/x-rizocast-producer-running-time";
}
