using System.Collections.Generic;

namespace RizoCast.Contracts.Source;

/// <summary>
/// Top-level persisted configuration for <c>Source.Host</c> (on-disk <c>source.config.json</c>,
/// <see href="../../docs/contracts.md">contracts.md</see>). No save-time validation (ADR-0010) —
/// out-of-range/placeholder values persist; the runtime preflight surfaces
/// <c>config_not_runnable</c>/<c>encoder_unavailable</c>/etc. at start.
/// </summary>
public sealed record SourceConfig
{
    public required ListenerConfig Listener { get; init; }
    public required AuthConfig Auth { get; init; }

    /// <summary>
    /// TLS configuration for this host's HTTP/WS surface and its RTSP server. <c>null</c> ⇒
    /// plaintext HTTP/WS/RTSP (default, Phase 1 behaviour); non-null ⇒ HTTPS-only + WSS +
    /// RTSPS with the operator-provisioned cert. See <see cref="TlsConfig"/> and
    /// <see href="../../../docs/adr/0037-tls-for-http-ws-rtsp-surfaces.md">ADR-0037</see>
    /// (TLS decoupled from auth; certs operator-provisioned; boot-only; fail-fast).
    /// </summary>
    public required TlsConfig? Tls { get; init; }

    /// <summary>
    /// Video pool (ADR-0057 (a)) — addressable video inputs (local capture / IP camera / desktop /
    /// test-video), keyed by <see cref="VideoPoolSource.Id"/>, referenced from <see cref="Devices"/>.
    /// Default empty (first-run seeder populates from the first hardware-map build). Disjoint from
    /// <see cref="AudioSources"/> by design.
    /// </summary>
    public IReadOnlyList<VideoPoolSource> VideoSources { get; init; } = [];

    /// <summary>
    /// Audio pool (ADR-0057 (a)) — addressable audio inputs (mic / test-audio), keyed by
    /// <see cref="AudioPoolSource.Id"/>, referenced from <see cref="Devices"/>. Default empty
    /// (first-run seeder populates from the first hardware-map build).
    /// </summary>
    public IReadOnlyList<AudioPoolSource> AudioSources { get; init; } = [];

    /// <summary>
    /// Virtual devices (ADR-0044) — each composes 1..4 pool video sources into a grid + concatenates
    /// pool mics into audio tracks, published at its own RTSP mount. Default empty. Full-document via
    /// <c>PUT /api/config</c>; runnability is a runtime check, not save-time (ADR-0010).
    /// </summary>
    public IReadOnlyList<VirtualDevice> Devices { get; init; } = [];

    public required EncoderConfig Encoder { get; init; }
    public required RtspConfig Rtsp { get; init; }
}

/// <summary>HTTP listener for the Source surface (admin UI + API). Public-network binding is intentionally not supported in Phase 1.</summary>
public sealed record ListenerConfig
{
    /// <summary>IPv4/IPv6 literal. Defaults to <c>127.0.0.1</c>; public bind is disallowed in Phase 1.</summary>
    public required string BindAddress { get; init; }

    /// <summary>TCP port for HTTP + WebSocket traffic. Default <c>5444</c> (Source); Receiver uses 5080.</summary>
    public required int Port { get; init; }
}

/// <summary>Authentication switch. Closed enum with only <see cref="AuthMode.Disabled"/> valid in Phase 1; future modes require an ADR.</summary>
public sealed record AuthConfig
{
    public required AuthMode Mode { get; init; }
}

/// <summary>
/// Desktop / screen-capture pin (when <see cref="VideoPoolSource.Kind"/> is
/// <see cref="VideoSourceKind.Desktop"/>). Maps onto d3d11screencapturesrc monitor-index (ADR-0040):
/// the whole monitor is captured at its NATIVE resolution (resolved at runtime from
/// <c>Source/Monitor</c> caps), operator configures only the frame rate. Monitor addressed by index;
/// no width/height/format here (unlike local capture).
/// </summary>
public sealed record DesktopCaptureConfig
{
    /// <summary>Zero-based monitor index for d3d11screencapturesrc monitor-index. -1 = primary monitor (element default). Not validated at save time (ADR-0010); an out-of-range index surfaces as desktop_capture_unavailable at runtime/start.</summary>
    public required int MonitorIndex { get; init; }

