using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Gst;
using Gst.App;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Source;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// Maps operator-chosen device IDs (driver-prefixed structured strings from the hardware-detection
/// catalog — see <c>GstDeviceEnumerator</c>) onto concrete GStreamer source elements + caps filters.
///
/// <para>
/// <b>Naming discipline.</b> Element names follow the canonical GStreamer 1.29+ catalog
/// (<c>mfvideosrc</c>, <c>wasapi2src</c>, <c>decklinkvideosrc</c>/<c>decklinkaudiosrc</c>). Hard-coded
/// vendor names are forbidden; the only string keys accepted are driver prefixes documented in
/// <see href="../../../docs/contracts.md">contracts.md</see>.
/// </para>
///
/// <para>
/// <b>Device targeting.</b> Two-step lookup: prefer discoveryFields from the catalog (e.g.
/// <c>device.path</c> for mediafoundation) when available, fall back to the trailing numeric index from
/// the device ID. Audio providers without an integer index leave the property unset → OS-default device.
/// </para>
/// </summary>
internal sealed class CaptureSourceFactory
{
    /// <summary>Event ID range owned by media plane (5xxx). 5100–5199 reserved for capture-source decisions.</summary>
    private static readonly EventId VideoSourceChosenEvent = new(5101, "Video-source-chosen");
    private static readonly EventId AudioSourceChosenEvent = new(5102, "Audio-source-chosen");

    /// <summary>
    /// Per-channel routing-tone frequencies emitted by the <c>test-audio</c> pool-kind appsrc
    /// (ADR-0057 (b)), indexed by source-channel modulo array length. Chosen as odd multiples of 100 Hz
    /// (no integer-ratio pairs → FFT peak detection can't confuse channels via codec harmonic
    /// distortion), ≥ 200 Hz apart (each tone in a distinct FFT bin with guard band), and ≤ 2 kHz (below
    /// the codec band-limit). Up to 8 channels; more wrap modulo length, losing per-channel uniqueness
    /// above index 7.
    /// </summary>
    private static readonly double[] RoutingToneFrequencies = { 300, 500, 700, 900, 1100, 1300, 1500, 1700 };

    /// <summary>
    /// Routing-tone amplitude (linear, 1.0 = full-scale). -10 dBFS — leaves headroom for the device-level
    /// <see cref="BurstMixBridge"/> sum (0.3 routing + 0.7 burst = 1.0 peak, ADR-0056) when a device's
    /// burst fires over a test-audio track (burst is device-level only, ADR-0057 (c)).
    /// </summary>
    private const double RoutingToneAmplitude = 0.3;

    /// <summary>AppSrc chunk granularity for the test-audio synth. 20 ms keeps the push rate at ≈50 Hz (low overhead) while bounding latency through downstream queues.</summary>
    private const int TestAudioChunkMs = 20;

    private readonly ILogger<CaptureSourceFactory> _logger;

    // ADR-0070: the device id now carries the stable hardware handle, so resolution is self-contained
    // (no ICaptureCatalogReader dependency — a source binds to its hardware independent of detection order).
    public CaptureSourceFactory(ILogger<CaptureSourceFactory> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Build the configured video capture source. Returns the element pre-named
    /// <c>video_src</c> and the matching caps filter; the caller is responsible for adding
    /// both into the pipeline graph.
    /// </summary>
    /// <param name="cfg">Video pool source from operator config (<see cref="VideoPoolSource"/>, ADR-0042/0057).</param>
    /// <exception cref="InvalidOperationException">
    /// The device ID prefix is not a recognised driver string — surfaces as a preflight failure on
    /// <c>POST /api/runtime/start</c> rather than a silent default to the wrong source (§Fail fast).
    /// </exception>
    public CaptureSource CreateVideo(VideoPoolSource cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);

        if (cfg.Kind == VideoSourceKind.TestVideo)
        {
            // Test-video pool kind (ADR-0057 (b)): a CLEAN videotestsrc pinned to the per-source
            // profile. No overlay/burst — diagnostics are device-level instrumentation now
            // (ADR-0057 (c)). Runnability guarantees a non-null profile; throw defensively otherwise.
            return BuildTestVideoSource(cfg.TestVideo
                ?? throw new InvalidOperationException("test-video source has no profile (TestVideo is null) — runnability gate should refuse null."));
        }

        // IP-camera DECODE mode (ADR-0038/0039): the camera's encoded RTSP is decoded to raw here and
        // fed the standard producer head like local capture, so preview / face-blur / overlay / re-encode
        // all work. Dispatched BEFORE the cfg.VideoFormat null-guard because decode needs no source
        // VideoFormat — like desktop, the camera-native decoded shape flows through unconstrained and
        // per-device composition does the resizing. PASSTHROUGH mode never reaches this factory (it
        // re-payloads the encoded stream straight onto a mount in RtspServerHost).
        if (cfg.Kind == VideoSourceKind.IpCamera && cfg.IpCamera?.Mode == IpCameraMode.Decode)
        {
            return BuildIpCameraDecodeSource(cfg.IpCamera!);
        }

        if (cfg.Kind == VideoSourceKind.Desktop)
        {
            // Desktop screen capture (ADR-0040), at the monitor's NATIVE resolution — operator configures
            // only the frame rate. The producer pins framerate-ONLY caps (no width/height) so the native
            // size flows through unconstrained; this avoids a Source/Monitor DeviceMonitor enumeration on
            // the GLib loop thread (producer-open is awaited synchronously there, and enumerating stalls
            // the loop → ADR-0028 leak). RTSP consumer pins framerate-only too; only preview resolves the
            // native size, off-thread.
            var dcfg = cfg.Desktop ?? throw new InvalidOperationException(
                "VideoSourceKind.Desktop requires the source desktop block (monitor index) — runnability gate should refuse null.");
            return BuildDesktopSource(dcfg);
        }

        // VideoFormat null = "not yet configured". Reaching real-mode CreateVideo with null is an
        // upstream runnability-gate bug — fail loudly rather than a downstream caps-build NRE.
        if (cfg.VideoFormat is null)
        {
            throw new InvalidOperationException("VideoPoolSource.VideoFormat is null. The capture pipeline cannot be built until the format is selected (either by the operator via /admin or by the auto-seeder after hardware detection).");
        }

        // ?? guards the nullable DeviceId so the resolver sees an empty string on a bypassed gate.
        var (elementName, propertyKey, propertyValue) = ResolveVideoElement(cfg.DeviceId ?? string.Empty);
        var element = ElementFactory.Make(elementName, "video_src")
            ?? throw new InvalidOperationException(
                $"Failed to create '{elementName}'. Ensure the matching GStreamer plugin is loaded (check publish-source.ps1 whitelist).");

        // Apply the chosen property targeting. propertyKey is null for elements that
        // accept default-device only (audio path) or when no discovery hint was usable.
        ApplyDeviceProperty(element, propertyKey, propertyValue);

        _logger.Log(LogLevel.Information, VideoSourceChosenEvent,
            Props(("element", elementName), ("deviceId", cfg.DeviceId), ("propertyKey", propertyKey ?? "<default>")),
            exception: null,
            (s, _) => $"Video source: {s[0].Value} · deviceId={s[1].Value} · prop={s[2].Value}");

        return new CaptureSource(element, BuildVideoCaps(cfg.VideoFormat));
    }