    /// <summary>Capture frame rate in whole frames per second → d3d11screencapturesrc capped via the
    /// in-bin <c>videorate</c> (ADR-0040). The ONLY format knob for desktop — width/height are always
    /// the monitor's native resolution (resolved at runtime). Default 30.</summary>
    public int FrameRate { get; init; } = 30;

    /// <summary>Whether to render the mouse cursor → d3d11screencapturesrc show-cursor. Default false (presenter desktop without pointer). Optional knob.</summary>
    public bool ShowCursor { get; init; } = false;
}

/// <summary>
/// External RTSP IP-camera ingest addressing (ADR-0038/0039). The camera is a media-plane source:
/// codec/timing facts come from its RTSP <c>DESCRIBE</c>, not this config (CLAUDE.md §Control vs media
/// plane). Honoured only when <see cref="VideoPoolSource.Kind"/> is <see cref="VideoSourceKind.IpCamera"/>.
/// </summary>
public sealed record IpCameraConfig
{
    /// <summary>
    /// Full <c>rtsp://</c>/<c>rtsps://</c> camera stream URL. Required when
    /// <see cref="SourceType.IpCamera"/>. Not validated at save (ADR-0010); an unreachable/invalid URL
    /// surfaces as <see cref="Errors.ErrorCodes.IpCameraConnectFailed"/> at mount/probe.
    /// </summary>
    public required string Url { get; init; }

    /// <summary>Optional <c>DESCRIBE</c>/<c>PLAY</c> user-id. Redacted to <c>***</c> in logs (same policy as <see cref="RtspCredentials.Username"/>).</summary>
    public string? Username { get; init; }

    /// <summary>Camera password. Redacted to <c>***</c> in logs (same policy as <see cref="RtspCredentials.Password"/>).</summary>
    public string? Password { get; init; }

    /// <summary>Lower transport for the client connection. Default <see cref="IpCameraTransport.Tcp"/> → <c>rtspsrc protocols=tcp</c>.</summary>
    public IpCameraTransport Transport { get; init; } = IpCameraTransport.Tcp;

    /// <summary>
    /// Ingest strategy (ADR-0039). Default <see cref="IpCameraMode.Passthrough"/> (retransmit the
    /// encoded stream; no preview/privacy/overlay since raw frames never exist on the Source).
    /// <see cref="IpCameraMode.Decode"/> = raw path with preview / face-blur / overlay / re-encode.
    /// </summary>
    public IpCameraMode Mode { get; init; } = IpCameraMode.Passthrough;
}

/// <summary>
/// Video pixel-format descriptor. <see cref="PixelFormat"/> is intentionally an open <c>string</c>
/// (to be closed against the set returned by <c>GstDeviceMonitor</c>).
/// </summary>
public sealed record VideoFormat
{
    /// <summary>Pixel width. Must exist in the device's catalog formats list at runtime, else <see cref="Errors.ErrorCodes.CaptureOpenFailed"/>.</summary>
    public required int Width { get; init; }

    /// <summary>Pixel height. Same catalog constraint as <see cref="Width"/>.</summary>
    public required int Height { get; init; }

    /// <summary>Rational frame rate as <c>"num/den"</c> (e.g. <c>"30000/1001"</c>). Must match a catalog entry.</summary>
    public required string FrameRate { get; init; }

    /// <summary>GStreamer pixel-format token (e.g. <c>"NV12"</c>, <c>"YV12"</c>). Open string pending closed-enum revision.</summary>
    public required string PixelFormat { get; init; }

    public required VideoBitDepth BitDepth { get; init; }
}