    /// <summary>
    /// Counterpart to <see cref="CreateVideo"/> for the audio capture pin
    /// (<see cref="AudioPoolSource"/>, ADR-0042/0057). The <see cref="AudioSourceKind.TestAudio"/>
    /// kind synthesises a clean per-channel routing-tone pattern (see
    /// <see cref="RoutingToneFrequencies"/>) sized by the per-source channel count (ADR-0057 (b)).
    /// </summary>
    /// <param name="cfg">Audio pool source (device + native <see cref="AudioFormat"/>, or a test-audio profile).</param>
    /// <param name="workingSampleRate">
    /// The pipeline's working sample rate (<see cref="Encoding.AudioPathRates.WorkingRate"/>, constant
    /// 48 kHz per ADR-0057 (f)): the producer resamples native capture to this rate and publishes it
    /// on the inter-channel (ADR-0053). Captured device PCM is taken untouched and bridged by the
    /// producer's <c>audioresample</c>; only this rate appears in the canonical caps.
    /// </param>
    public CaptureSource CreateAudio(AudioPoolSource cfg, int workingSampleRate)
    {
        ArgumentNullException.ThrowIfNull(cfg);

        if (cfg.Kind == AudioSourceKind.TestAudio)
        {
            // Test-audio pool kind (ADR-0057 (b)): routing-tone synth sized by the per-source channel
            // count, WITHOUT burst (burst is device-level BurstMixBridge only, ADR-0057 (c)).
            // Runnability guarantees a non-null profile; throw defensively otherwise.
            var testAudio = cfg.TestAudio
                ?? throw new InvalidOperationException("test-audio source has no profile (TestAudio is null) — runnability gate should refuse null.");
            return BuildTestAudioSource(testAudio, workingSampleRate);
        }

        // Mic: capture format required (runnability gate guarantees it when the source is runnable).
        if (cfg.AudioFormat is null)
        {
            throw new InvalidOperationException("AudioPoolSource.AudioFormat is null. Same rationale as the video-side check in CreateVideo.");
        }

        var (elementName, propertyKey, propertyValue) = ResolveAudioElement(cfg.DeviceId ?? string.Empty);
        var element = ElementFactory.Make(elementName, "audio_src")
            ?? throw new InvalidOperationException(
                $"Failed to create '{elementName}'. Ensure the matching GStreamer plugin is loaded (check publish-source.ps1 whitelist).");

        ApplyDeviceProperty(element, propertyKey, propertyValue);

        // wasapi2src is opened with NO buffering properties. low-latency=true IS the metallic fix: on a
        // high-latency device (e.g. a Bluetooth HFP headset) it shaves the WASAPI buffer to the minimum
        // period and provokes capture underruns → the metallic artifact; removing it cures that. The few
        // ms saved are negligible against the LL-DASH 2–4 s target (ADR-0053 §device-open parity).

        // propertyValue is logged so the resolved endpoint is verifiable — confirms the default device
        // targets the concrete device.actual-id behind the sentinel for reopen-stall safety (see
        // ResolveWasapi2Device).
        _logger.Log(LogLevel.Information, AudioSourceChosenEvent,
            Props(("element", elementName), ("deviceId", cfg.DeviceId), ("propertyKey", propertyKey ?? "<default>"), ("propertyValue", propertyValue?.ToString() ?? "<default>")),
            exception: null,
            (s, _) => $"Audio source: {s[0].Value} · deviceId={s[1].Value} · prop={s[2].Value}={s[3].Value}");

        return new CaptureSource(element, BuildCanonicalAudioCaps(cfg.AudioFormat.ChannelCount, workingSampleRate));
    }

    /// <summary>
    /// Construct the <c>test-video</c> pool-kind source (ADR-0057 (b)): a bare <c>videotestsrc</c>
    /// emitting a CLEAN SMPTE pattern, pinned downstream to the per-source <see cref="TestVideoConfig.Video"/>
    /// profile by the producer's <c>video_caps</c> capsfilter — like every other source kind. No overlay
    /// or burst markers: per ADR-0057 (b)/(c) all diagnostics are device-level instrumentation at the
    /// composition output.
    ///
    /// <para>
    /// <b><c>is-live=true</c> is load-bearing.</b> videotestsrc defaults to <c>is-live=false</c>
    /// (as-fast-as-possible, non-live timestamps); the producer's inter consumers and the Receiver's
    /// startup PTS rebase depend on live running-time-anchored timestamps, the contract every hardware
    /// source satisfies natively.
    /// </para>
    /// </summary>
    /// <param name="cfg">Per-source synthetic profile — its <see cref="TestVideoConfig.Video"/> shape (W/H/fps/pixel-format, NV12 in the <see cref="TestSourceDefaults"/> seed) becomes the producer caps.</param>
    private CaptureSource BuildTestVideoSource(TestVideoConfig cfg)
    {
        var element = ElementFactory.Make("videotestsrc", "video_src")
            ?? throw new InvalidOperationException(
                "Failed to create 'videotestsrc' — gst-plugins-base missing from the bundle whitelist (publish-source.ps1)?");
        // Live timestamps — see the method header. Without this the synthetic source free-runs
        // ahead of the pipeline clock and downstream rebase/alignment breaks.
        element.Prop("is-live", true);
        // SMPTE color bars (the element default, set explicitly for log/DOT readability). Liveness is
        // verified via the device-level timeoverlay (ADR-0057 (c)), so no motion landmarks needed.
        element.PropString("pattern", "smpte");

        _logger.Log(LogLevel.Information, VideoSourceChosenEvent,
            Props(
                ("element", "videotestsrc"),
                ("kind", "test-video"),
                ("width", cfg.Video.Width),
                ("height", cfg.Video.Height),
                ("frameRate", cfg.Video.FrameRate),
                ("pixelFormat", cfg.Video.PixelFormat)),
            exception: null,
            (s, _) => $"Video source: {s[0].Value} (kind=test-video, clean SMPTE pattern, {s[2].Value}x{s[3].Value}@{s[4].Value} {s[5].Value})");

        return new CaptureSource(element, BuildVideoCaps(cfg.Video));
    }