/// <summary>Capture profile of a mic pool source (<see cref="AudioPoolSource.AudioFormat"/>) — the
/// shape the device is opened at; the producer normalizes to F32LE at the 48 kHz working rate via a
/// real <c>audioresample</c> (ADR-0053, working rate narrowed to constant 48 kHz by ADR-0057 (f)).</summary>
public sealed record AudioFormat
{
    /// <summary>Allowed values in the spec: 44100, 48000, 96000. No save-time validation — runtime fails on mismatch.</summary>
    public required int SampleRate { get; init; }

    /// <summary>Physical channel count from the source. Range 1..8. Drives the device audio concatenation track plan (ADR-0043).</summary>
    public required int ChannelCount { get; init; }

    public required SampleFormat SampleFormat { get; init; }
}

/// <summary>
/// Node-global element selection per codec (ADR-0057 (f)): which GStreamer element implements each
/// codec, picked by the operator from the codec map (ADR-0048). Bitrate/fps/GOP are PER-DEVICE
/// (<see cref="DeviceVideoSettings"/>/<see cref="DeviceAudioSettings"/>); the audio output sample rate is
/// per-device too (<see cref="DeviceAudioSettings.SampleRate"/>, ADR-0068 — Opus pinned 48 kHz). A codec
/// mapping to an empty element is not runnable (<c>encoder_unavailable</c> at mount).
/// </summary>
public sealed record EncoderConfig
{
    /// <summary>H.264 video element (e.g. <c>"x264enc"</c> / <c>"nvh264enc"</c> / <c>"mfh264enc"</c>).</summary>
    public required EncoderElementConfig H264 { get; init; }

    /// <summary>AV1 video element (e.g. <c>"rav1enc"</c> / <c>"nvav1enc"</c>).</summary>
    public required EncoderElementConfig Av1 { get; init; }

    /// <summary>AAC audio element (e.g. <c>"avenc_aac"</c> / <c>"fdkaacenc"</c>). Audio is software-only (ADR-0048).</summary>
    public required EncoderElementConfig Aac { get; init; }

    /// <summary>Opus audio element (in practice <c>"opusenc"</c>; output pinned 48 kHz per ADR-0051).</summary>
    public required EncoderElementConfig Opus { get; init; }

    /// <summary>
    /// Resolve the (wire-token, element) pair for a device's VIDEO codec — single source of truth
    /// shared by <see cref="SourceConfigRunnability"/> and the launch builder, so the codec→element
    /// selection is expressed once. Token = codec's JSON member name (ADR-0057 (f)); an empty element
    /// = not-selected → not runnable / <c>encoder_unavailable</c> at mount (never silent substitution).
    /// </summary>
    public (string Token, string Element) ResolveVideo(DeviceVideoCodec codec) =>
        codec == DeviceVideoCodec.Av1 ? ("av1", Av1.Element) : ("h264", H264.Element);

    /// <summary>Audio analogue of <see cref="ResolveVideo"/> (<c>encoder.opus.element</c> / <c>encoder.aac.element</c>).</summary>
    public (string Token, string Element) ResolveAudio(DeviceAudioCodec codec) =>
        codec == DeviceAudioCodec.Opus ? ("opus", Opus.Element) : ("aac", Aac.Element);
}

/// <summary>
/// One codec's element pin in <see cref="EncoderConfig"/>. Empty <see cref="Element"/> = the
/// operator has not selected an implementation for this codec → every device using the codec
/// is not runnable (runnability token <c>encoder.&lt;codec&gt;.element</c>; fail-fast at mount,
/// never silent substitution — CLAUDE.md §Fail fast). Not validated at save (ADR-0010).
/// </summary>
public sealed record EncoderElementConfig
{
    /// <summary>GStreamer element name from the codec map. Empty string = not selected (not-runnable).</summary>
    public required string Element { get; init; }
}

/// <summary>RTSP server publication settings. The bind port + mount point are bound at setup-time and stay bound across runtime state transitions (see <see href="../../docs/runtime-states.md">runtime-states.md</see> "idle" definition).</summary>
public sealed record RtspConfig
{
    /// <summary>
    /// Network interface the GStreamer RTSP server binds to (<c>gst_rtsp_server_set_address</c>;
    /// ADR-0027). Default <c>"127.0.0.1"</c> (loopback). <c>"0.0.0.0"</c> = all interfaces, or a
    /// specific local IP to constrain to one NIC. Auth/TLS posture is unchanged, so <c>"0.0.0.0"</c>
    /// opens an anonymous unencrypted RTSP listener — the operator's explicit decision. Optional with
    /// nullable type; the consumer treats null/empty as <c>"127.0.0.1"</c>. Not validated at save (ADR-0010).
    /// </summary>
    public string? BindAddress { get; init; }