    /// <summary>
    /// Construct the desktop / screen-capture video source
    /// (<see href="../../../docs/adr/0040-windows-screen-capture-element-and-addressing.md">ADR-0040</see>): a
    /// <c>d3d11screencapturesrc → … → videorate</c> <see cref="Bin"/> named <c>video_src</c> with a single
    /// ghost src pad, so the producer treats it as an ordinary source and links <c>video_src → video_caps</c>.
    ///
    /// <para>
    /// <b>System-memory normalisation (load-bearing).</b> <c>d3d11screencapturesrc</c> emits either
    /// D3D11Memory (GPU texture) or system-memory BGRA, but the producer head (MJPEG preview, the face-blur
    /// bridge (ADR-0035), the inter<c>videosink</c>) can only <c>gst_buffer_map</c> system-memory <c>video/x-raw</c>.
    /// An EXPLICIT <c>d3d11download</c> (GPU→CPU) does that — explicit because a manually-built bin links
    /// elements directly and GStreamer does NOT auto-plug it; without it the source can't negotiate with
    /// <c>videoconvert</c> and the pipeline dies <c>not-negotiated (-4)</c> at PLAYING. <c>d3d11download</c>
    /// ships in the same <c>gstd3d11.dll</c>.
    /// </para>
    ///
    /// <para>
    /// <b>No in-bin caps pinning.</b> Shape/rate are fixated DOWNSTREAM by the producer's <c>video_caps</c>
    /// capsfilter like every other source kind; pinning inside the bin would double-negotiate and could
    /// reject native BGRA. The desktop element cannot be told an output size (only <c>crop-*</c>), so the
    /// in-bin <c>videoscale</c>/<c>videorate</c> are load-bearing.
    /// </para>
    ///
    /// <para>
    /// <b>Fail-fast on missing plugin.</b> If <c>d3d11screencapturesrc</c> is absent the parse-launch
    /// returns null and we throw — the <c>desktop_capture_unavailable</c> surface (§Fail fast).
    /// </para>
    /// </summary>
    /// <param name="dcfg">Desktop addressing: monitor index + frame rate + cursor visibility (whole monitor, native resolution).</param>
    private CaptureSource BuildDesktopSource(DesktopCaptureConfig dcfg)
    {
        // d3d11download (GPU→CPU) + videoconvert sit in the bin so system-memory normalisation is part of
        // the source contract (see method header). ghost_unlinked_pads:true exposes videorate's src as the
        // bin's single ghost src pad; no caps in the fragment (video_caps fixates shape). videorate enforces
        // the operator frame rate against the monitor's variable refresh; videoscale is passthrough at
        // native resolution. We do NOT pin width/height or resolve the native size here: this runs on the
        // GLib main-loop thread (producer-open awaited synchronously), and a DeviceMonitor enumeration there
        // stalls the loop → ADR-0028 deferred-unref leak. Native resolution flows through; the RTSP consumer
        // pins framerate-only too, and preview resolves the native size off-thread.
        var bin = Parse.BinFromDescription("d3d11screencapturesrc name=desktop_src ! d3d11download ! videoconvert ! videoscale ! videorate", ghost_unlinked_pads: true)
            ?? throw new InvalidOperationException(
                "Desktop capture: Parse.BinFromDescription returned null. Likely cause: 'd3d11screencapturesrc'/'d3d11download' element absent — check gstd3d11.dll in the bundle whitelist (publish-source.ps1). This is the desktop_capture_unavailable fail-fast surface (error code wired in wave D1).");
        bin.SetName("video_src");

        var src = bin.GetByName("desktop_src")
            ?? throw new InvalidOperationException("Desktop capture: 'desktop_src' element not found in the parsed bin — d3d11screencapturesrc factory name changed?");

        // monitor-index selects the DXGI output. -1 = primary monitor; a concrete index picks a specific one.
        src.Prop("monitor-index", dcfg.MonitorIndex);
        // show-cursor composites the OS cursor into the frames (operator choice, default false).
        src.Prop("show-cursor", dcfg.ShowCursor);
        // Whole monitor is always captured; crop-* left at element defaults.

        _logger.Log(LogLevel.Information, VideoSourceChosenEvent,
            Props(
                ("element", "d3d11screencapturesrc"),
                ("sourceType", "desktop"),
                ("monitorIndex", dcfg.MonitorIndex),
                ("showCursor", dcfg.ShowCursor)),
            exception: null,
            (s, _) => $"Video source: {s[0].Value} (desktop monitorIndex={s[2].Value}, showCursor={s[3].Value})");

        // Framerate-ONLY caps: native width/height flow through (videoscale passthrough), so the producer
        // never needs the monitor's resolution at build time (no DeviceMonitor enumeration on the loop
        // thread). videorate caps the rate to the operator's choice.
        var caps = Caps.FromString(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"video/x-raw,framerate={dcfg.FrameRate}/1"));
        return new CaptureSource(bin, caps);
    }

    /// <summary>
    /// Construct the IP-camera <b>decode-mode</b> video source: an <c>rtspsrc</c> whose decoded
    /// raw frames feed the standard producer head, enabling preview / face-blur / overlay /
    /// re-encode exactly like a local capture device (Phase 8,
    /// <see href="../../../docs/adr/0038-generalized-video-sourcetype-taxonomy.md">ADR-0038</see> /
    /// <see href="../../../docs/adr/0039-ip-camera-ingest-dual-mode.md">ADR-0039</see>). The
    /// returned <see cref="Bin"/> is named <c>video_src</c> and exposes a single ghost src pad so
    /// the producer (<see cref="CapturePipelineHost"/>) treats it as an ordinary source element —
    /// it links <c>video_src → videoconvert → video_caps</c> unchanged.
    ///
    /// <para>
    /// <b>Unlinked-ghost-then-SetTarget timing (load-bearing).</b> <c>rtspsrc</c> exposes src pads only
    /// AFTER an async DESCRIBE/SETUP round-trip, so when the producer synchronously <c>Link</c>s
    /// <c>video_src</c> during assembly no real pad exists yet. So an UNLINKED <see cref="GhostPad"/> is
    /// added IMMEDIATELY, letting that synchronous <c>Link</c> succeed; data flows later when
    /// <c>pad-added</c> fires and <see cref="LinkIpCameraVideoPad"/> builds the decode chain and
    /// <c>ghost.SetTarget(...)</c>s onto the decoder tail. Creating the ghost only in <c>pad-added</c>
    /// would fail the earlier <c>Link</c> and abort the open.
    /// </para>
    ///
    /// <para>
    /// <b>Unsupported-codec fault signalling.</b> For a codec outside the allow-list (H264/AV1),
    /// <see cref="LinkIpCameraVideoPad"/> does NOT call <c>SetTarget</c> — the ghost stays untargeted, no
    /// buffers flow, and the producer's first-buffer probe times out → <c>OpenAsync</c> throws → mapped to
    /// <c>ip_camera_codec_unsupported</c>. There's no in-band fault channel back into the synchronous
    /// assembly path (the pad arrives on the GLib thread long after <c>CreateVideo</c> returned), so the
    /// first-buffer-timeout IS the fault channel by design.
    /// </para>
    /// </summary>
    /// <param name="ip">Camera addressing (URL + optional credentials + transport). Credentials are redacted in all logs.</param>
    private CaptureSource BuildIpCameraDecodeSource(IpCameraConfig ip)
    {
        // Bin owns the rtspsrc (and, later, the per-codec decode chain pad-added adds into it). The
        // producer drives the pipeline to NULL on close, so no explicit teardown hook is needed.
        // Named "video_src" like every other video source the producer consumes.
        var bin = new Bin("video_src");

        var src = ElementFactory.Make("rtspsrc", "ipcam_rtspsrc")
            ?? throw new InvalidOperationException("Failed to create 'rtspsrc' — gstrtsp.dll missing from the bundle whitelist?");

        // protocols via PropString matches gst-launch and avoids boxing a flags GValue with the wrong GType.
        src.Prop("location", ip.Url);
        // protocols=tcp keeps RTP interleaved over the RTSP TCP socket (Tcp-only, ADR-0019).
        // latency=200 ms bounds the live jitterbuffer for the decode path.
        src.PropString("protocols", "tcp");
        src.Prop("latency", (uint)200);
        // user-id/user-pw ONLY when present (absence = anonymous DESCRIBE/PLAY). Never log Password.
        if (!string.IsNullOrEmpty(ip.Username)) src.Prop("user-id", ip.Username);
        if (!string.IsNullOrEmpty(ip.Password)) src.Prop("user-pw", ip.Password!);

        bin.Add(src);

        // Create the UNLINKED ghost src pad and add it NOW (before any rtspsrc pad exists) so the
        // producer's synchronous Link succeeds — see the method header. SetTarget happens later in pad-added.
        var ghost = new GhostPad("src", PadDirection.Src);
        bin.AddPad(ghost);

        // pad-added fires on the GLib streaming thread once rtspsrc negotiates each SDP media. The delegate
        // is rooted by the bin's lifetime (the producer holds the bin for the session; the closure captures
        // bin + ghost), so it stays reachable for as long as native may invoke it.
        src.PadAdded += (_, a) => LinkIpCameraVideoPad(bin, ghost, a.NewPad);

        // Redacted URL for the log — NEVER the raw URL (may inline credentials) and NEVER the Password.
        var redactedUrl = RedactCameraUrl(ip.Url, ip.Username);
        _logger.Log(LogLevel.Information, VideoSourceChosenEvent,
            Props(
                ("element", "rtspsrc→decode"),
                ("sourceType", "ipcamera"),
                ("mode", "decode"),
                ("url", redactedUrl),
                ("transport", "tcp")),
            exception: null,
            (s, _) => $"Video source: {s[0].Value} (ipcamera mode=decode, url={s[3].Value}, transport=tcp) — decode chain bound on pad-added");

        // Permissive raw caps: the camera-native decoded shape flows through unconstrained — symmetric to
        // the desktop source. Per-device composition + the device output encoder fixate the final shape/rate
        // (ADR-0039 amend).
        return new CaptureSource(bin, Caps.FromString("video/x-raw"));
    }

    /// <summary>
    /// <c>pad-added</c> handler for the IP-camera decode source: build the per-codec
    /// depay → parse → decode → videoscale → videorate chain for the newly negotiated
    /// <paramref name="newPad"/>, add+sync each element into <paramref name="bin"/>, link
    /// <paramref name="newPad"/> through the chain, and finally retarget <paramref name="ghost"/>
    /// onto the decoder-tail src pad so the producer head sees raw frames.
    /// </summary>
    /// <param name="bin">The decode bin (owns rtspsrc + the chain elements added here).</param>
    /// <param name="ghost">The pre-added unlinked ghost src pad to retarget once the chain is linked.</param>
    /// <param name="newPad">The dynamic rtspsrc src pad for one SDP media.</param>
    private void LinkIpCameraVideoPad(Bin bin, GhostPad ghost, Pad newPad)
    {
        try
        {
            if (newPad is null) return;

            // Read the SDP-derived media + encoding-name off the pad caps (CurrentCaps once negotiated,
            // QueryCaps fallback).
            using var caps = newPad.CurrentCaps ?? newPad.QueryCaps();
            if (caps is null || caps.Size == 0) return;
            using var s = caps.GetStructure(0);
            var media = s?.GetString("media");
            var encodingName = s?.GetString("encoding-name");

            // Ignore non-video pads. Decode mode is video-only (ADR-0039 §decode); camera audio is out
            // of scope. rtspsrc tolerates the un-drained audio pad; only the video pad must reach the ghost.
            if (!string.Equals(media, "video", StringComparison.OrdinalIgnoreCase)) return;

            // Build the codec-specific depay → parse → decoder triplet. Upper-invariant compare so a
            // camera that lowercases the SDP encoding-name still matches.
            Element depay, parse, decoder;
            switch (encodingName?.ToUpperInvariant())
            {
                case "H264":
                    // H.264-over-RTP: depay strips RTP framing, h264parse normalizes to the byte-stream/AU
                    // the decoder expects, avdec_h264 decodes to raw.
                    depay = MakeChainElement("rtph264depay");
                    parse = MakeChainElement("h264parse");
                    decoder = MakeChainElement("avdec_h264");
                    break;

                case "AV1":
                    // AV1-over-RTP: depay → av1parse (normalizes OBU/temporal-unit framing) → dav1ddec.
                    depay = MakeChainElement("rtpav1depay");
                    parse = MakeChainElement("av1parse");
                    decoder = MakeChainElement("dav1ddec");
                    break;

                default:
                    // Codec outside the allow-list (e.g. H265) or no encoding-name. We do NOT SetTarget
                    // the ghost: with no target, no buffers reach the producer head → first-buffer probe
                    // times out → OpenAsync throws → ip_camera_codec_unsupported. The designed fault
                    // channel (the pad arrives on the GLib thread, no synchronous path to throw into).
                    _logger.LogError(
                        "IP-camera decode: unsupported video encoding-name '{Encoding}' — no decode chain built; producer first-buffer probe will time out and map to ip_camera_codec_unsupported (E1).",
                        encodingName ?? "<null>");
                    return;
            }

            // videoscale → videorate run as PASSTHROUGH (producer caps are permissive), so camera-native
            // shape/rate flow through unconstrained like the desktop source; the final shape/rate is
            // fixated DOWNSTREAM in per-device composition + the device encoder. The adapters stay in the
            // chain so an unusual camera raw (odd stride/rate) still negotiates cleanly (ADR-0039 amend).
            var videoScale = MakeChainElement("videoscale");
            var videoRate = MakeChainElement("videorate");
            var chain = new[] { depay, parse, decoder, videoScale, videoRate };

            // Canonical dynamic-pad order: add → link → SyncStateWithParent. Add every element in NULL and
            // link the whole chain BEFORE syncing, so each reaches PLAYING already connected — add → sync →
            // link can let a freshly-synced element post a spurious not-negotiated bus error from an
            // unlinked src pad, which the bus watch misreads as a real failure. On link failure, unwind
            // (NULL + remove) the partial chain.
            foreach (var el in chain) bin.Add(el);

            void UnwindChain()
            {
                foreach (var el in chain)
                {
                    el.SetState(State.Null);
                    bin.Remove(el);
                }
            }

            // Link newPad → depay (dynamic pad) then the static-pad remainder, all still in NULL.
            using (var depaySink = depay.GetStaticPad("sink"))
            {
                if (depaySink is null || newPad.Link(depaySink) != PadLinkReturn.Ok)
                {
                    _logger.LogError("IP-camera decode: rtspsrc pad → {Depay} link failed.", depay.Name);
                    UnwindChain();
                    return;
                }
            }
            if (!depay.Link(parse) || !parse.Link(decoder) || !decoder.Link(videoScale) || !videoScale.Link(videoRate))
            {
                _logger.LogError("IP-camera decode: depay → parse → decoder → videoscale → videorate link failed.");
                UnwindChain();
                return;
            }

            // Chain fully linked → bring every element up to the bin's (PLAYING) state in flow order.
            foreach (var el in chain) el.SyncStateWithParent();

            // Retarget the ghost onto the decode tail. Only now does raw data reach the producer head —
            // the first frame trips the producer's first-buffer probe.
            using var rateSrc = videoRate.GetStaticPad("src")
                ?? throw new InvalidOperationException("videorate has no static src pad.");
            if (!ghost.SetTarget(rateSrc))
            {
                _logger.LogError("IP-camera decode: ghost SetTarget(videorate.src) failed — producer head will see no frames.");
                return;
            }

            _logger.Log(LogLevel.Information, VideoSourceChosenEvent,
                Props(
                    ("sourceType", "ipcamera"),
                    ("mode", "decode"),
                    ("encodingName", encodingName ?? "<null>"),
                    ("chain", $"{depay.Name}→{parse.Name}→{decoder.Name}→videoscale→videorate")),
                exception: null,
                (st, _) => $"IP-camera decode chain bound: {st[2].Value} via {st[3].Value} → ghost retargeted onto producer head");
        }
        catch (Exception ex)
        {
            // Never let a handler exception escape into the GLib streaming thread (it would abort it).
            // Leaving the ghost untargeted yields the same first-buffer-timeout fault path as the
            // unsupported-codec branch → a clean open failure rather than a native crash.
            _logger.LogError(ex, "IP-camera decode: pad-added handler threw — leaving ghost untargeted; producer first-buffer probe will time out.");
        }
    }

    /// <summary>
    /// Create one decode-chain element by factory name, throwing a fail-fast
    /// <see cref="InvalidOperationException"/> when the plugin is absent (CLAUDE.md §Fail fast)
    /// rather than silently returning a half-built chain.
    /// </summary>
    private static Element MakeChainElement(string factoryName)
        => ElementFactory.Make(factoryName, null)
            ?? throw new InvalidOperationException(
                $"Failed to create '{factoryName}' for the IP-camera decode chain — ensure the matching GStreamer plugin is in the bundle whitelist (publish-source.ps1).");

    /// <summary>
    /// Credential-safe rendering of a camera URL for logging — same policy as
    /// <c>IpCameraCodecProbe.RedactUrl</c> (private there, duplicated here to keep the factory's
    /// logs self-contained): mask any embedded password to <c>***</c>, never emit the
    /// <see cref="IpCameraConfig.Password"/>, and fall back to a host-redacted sentinel on a
    /// malformed URL so it is never echoed verbatim.
    /// </summary>
    private static string RedactCameraUrl(string? url, string? username)
    {
        if (string.IsNullOrEmpty(url)) return "<empty-url>";
        try
        {
            // System.Uri qualified: this file's `using Gst;` shadows the BCL Uri with Gst.Uri.
            var u = new System.Uri(url);
            var user = !string.IsNullOrEmpty(u.UserInfo)
                ? u.UserInfo.Split(':', 2)[0]
                : username;
            var authority = u.Port >= 0 && !u.IsDefaultPort
                ? $"{u.Host}:{u.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
                : u.Host;
            var path = u.AbsolutePath;
            return string.IsNullOrEmpty(user)
                ? $"{u.Scheme}://{authority}{path}"
                : $"{u.Scheme}://{user}:***@{authority}{path}";
        }
        catch (UriFormatException)
        {
            // Unparseable URL: never echo verbatim (may inline credentials). Host-redacted sentinel.
            return "<unparseable-url-redacted>";
        }
    }

    /// <summary>
    /// Construct the <c>test-audio</c> pool-kind source (ADR-0057 (b)): an <see cref="AppSrc"/>
    /// that synthesises a CLEAN per-channel routing-tone pattern (from
    /// <see cref="RoutingToneFrequencies"/>) sized by the per-source channel count. The returned
    /// element behaves like a live audio source — the rest of the producer audio chain
    /// (<c>audioconvert → audioresample → capsfilter → tee</c>) is unchanged.
    ///
    /// <para>
    /// <b>No burst injection.</b> Per ADR-0057 (b)/(c) burst is device-level instrumentation only
    /// (<see cref="BurstMixBridge"/>), so the synth emits routing tones exclusively. Routing tones are
    /// RETAINED — channel identification (which physical channel landed where), not A/V diagnostics.
    /// </para>
    ///
    /// <para>
    /// <b>Sample format.</b> AppSrc emits S16LE; the downstream <c>audioconvert</c> negotiates the
    /// canonical F32LE pinned by the capsfilter. S16LE here keeps the per-sample inner loop integer-only
    /// after the trig.
    /// </para>
    ///
    /// <para>
    /// <b>State across pushes.</b> Per-channel phase accumulators live in the closure so chunk boundaries
    /// don't introduce phase discontinuities (audible click + spurious FFT bins).
    /// </para>
    /// </summary>
    /// <param name="cfg">Per-source synthetic profile — its <see cref="TestAudioConfig.ChannelCount"/> sizes the emitted stream, independent of any physical device config (which may be absent entirely).</param>
    /// <param name="workingSampleRate">Pipeline working rate (<see cref="Encoding.AudioPathRates.WorkingRate"/>, constant 48 kHz per ADR-0057 (f)). The appsrc generates directly at this rate so the producer's downstream resampler is a no-op and nothing depends on a device sample rate.</param>
    private CaptureSource BuildTestAudioSource(TestAudioConfig cfg, int workingSampleRate)
    {
        // ChannelCount < 1 is not runnable (TestAudioConfig contract); Max(1, …) is a defensive
        // floor for a bypassed gate rather than letting the buffer math divide by zero.
        var channelCount = Math.Max(1, cfg.ChannelCount);
        var appsrc = new AppSrc("audio_src");
        appsrc.IsLive = true;
        appsrc.Format = Format.Time;
        // do-timestamp=false: PTS is computed manually from a monotonic sample-counter (see pump task
        // below) = sampleIndex × 1e9 / sampleRate — strictly 0, 20 ms, 40 ms, … with exact steps and no
        // jitter. do-timestamp=true instead lets PeriodicTimer's ~15.6 ms OS-tick granularity smear the
        // PTSs (overlap/gap), which downstream audioresample compensated into non-deterministic A/V
        // drift up to ±3 s. Audio CONTENT is generated from the same sampleIndex (continuous, no
        // overlap/gap), so downstream sees a clean fixed-rate stream regardless of pump-timer jitter.
        appsrc.DoTimestamp = false;
        // emit-signals=false: no need-data subscription; we push from the dedicated PeriodicTimer below.
        // Saves the signal round-trip and removes any chance of dual-push from a stray subscription.
        appsrc.EmitSignals = false;

        // channelCount + sampleRate come from the test-audio profile + the pipeline
        // working rate — fully decoupled from the physical device config (which may be absent).
        // Generating at the working rate makes the producer's downstream audioresample a no-op.
        var channels = channelCount;
        var sampleRate = workingSampleRate;
        var chunkSamples = sampleRate * TestAudioChunkMs / 1000;
        // S16LE → 2 bytes per sample per channel.
        var bufferBytes = chunkSamples * channels * sizeof(short);

        using (var caps = Caps.FromString($"audio/x-raw,format=S16LE,rate={sampleRate},channels={channels},layout=interleaved"))
        {
            appsrc.Caps = caps;
        }

        // Per-channel routing-tone phase accumulators. Continuous across chunks to avoid
        // phase-discontinuity clicks at chunk boundaries (which would smear FFT bins).
        var routingPhase = new double[channels];
        var sampleStepSec = 1.0 / sampleRate;

        // Per-buffer duration in nanoseconds (20 ms by default).
        var chunkDurationNs = (ulong)TestAudioChunkMs * 1_000_000UL;
        // Nanoseconds-per-sample, used to compute exact monotonic PTS from sample-index.
        // 1_000_000_000 / sampleRate gives ns per sample; multiplying by sampleIndex
        // produces the buffer's start PTS without floating-point round-off.
        var nsPerSecond = 1_000_000_000UL;
        // Running sample-index, advancing by chunkSamples per push. Each buffer's PTS = sampleIndex ×
        // nsPerSecond / sampleRate, computed BEFORE the increment. Strictly monotonic, exact steps.
        ulong sampleIndex = 0UL;
        // Pipeline running-time captured at first push, used as PTS offset. Without it audio PTSs start
        // at 0 while video PTSs start at the first videotestsrc frame's running-time (~41 ms) — the two
        // streams then have no shared origin and RTCP-SR cross-stream sync gets the wrong NTP-to-RTP
        // mapping (operator-observed desync). The offset aligns audio's RTP timestamp domain with video's.
        var firstPushRunningTimeNs = 0UL;
        var firstPushCaptured = false;

        // Cancellation owned by the cleanup callback returned in CaptureSource.OnPipelineClosing.
        // Cancelling causes the pump task's PeriodicTimer.WaitForNextTickAsync to throw
        // OperationCanceledException, exiting the loop cleanly. We do NOT push EOS — the
        // host's pipeline.SetState(Null) walks the chain into NULL state which appsrc
        // handles natively.
        var cts = new CancellationTokenSource();

        // Pump-start gate: the pump awaits this TCS before its first push so no buffer is delivered while
        // the pipeline is still PAUSED/NULL. A push in PAUSED can initialise the downstream segment with
        // an absolute clock-time PTS (base_time is only set at PAUSED → PLAYING), causing later
        // running-time buffers to be dropped as "before segment start". CapturePipelineHost fires the
        // gate (OnPipelineReady) after the PLAYING transition is confirmed but BEFORE its first-buffer
        // wait — in split per-source producers (ADR-0057) this pump IS the audio producer's only buffer
        // source, so gating on the first buffer would deadlock.
        var pipelineReadyTcs = new System.Threading.Tasks.TaskCompletionSource(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);

        // Wall-clock-cadenced pump. PeriodicTimer compensates for handler runtime, so push rate stays at
        // 1000/TestAudioChunkMs Hz independent of per-push jitter. Single-threaded for this appsrc; the
        // captured phase accumulators are accessed only here.
        var pumpTask = System.Threading.Tasks.Task.Run(async () =>
        {
            // Block on the pipeline-ready gate before allocating the timer or doing any
            // pushes. WaitAsync(cts.Token) lets us cancel cleanly if the host tears down
            // before reaching PLAYING (CreateAudio threw downstream, or pipeline state
            // change failed). OperationCanceledException is the expected shutdown signal
            // and is swallowed by the outer catch below.
            await pipelineReadyTcs.Task.WaitAsync(cts.Token).ConfigureAwait(false);

            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(TestAudioChunkMs));
            try
            {
                while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
                {
                    try
                    {
                        // Fresh byte[] per chunk — Gst.Buffer(byte[]) copies into a freshly-allocated
                        // GstMemory, so the managed array is released to GC after this iteration.
                        var bytes = new byte[bufferBytes];

                        // First-push capture (one-shot): firstPushRunningTimeNs is the pipeline
                        // running-time at this push, used as PTS offset so audio PTSs share video's
                        // running-time domain — see the firstPushRunningTimeNs declaration above.
                        if (!firstPushCaptured)
                        {
                            firstPushRunningTimeNs = appsrc.CurrentRunningTime;
                            firstPushCaptured = true;
                        }

                        for (var i = 0; i < chunkSamples; i++)
                        {
                            for (var ch = 0; ch < channels; ch++)
                            {
                                var freq = RoutingToneFrequencies[ch % RoutingToneFrequencies.Length];
                                var total = RoutingToneAmplitude * Math.Sin(routingPhase[ch]);
                                routingPhase[ch] += 2.0 * Math.PI * freq * sampleStepSec;
                                // Wrap phase periodically to bound floating-point precision loss over a
                                // multi-minute run (modulo 2π is a no-op for sin()).
                                if (routingPhase[ch] > 1024.0 * Math.PI) routingPhase[ch] %= 2.0 * Math.PI;

                                // Clamp before S16 conversion (guards a future amplitude tweak that could
                                // briefly exceed 1.0 by phase coincidence).
                                if (total > 1.0) total = 1.0;
                                else if (total < -1.0) total = -1.0;

                                var sample = (short)(total * short.MaxValue);
                                // Interleaved S16LE: little-endian, channels interleaved per sample
                                // (ch0_s0, ch1_s0, …, ch0_s1).
                                var byteIndex = (i * channels + ch) * 2;
                                bytes[byteIndex] = (byte)(sample & 0xFF);
                                bytes[byteIndex + 1] = (byte)((sample >> 8) & 0xFF);
                            }
                        }

                        var buffer = new Gst.Buffer(bytes);
                        try
                        {
                            // Manual monotonic PTS = first-push running-time + sampleIndex step, computed
                            // BEFORE incrementing sampleIndex so this buffer's PTS is its FIRST sample.
                            // Exact steps, no jitter/overlap/gap; the offset anchors audio to video's
                            // running-time domain so RTCP-SR cross-stream sync works at the receiver.
                            buffer.Pts = firstPushRunningTimeNs + sampleIndex * nsPerSecond / (ulong)sampleRate;
                            buffer.Duration = chunkDurationNs;
                            sampleIndex += (ulong)chunkSamples;

                            var flow = appsrc.PushBuffer(buffer);
                            // Ok = normal; Flushing = appsrc in PAUSED/NULL transition (expected on
                            // shutdown); Eos = downstream EOS (tolerated). Anything else → log.
                            if (flow != FlowReturn.Ok && flow != FlowReturn.Flushing && flow != FlowReturn.Eos)
                            {
                                _logger.LogWarning("Test-audio appsrc PushBuffer returned {Flow} — continuing", flow);
                            }
                        }
                        finally
                        {
                            buffer.Dispose();
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        // One failed push should not kill the timer — log and continue (a rethrow on
                        // this pump thread would kill the pump task silently).
                        _logger.LogError(ex, "Test-audio appsrc pump push threw — continuing pump");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on pipeline close — cleanup callback cancelled cts.
            }
        }, cts.Token);

        _logger.Log(LogLevel.Information, AudioSourceChosenEvent,
            Props(
                ("element", "appsrc"),
                ("kind", "test-audio"),
                ("synthMode", "appsrc-multichannel-pump"),
                ("channels", channels),
                ("sampleRate", sampleRate),
                ("chunkMs", TestAudioChunkMs)),
            exception: null,
            (s, _) => $"Audio source: appsrc (kind=test-audio, clean routing-tone pump, {s[3].Value}ch @ {s[4].Value}Hz, chunkMs={s[5].Value})");

        // OnPipelineClosing: cancel pump, wait briefly for graceful exit, dispose CTS. Invoked BEFORE
        // pipeline.SetState(Null) so the pump stops while appsrc is still PLAYING (avoids spurious
        // Flushing warnings). 1s timeout is defensive — cancellation wakes the timer immediately.
        Action onClosing = () =>
        {
            try
            {
                cts.Cancel();
                try { pumpTask.Wait(TimeSpan.FromSeconds(1)); }
                catch (AggregateException) { /* OperationCanceledException wrapped — expected */ }
            }
            finally
            {
                cts.Dispose();
            }
        };

        // OnPipelineReady: release the pump-start gate. TrySetResult tolerates the
        // unlikely double-invocation (host has only one PLAYING transition per Open).
        Action onReady = () => pipelineReadyTcs.TrySetResult();

        return new CaptureSource(appsrc, BuildCanonicalAudioCaps(channelCount, workingSampleRate), OnPipelineClosing: onClosing, OnPipelineReady: onReady);
    }

    /// <summary>
    /// Dispatcher around the typed <see cref="GstElementExtensions.Prop(Element,string,int)"/>
    /// overloads. Property values produced by <see cref="ResolveVideoElement"/>/
    /// <see cref="ResolveAudioElement"/> are either <c>int</c> (alphabetical indices) or
    /// <c>string</c> (catalog discovery handles). Anything else means a bug in the resolver
    /// and we'd rather surface it loudly than silently coerce.
    /// </summary>
    private static void ApplyDeviceProperty(Element element, string? key, object? value)
    {
        if (key is null || value is null) return;
        switch (value)
        {
            case int i: element.Prop(key, i); break;
            case string s: element.Prop(key, s); break;
            default:
                throw new InvalidOperationException(
                    $"Unsupported device property value type {value.GetType().Name} for '{key}' — resolver returned an unexpected shape.");
        }
    }

    /// <summary>
    /// Maps <paramref name="deviceId"/> to (element-name, device-targeting-property, property-value).
    /// Per ADR-0070 the id's trailing segment IS the device's stable hardware handle, so resolution is
    /// SELF-CONTAINED — it never consults the catalog (a source binds 100% to its hardware regardless of
    /// detection order). mediafoundation carries the <c>device.path</c> string; directshow/decklink carry
    /// a numeric slot index (no stable string handle exists for them).
    /// </summary>
    private (string ElementName, string? PropertyKey, object? PropertyValue) ResolveVideoElement(string deviceId)
    {
        var (prefix, handle) = ParseDeviceId(deviceId);
        return prefix switch
        {
            // mfvideosrc: device-path = the COM Activate path, stable across reboots and detection runs.
            "mf" => StringTarget("mfvideosrc", "device-path", handle),

            // dshowvideosrc / decklinkvideosrc: numeric slot (no stable string handle — see ADR-0070 §known limitation).
            "ds" => IntTarget("dshowvideosrc", "device-index", handle, deviceId),
            "dlb" => IntTarget("decklinkvideosrc", "device-number", handle, deviceId),

            _ => throw new InvalidOperationException(
                $"Unsupported video device prefix '{prefix}' in '{deviceId}'. Expected mf:/ds:/dlb:."),
        };
    }

    private (string ElementName, string? PropertyKey, object? PropertyValue) ResolveAudioElement(string deviceId)
    {
        var (prefix, handle) = ParseDeviceId(deviceId);
        return prefix switch
        {
            // wasapi2src `device` = the CONCRETE endpoint id frozen at add time (device.actual-id behind
            // the system-default sentinel, else device.id — chosen in the enumerator, ADR-0070). Empty
            // handle ⇒ no property ⇒ OS default endpoint.
            "wasapi2" => StringTarget("wasapi2src", "device", handle),

            // asiosrc: device-clsid = the ASIO device.id string.
            "asio" => StringTarget("asiosrc", "device-clsid", handle),

            // decklinkaudiosrc: numeric slot, like its video sibling.
            "dlb" => IntTarget("decklinkaudiosrc", "device-number", handle, deviceId),

            _ => throw new InvalidOperationException(
                $"Unsupported audio device prefix '{prefix}' in '{deviceId}'. Expected wasapi2:/asio:/dlb:."),
        };
    }

    /// <summary>String-handle targeting (ADR-0070): the parsed <paramref name="handle"/> IS the property value
    /// (e.g. mf <c>device-path</c>, wasapi2 <c>device</c>). An empty handle leaves the property unset so the
    /// element opens its default device (matches the pre-ADR-0070 "no usable hint" behaviour).</summary>
    private static (string ElementName, string? PropertyKey, object? PropertyValue) StringTarget(string element, string propertyKey, string handle)
        => string.IsNullOrEmpty(handle) ? (element, null, null) : (element, propertyKey, handle);

    /// <summary>Numeric-slot targeting (ADR-0070): drivers with no stable string handle (directshow device-index,
    /// decklink device-number) carry the slot as the id's trailing segment. Throws loudly if it isn't an int —
    /// the enumerator always writes a numeric slot for these, so a non-numeric handle is a corrupt/hand-edited id.</summary>
    private static (string ElementName, string? PropertyKey, object? PropertyValue) IntTarget(string element, string propertyKey, string handle, string deviceId)
    {
        if (!int.TryParse(handle, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var idx) || idx < 0)
        {
            throw new InvalidOperationException($"Device ID '{deviceId}' must carry a non-negative numeric slot for '{element}' (got handle '{handle}').");
        }
        return (element, propertyKey, idx);
    }

    /// <summary>
    /// Split a structured device ID into its driver prefix and its STABLE HARDWARE HANDLE (ADR-0070).
    /// Format: <c>&lt;prefix&gt;:video:&lt;handle&gt;</c> or <c>&lt;prefix&gt;:audio:in:&lt;handle&gt;</c>.
    /// The handle is taken VERBATIM as everything after the channel segment(s) — it may itself contain
    /// <c>:</c> (a mediafoundation <c>device.path</c> like <c>@device:sw:{…}\{…}</c>), so this MUST NOT
    /// split on the last colon. The handle is the capture element's targeting value (path / endpoint id /
    /// numeric slot), so resolution needs no catalog lookup.
    /// </summary>
    private static (string Prefix, string Handle) ParseDeviceId(string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            throw new InvalidOperationException("Device ID is empty. Operator must select a device in the SourceAdminClient before starting the runtime.");
        }

        var firstColon = deviceId.IndexOf(':');
        if (firstColon <= 0)
        {
            throw new InvalidOperationException($"Device ID '{deviceId}' is missing the ':<prefix>' separator.");
        }
        var prefix = deviceId[..firstColon];
        var rest = deviceId[(firstColon + 1)..]; // "video:<handle>" or "audio:in:<handle>"

        // Strip the known channel segment; the remainder is the handle VERBATIM (keeps any inner colons).
        const string videoSeg = "video:";
        const string audioSeg = "audio:in:";
        if (rest.StartsWith(videoSeg, StringComparison.Ordinal))
        {
            return (prefix, rest[videoSeg.Length..]);
        }
        if (rest.StartsWith(audioSeg, StringComparison.Ordinal))
        {
            return (prefix, rest[audioSeg.Length..]);
        }
        // Tolerate an unexpected shape (hand-edited id) — treat everything after the prefix as the handle.
        return (prefix, rest);
    }

    /// <summary>
    /// Build <c>video/x-raw</c> caps from the configured <see cref="VideoFormat"/>. The
    /// pipeline assembler wraps these in a <c>capsfilter</c> immediately after the source
    /// element so any negotiation mismatch surfaces as a clean caps error rather than a
    /// silent format swap upstream of <c>videoconvert</c>.
    /// </summary>
    private static Caps BuildVideoCaps(VideoFormat format)
    {
        // FrameRate is the rational `num/den` string ("30/1", "30000/1001") emitted by the
        // catalog. We don't validate it here — runtime caps negotiation will reject an
        // ill-formed rate with a concrete error message at PLAYING.
        return Caps.FromString(
            $"video/x-raw,width={format.Width},height={format.Height},framerate={format.FrameRate},format={format.PixelFormat}");
    }

    /// <summary>
    /// Build the producer's <em>canonical</em> raw-PCM caps — the normalized format published on the audio
    /// inter-channel after native capture is bridged by <c>audioconvert → audioresample</c>
    /// (<see href="../../../../docs/adr/0053-source-native-audio-capture-working-rate.md">ADR-0053</see>).
    /// Always <c>F32LE</c> (lossless from any integer capture; accepted by <c>opusenc</c>/<c>avenc_aac</c>;
    /// matches the voice-anon DSP) at the working rate. The device's native rate/format are absorbed by
    /// the producer's resampler — what makes capture robust to the device's runtime format.
    /// <paramref name="channelCount"/> is the load-bearing field (drives the layout matrix, ADR-0009);
    /// <c>audioconvert</c> remaps the native channel count to it.
    /// </summary>
    private static Caps BuildCanonicalAudioCaps(int channelCount, int workingSampleRate)
        => Caps.FromString(
            $"audio/x-raw,format=F32LE,rate={workingSampleRate},channels={channelCount},layout=interleaved");

    private static KeyValuePair<string, object?>[] Props(params (string Key, object? Value)[] entries)
    {
        var result = new KeyValuePair<string, object?>[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            result[i] = new KeyValuePair<string, object?>(entries[i].Key, entries[i].Value);
        }
        return result;
    }
}