    /// <summary>
    /// TCP port for the GStreamer RTSP server. Default <c>8554</c>. Range 1..65535, not validated at
    /// save. Privileged ports (&lt;1024) may need an elevated process. Must not collide with
    /// <see cref="ListenerConfig.Port"/> (HTTP/WS admin surface).
    /// </summary>
    public required int Port { get; init; }

    /// <summary>Pattern <c>^/[a-zA-Z0-9_-]{1,32}$</c>. Not enforced at save time.</summary>
    public required string MountPoint { get; init; }

    public required RtspCredentials Credentials { get; init; }
}

/// <summary>RTSP mount-point credential set. When <see cref="Mode"/> is <see cref="CredentialsMode.Basic"/>, <see cref="Username"/> and <see cref="Password"/> are required. Both are redacted to <c>***</c> in logs.</summary>
public sealed record RtspCredentials
{
    public required CredentialsMode Mode { get; init; }

    public string? Username { get; init; }

    public string? Password { get; init; }
}

/// <summary>
/// Diagnostic instrumentation on a virtual device's output
/// (<see cref="DeviceProcessingConfig.Instrumentation"/>, ADR-0057 (c)). Applies regardless of
/// source kinds — one overlay/burst pass at the composition output — supporting integration-test
/// burst detection and operator eyeball A/V-sync verification. Overlay (visual) and burst (audible)
/// are independent flags because the use cases diverge (burst-only drift runs vs overlay-only quiet
/// eyeball checks).
/// </summary>
public sealed record InstrumentationConfig
{
    public required InstrumentationOverlayConfig Overlay { get; init; }
    public required InstrumentationBurstConfig Burst { get; init; }
}

/// <summary>
/// Video overlay toggle. When enabled, inserts <c>timeoverlay → clockoverlay</c> AFTER the optional
/// face-blur stage and before the encoder (ADR-0057 (c) — timestamps never blurred): top-left
/// running-time <c>HH:MM:SS.fff</c> for burst-anchor verification, bottom-right wall-clock.
/// Pre-encode → visible on device preview, RTSP, and downstream Receiver recording + DASH.
/// </summary>
public sealed record InstrumentationOverlayConfig
{
    public required bool Enabled { get; init; }
}

/// <summary>
/// Audio burst toggle + cadence. When enabled, <c>BurstMixBridge</c> (ADR-0056 mechanics) in the
/// device's audio track 0 (one burst per device, not per track — ADR-0057 (c)) additively mixes a
/// 100 ms tone burst into PCM every <see cref="IntervalSec"/> seconds of running-time, starting at
/// k=1 (the k=0 session-start window is skipped). Detected by <c>BurstDetector</c>.
/// </summary>
public sealed record InstrumentationBurstConfig
{
    public required bool Enabled { get; init; }

    /// <summary>
    /// Running-time burst period in seconds. Must be &gt; 0 when <see cref="Enabled"/> is
    /// <c>true</c>; 0 with <c>Enabled=true</c> degenerates to a no-op (defensive —
    /// operator should use <c>Enabled=false</c> instead).
    /// </summary>
    public required int IntervalSec { get; init; }
}

/// <summary>
/// Confidentiality — best-effort face blur on a device's composited output before encode (ADR-0035
/// mechanics, device-anchored per ADR-0057 (c)). When enabled, splices an
/// <c>appsink → OpenCvSharp detector → appsrc</c> bridge between compositor and overlay/encoder:
/// every <see cref="DetectEveryNFrames"/>th frame is detected on a <see cref="DownscaleWidth"/>-wide
/// copy, boxes scaled back to canvas, expanded by <see cref="MarginPercent"/>, held between detect
/// frames, obscured via <see cref="Method"/>. Effect reaches preview, RTSP, and downstream Receiver
/// recording + LL-DASH (single pass). Cost bounded by the output canvas; the former desktop-source
/// restriction is lifted (ADR-0057 (c)).
///
/// <para>
/// <b>Best-effort, not a guarantee.</b> Faces in profile / occluded / poorly lit may be missed —
/// a documented property, not a defect (ADR-0035 §Consequences).
/// </para>
///
/// <para>
/// <b>Optional knobs.</b> Only <see cref="Enabled"/> is required; tuning fields carry safe defaults
/// so a minimal <c>{ "enabled": true }</c> is runnable. JSON leaves missing fields at 0, so
/// absent/non-positive <see cref="DetectEveryNFrames"/>/<see cref="DownscaleWidth"/> fall back to
/// 4/320 at bridge construction (detect-every-frame at full canvas is a confirmed runaway-cost
/// mode). Not validated at save (ADR-0010); other out-of-range values surface at device build.
/// </para>
/// </summary>
public sealed record ConfidentialityConfig
{
    /// <summary>Master switch. <c>false</c> (or a null parent block) = the device pipeline adds zero blur stages.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Detector backend. Default <see cref="FaceDetector.YuNet"/>; <see cref="FaceDetector.Haar"/> is the dependency-light fallback. See <see cref="FaceDetector"/>.</summary>
    public FaceDetector Detector { get; init; } = FaceDetector.YuNet;

    /// <summary>
    /// Run detection on every Nth frame; the most recent boxes are held + blurred on the
    /// intervening frames (presenter mode → no fast motion, so holding is invisible). Must be
    /// &gt;= 1 (<c>1</c> = detect every frame). Default <c>4</c>. Reduces detector cost only — the
    /// per-frame BGR-convert + blur floor is independent of this value (ADR-0035 §Consequences).
    /// </summary>
    public int DetectEveryNFrames { get; init; } = 4;

    /// <summary>
    /// Width (px) the frame is downscaled to before detection; boxes are scaled back to full
    /// resolution afterwards. Lower = cheaper + less accurate. Default <c>320</c>. Height is
    /// derived from the capture aspect ratio.
    /// </summary>
    public int DownscaleWidth { get; init; } = 320;

    /// <summary>
    /// Fractional expansion applied to each detected box before blurring (<c>0.4</c> = +40% per
    /// side), covering head drift between detect frames and the detector's tight crop so the obscured
    /// square is comfortably larger than the bare face. Default <c>0.4</c>.
    /// </summary>
    public float MarginPercent { get; init; } = 0.4f;

    /// <summary>Obscuring method over each (margin-expanded) box. Default <see cref="BlurMethod.Gaussian"/>. See <see cref="BlurMethod"/>.</summary>
    public BlurMethod Method { get; init; } = BlurMethod.Gaussian;

    /// <summary>
    /// Blur granularity in px. The face ROI is downscaled to ~<c>ROI / KernelSize</c> cells per axis
    /// and upscaled back (<see cref="BlurMethod.Gaussian"/> = smooth, <see cref="BlurMethod.Pixelate"/>
    /// = mosaic), so <b>larger = stronger obscuring</b>. A downscale factor, not a Gaussian kernel
    /// (no odd-value requirement). Default <c>64</c>.
    /// </summary>
    public int KernelSize { get; init; } = 64;

    /// <summary>
    /// YuNet score threshold in <c>[0,1]</c> below which detections are discarded (ignored by the
    /// Haar backend, which has no score). Higher = fewer false positives + more misses. Default <c>0.6</c>.
    /// </summary>
    public float ConfidenceThreshold { get; init; } = 0.6f;
}

/// <summary>
/// Audio privacy (voice anonymization), the audio analogue of <see cref="ConfidentialityConfig"/>.
/// When enabled, inserts a managed <c>appsink → DSP → appsrc</c> bridge in each concatenated audio
/// track, before the optional burst-mix bridge and the encoder (ADR-0036 mechanics, device-anchored
/// per ADR-0057 (c)), so one DSP pass per track anonymizes the voice for every device consumer:
/// levels/preview, RTSP, downstream Receiver recording + LL-DASH.
///
/// <para>
/// <b>Best-effort but unconditional.</b> No detection step — the transform applies to the whole
/// stream, so application is guaranteed; <i>strength</i> is not forensic-grade (ADR-0036
/// §Consequences). No trivial inverse: <see cref="VoiceAnonymizationMethod.McAdams"/> draws α once
/// per session from <c>[McAdamsAlphaMin, McAdamsAlphaMax]</c>, so no fixed parameter restores the voice.
/// </para>
///
/// <para>
/// <b>Optional knobs.</b> Only <see cref="Enabled"/> is required; tuning fields carry safe defaults
/// so a minimal <c>{ "enabled": true }</c> is runnable. JSON leaves absent members at <c>0</c>, so
/// the device bridge falls them back to the reference values at build. Not validated at save
/// (ADR-0010); contradictory <i>present</i> values (e.g. <see cref="FrameMs"/> ≤ <see cref="HopMs"/>)
/// surface as a loud <c>pipeline_build_failed</c> at device build, not a silent bypass.
/// </para>
/// </summary>
public sealed record AudioPrivacyConfig
{
    /// <summary>Master switch. <c>false</c> (or a null parent block) = the device pipeline adds zero DSP stages.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Anonymization strategy. Default <see cref="VoiceAnonymizationMethod.McAdams"/>; the enum is a seam for a future phase-vocoder method (ADR-0036 §Alternatives). See <see cref="VoiceAnonymizationMethod"/>.</summary>
    public VoiceAnonymizationMethod Method { get; init; } = VoiceAnonymizationMethod.McAdams;

    /// <summary>
    /// Lower bound of the per-session McAdams coefficient α range. Each session draws
    /// α ~ U[<see cref="McAdamsAlphaMin"/>, <see cref="McAdamsAlphaMax"/>], excluding 1.0 (identity), so the
    /// shift differs every run with no fixed inverse. Shift <c>φ → φ^α</c> on complex-pole phase angles:
    /// α &lt; 1 raises low formants (brighter), α &gt; 1 lowers them (bassier). Default <c>1.15</c> —
    /// the onset-softening artifact (the all-pole filter can't reproduce a sharp attack within one
    /// block) has a knee near α≈1.15–1.2 and grows sharply above it.
    /// </summary>
    public float McAdamsAlphaMin { get; init; } = 1.15f;

    /// <summary>Upper bound of the per-session α range. Default <c>1.2</c>. Effect saturates above ~1.6 (poles clamp toward Nyquist), so larger buys little extra bass while worsening onset softening.</summary>
    public float McAdamsAlphaMax { get; init; } = 1.2f;

    /// <summary>LPC analysis frame length in ms (Hann-windowed, OLA-normalized). Must be &gt; <see cref="HopMs"/>. Default <c>12</c> (shorter than the 20 ms McAdams reference — the smaller block localizes word onsets better; ~8 ms constant audio-only latency at the default hop).</summary>
    public int FrameMs { get; init; } = 12;

    /// <summary>Overlap-add hop in ms between successive frames. Must be &gt; 0 and &lt; <see cref="FrameMs"/>. Default <c>4</c> (~67% overlap; finer hop pairs with the 12 ms frame for better transient resolution).</summary>
    public int HopMs { get; init; } = 4;

    /// <summary>Linear-prediction order (number of poles modelling the spectral envelope). Must be &gt;= 1. Default <c>20</c> (McAdams reference for 16–48 kHz speech).</summary>
    public int LpcOrder { get; init; } = 20;

    /// <summary>
    /// Optional pitch shift in semitones applied after the McAdams formant transform (separate
    /// phase-vocoder/WSOLA stage). Default <c>0</c> (off) — the McAdams formant shift alone removes the
    /// voiceprint; pitch shift is an extra knob, not required. See ADR-0036 §Decision 5.
    /// </summary>
    public float PitchSemitones { get; init; } = 0f;
}
