using System.Text.Json.Serialization;

namespace RizoCast.Contracts.Source;

/// <summary>
/// Video codec of a virtual device's output lane (<c>devices[].video.codec</c>). Independent of
/// the audio codec per device — any combination is valid. Element implementing each codec stays
/// node-global on <see cref="EncoderConfig"/>; codec priorities follow ADR-0004. See
/// <see href="../adr/0057-split-source-pools-per-device-processing.md">ADR-0057 (f)</see>.
/// Closed enum: silent codec substitution forbidden (CLAUDE.md §Fail fast).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeviceVideoCodec>))]
public enum DeviceVideoCodec
{
    /// <summary>AV1 video — architectural primary (ADR-0004). Element from <see cref="EncoderConfig.Av1"/>.</summary>
    [JsonStringEnumMemberName("av1")]
    Av1 = 0,

    /// <summary>H.264 video — compatibility fallback (ADR-0004). Element from <see cref="EncoderConfig.H264"/>.</summary>
    [JsonStringEnumMemberName("h264")]
    H264 = 1,
}

/// <summary>
/// Audio codec of a virtual device's output lane (<c>devices[].audio.codec</c>), independent of
/// the video lane (ADR-0057 (f)). Audio always encodes at the constant 48 kHz working rate
/// (ADR-0051 / ADR-0053 as amended by ADR-0057). Closed enum: silent codec substitution is
/// forbidden (CLAUDE.md §Fail fast).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeviceAudioCodec>))]
public enum DeviceAudioCodec
{
    /// <summary>Opus audio — architectural primary (ADR-0004). Element from <see cref="EncoderConfig.Opus"/>.</summary>
    [JsonStringEnumMemberName("opus")]
    Opus = 0,

    /// <summary>AAC audio — compatibility fallback (ADR-0004). Element from <see cref="EncoderConfig.Aac"/>.</summary>
    [JsonStringEnumMemberName("aac")]
    Aac = 1,
}

/// <summary>
/// Authentication mode for the Source HTTP/RTSP surface. Only <see cref="Disabled"/> is accepted;
/// future modes added explicitly via a new ADR, never as a silent default.
/// </summary>
public enum AuthMode
{
    /// <summary>No authentication. The only valid value in Phase 1 — CLAUDE.md §Architectural invariants ("Auth/TLS — placeholders only").</summary>
    [JsonStringEnumMemberName("disabled")]
    Disabled,
}

/// <summary>
/// RTSP client credential mode for the published mount point. Closed enum because the
/// behavioural difference between modes is significant (basic-auth requires a username +
/// secret reference; anonymous skips the WWW-Authenticate handshake).
/// </summary>
public enum CredentialsMode
{
    /// <summary>No credentials required. RTSP clients connect directly.</summary>
    [JsonStringEnumMemberName("anonymous")]
    Anonymous,

    /// <summary>Basic auth. <see cref="RtspCredentials.Username"/> + <see cref="RtspCredentials.Password"/> required.</summary>
    [JsonStringEnumMemberName("basic")]
    Basic,
}

/// <summary>
/// Captured video pixel bit depth (<c>capture.video.format</c>). Serializes as the underlying
/// integer to match contracts.md (<c>"bitDepth": 8</c>) via a property-level converter that
/// overrides the global string-enum converter.
/// </summary>
[JsonConverter(typeof(JsonNumberEnumConverter<VideoBitDepth>))]
public enum VideoBitDepth
{
    /// <summary>Standard-dynamic-range 8-bit. The default for consumer webcams.</summary>
    Eight = 8,

    /// <summary>10-bit. HDR-ready pipelines + some pro capture devices (DeckLink 4K formats).</summary>
    Ten = 10,

    /// <summary>12-bit. Rare; only DeckLink in our tested set produces this.</summary>
    Twelve = 12,
}

/// <summary>
/// PCM sample format for captured audio. Closed enum: only formats supported by
/// <c>wasapi2src</c>/<c>asiosrc</c> and the raw-PCM preview path. Big-endian omitted — every
/// supported Windows capture device produces little-endian.
/// </summary>
public enum SampleFormat
{
    /// <summary>Signed 16-bit little-endian. The default for nearly every consumer mic; tightest payload.</summary>
    [JsonStringEnumMemberName("S16LE")]
    S16Le,

    /// <summary>Signed 24-bit packed little-endian. Pro audio interfaces.</summary>
    [JsonStringEnumMemberName("S24LE")]
    S24Le,

    /// <summary>Signed 32-bit little-endian. Some DeckLink ingest formats and high-resolution capture.</summary>
    [JsonStringEnumMemberName("S32LE")]
    S32Le,

    /// <summary>32-bit float little-endian. ASIO with float-mode buffers.</summary>
    [JsonStringEnumMemberName("F32LE")]
    F32Le,
}

/// <summary>
/// Audio layouts shaped <c>"NxC"</c>: <c>N</c> logical tracks × <c>C</c> channels per track
/// (total = <c>N*C</c>). Fixed set per <see href="../adr/0009-audio-layout-enum-with-cyclic-fill.md">ADR-0009</see>;
/// cyclic channel fill (<c>target[i] = source[i mod sourceChannelCount]</c>, see
/// <see cref="AudioLayoutExtensions.CyclicFill"/>). Source-side contract use retired by
/// <see href="../adr/0057-split-source-pools-per-device-processing.md">ADR-0057 (i)</see>; retained
/// for integration-test ConfigBuilder and the channel-mask helpers used by pipeline construction.
/// </summary>
public enum AudioLayout
{
    [JsonStringEnumMemberName("1x1")] OneByOne,
    [JsonStringEnumMemberName("1x2")] OneByTwo,
    [JsonStringEnumMemberName("1x3")] OneByThree,
    [JsonStringEnumMemberName("1x4")] OneByFour,
    [JsonStringEnumMemberName("1x5")] OneByFive,
    [JsonStringEnumMemberName("1x6")] OneBySix,
    [JsonStringEnumMemberName("1x8")] OneByEight,
    [JsonStringEnumMemberName("2x4")] TwoByFour,
    [JsonStringEnumMemberName("2x5")] TwoByFive,
    [JsonStringEnumMemberName("2x6")] TwoBySix,
    [JsonStringEnumMemberName("2x8")] TwoByEight,
    [JsonStringEnumMemberName("3x4")] ThreeByFour,
    [JsonStringEnumMemberName("3x5")] ThreeByFive,
    [JsonStringEnumMemberName("4x4")] FourByFour,
    [JsonStringEnumMemberName("4x5")] FourByFive,
    [JsonStringEnumMemberName("4x8")] FourByEight,
    [JsonStringEnumMemberName("8x8")] EightByEight,
}

/// <summary>
/// Video capture-device driver kind (catalog DTO <c>video.devices[].kind</c>). Mirrored by the
/// <see cref="VideoDevice.Id"/> prefix (<c>mf:</c>/<c>ds:</c>/<c>dlb:</c>) and drives source-element
/// selection (<c>mediafoundationsrc</c>/<c>ksvideosrc</c>/<c>decklinkvideosrc</c>) — never an open-coded device name.
/// </summary>
public enum VideoDeviceKind
{
    /// <summary>Windows Media Foundation. Default path for consumer USB cameras on Windows 10/11.</summary>
    [JsonStringEnumMemberName("mediaFoundation")]
    MediaFoundation,

    /// <summary>Legacy DirectShow. Some pro/industrial cameras only expose this driver path.</summary>
    [JsonStringEnumMemberName("directShow")]
    DirectShow,

    /// <summary>Blackmagic DeckLink SDI/HDMI capture cards. Requires the DeckLink GStreamer plugin in the runtime bundle.</summary>
    [JsonStringEnumMemberName("decklink")]
    Decklink,
}

/// <summary>
/// Capture-device driver kind for audio sources. Same role as <see cref="VideoDeviceKind"/>
/// for the video side.
/// </summary>
public enum AudioDeviceKind
{
    /// <summary>WASAPI shared/exclusive mode via GStreamer's <c>wasapi2src</c>. Default for built-in mics, USB mics.</summary>
    [JsonStringEnumMemberName("wasapi2")]
    Wasapi2,

    /// <summary>ASIO via GStreamer's ASIO plugin. Pro audio interfaces — lower latency and higher channel counts than WASAPI.</summary>
    [JsonStringEnumMemberName("asio")]
    Asio,

    /// <summary>DeckLink embedded audio over SDI/HDMI. Paired with the corresponding <see cref="VideoDeviceKind.Decklink"/> device.</summary>
    [JsonStringEnumMemberName("decklink")]
    Decklink,
}

/// <summary>
/// Face detector backend for confidentiality mode (<see cref="ConfidentialityConfig.Detector"/>).
/// Closed enum: no silent detector swap (CLAUDE.md §Fail fast). Both backends are CPU-only and load
/// their model from <c>AppContext.BaseDirectory</c>; neither ships in the OpenCvSharp NuGet, so the
/// bundle must carry the asset (<see href="../adr/0035-source-confidentiality-face-blur.md">ADR-0035</see>).
/// </summary>
public enum FaceDetector
{
    /// <summary>
    /// YuNet compact DNN (<c>OpenCvSharp.FaceDetectorYN</c>, OpenCV Zoo <c>face_detection_yunet</c>
    /// ONNX). Default — better recall on rotated/partial faces than Haar. Model redistribution
    /// license must be cleared before shipping as default (ADR-0035 §Consequences).
    /// </summary>
    [JsonStringEnumMemberName("yunet")]
    YuNet,

    /// <summary>
    /// Haar cascade (<c>OpenCvSharp.CascadeClassifier</c>, <c>haarcascade_frontalface_default.xml</c>).
    /// Fallback — frontal-only, more false positives, but tiny and dependency-light.
    /// </summary>
    [JsonStringEnumMemberName("haar")]
    Haar,
}

/// <summary>
/// Obscuring method applied to each detected face region in confidentiality mode
/// (<see cref="ConfidentialityConfig.Method"/>). Closed enum; both operate on the full-resolution
/// frame over the (margin-expanded) detected boxes. See
/// <see href="../adr/0035-source-confidentiality-face-blur.md">ADR-0035</see>.
/// </summary>
public enum BlurMethod
{
    /// <summary>Gaussian blur over the box ROI. <see cref="ConfidentialityConfig.KernelSize"/> is the (odd) kernel size.</summary>
    [JsonStringEnumMemberName("gaussian")]
    Gaussian,

    /// <summary>Pixelate (mosaic) the box ROI by downscaling then nearest-neighbour upscaling. <see cref="ConfidentialityConfig.KernelSize"/> is the block size.</summary>
    [JsonStringEnumMemberName("pixelate")]
    Pixelate,
}

/// <summary>
/// Voice-anonymization strategy for audio privacy mode (<see cref="AudioPrivacyConfig.Method"/>).
/// Closed enum: no silent strategy swap (CLAUDE.md §Fail fast). Only <see cref="McAdams"/> is
/// implemented today; a phase-vocoder variant is reserved in
/// <see href="../adr/0036-source-audio-privacy-voice-anonymization.md">ADR-0036 §Alternatives</see>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<VoiceAnonymizationMethod>))]
public enum VoiceAnonymizationMethod
{
    /// <summary>
    /// Randomized McAdams-coefficient formant/pitch transform (default; VoicePrivacy 2022 B2-style,
    /// arXiv:2011.01130). Per-frame LPC analysis → complex-pole phase raised to power α → resynthesis;
    /// α is randomized per session so there is no fixed inverse parameter (ADR-0036 §Decision 5).
    /// </summary>
    [JsonStringEnumMemberName("mcadams")]
    McAdams,
}

/// <summary>
/// Encoder implementation kind reported in the codec map. Informational only — the operator picks
/// <see cref="EncoderEntry.Element"/> directly; no silent hardware↔software substitution (CLAUDE.md §Fail fast).
/// </summary>
public enum EncoderKind
{
    /// <summary>Vendor-specific hardware encoder (NVENC, QSV, Media Foundation H.264). Lower CPU but vendor-coupled.</summary>
    [JsonStringEnumMemberName("hardware")]
    Hardware,

    /// <summary>CPU-based encoder (<c>x264enc</c>, <c>rav1enc</c>, <c>opusenc</c>, <c>avenc_aac</c>, <c>fdkaacenc</c>). Portable but heavier.</summary>
    [JsonStringEnumMemberName("software")]
    Software,
}

/// <summary>
/// Certificate source format for <see cref="TlsConfig"/>. Closed enum — see
/// <see href="../../../docs/adr/0037-tls-for-http-ws-rtsp-surfaces.md">ADR-0037</see>; silent
/// kind-substitution forbidden (CLAUDE.md §Fail fast).
/// </summary>
public enum TlsCertKind
{
    /// <summary>Single PKCS#12 / .pfx file + optional password via secret-ref. Loaded by X509CertificateLoader.LoadPkcs12FromFile (Kestrel) / converted to PEM for the native RTSP path.</summary>
    [JsonStringEnumMemberName("pfx")]
    Pfx,

    /// <summary>PEM certificate-chain + separate PEM private-key file. Loaded by X509Certificate2.CreateFromPemFile (Kestrel) / g_tls_certificate_new_from_pem (RTSP).</summary>
    [JsonStringEnumMemberName("pem")]
    Pem,
}

/// <summary>
/// Video source kind — typed discriminator over the producer's capture origin
/// (<c>capture.video.sourceType</c>). Closed enum: no silent swap (CLAUDE.md §Fail fast). See
/// <see href="../../../docs/adr/0038-generalized-video-sourcetype-taxonomy.md">ADR-0038</see>.
/// Explicit <c>[JsonConverter]</c> keeps the wire token stable independent of the context-level
/// converter. The Phase 10 pool discriminator is <see cref="VideoSourceKind"/> (ADR-0057);
/// <see cref="SourceType"/> is retained for desktop wiring in <c>CaptureSourceFactory</c> — new
/// consumer code uses <see cref="VideoSourceKind"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<SourceType>))]
public enum SourceType
{
    /// <summary>
    /// Local capture hardware addressed by a DeviceMonitor structured ID (<c>mf:</c>/<c>ds:</c>/<c>dlb:</c>).
    /// Default value so a missing <c>sourceType</c> field deserializes as local capture (forward-default,
    /// not a backward-compat alias; ADR-0038).
    /// </summary>
    [JsonStringEnumMemberName("local-capture")]
    LocalCapture = 0,

    /// <summary>
    /// External RTSP IP camera, URL-addressed rather than DeviceMonitor-enumerable. Codec facts come
    /// from the camera's RTSP <c>DESCRIBE</c>, never config (CLAUDE.md §Control vs media plane); config
    /// carries only addressing via <see cref="IpCameraConfig"/>. Phase 8, ADR-0038.
    /// </summary>
    [JsonStringEnumMemberName("ipcamera")]
    IpCamera = 1,

    /// <summary>
    /// Desktop / screen-capture source via <c>d3d11screencapturesrc</c> — addressed by monitor index +
    /// optional crop region (free-form like IP-camera, ADR-0038). Raw frames flow through the standard
    /// producer head (preview / face-blur / overlay / re-encode all work). Phase 9,
    /// <see href="../../../docs/adr/0040-windows-screen-capture-element-and-addressing.md">ADR-0040</see>;
    /// addressing via <see cref="DesktopCaptureConfig"/>.
    /// </summary>
    [JsonStringEnumMemberName("desktop")]
    Desktop = 2,
}

/// <summary>
/// IP-camera ingest strategy (<c>capture.video.ipCamera.mode</c>). Closed enum; the producer
/// never silently swaps modes (CLAUDE.md §Fail fast). See
/// <see href="../../../docs/adr/0039-ip-camera-ingest-dual-mode.md">ADR-0039</see>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<IpCameraMode>))]
public enum IpCameraMode
{
    /// <summary>
    /// Retransmit the camera's already-encoded RTSP video+audio without decoding (separate RTSP-mount
    /// factory). No raw frames on the Source, so preview / face-blur / voice-anonymizer / overlay are
    /// unavailable. Default (ADR-0039).
    /// </summary>
    [JsonStringEnumMemberName("passthrough")]
    Passthrough = 0,

    /// <summary>
    /// Decode the camera's video to raw → standard producer head, enabling the full raw path
    /// (preview / face-blur / overlay / re-encode) like local capture. Camera audio is ignored
    /// (raw path is video-only). ADR-0039.
    /// </summary>
    [JsonStringEnumMemberName("decode")]
    Decode = 1,
}

/// <summary>
/// Lower transport for the RTSP connection to an IP camera (<c>capture.video.ipCamera.transport</c>).
/// Closed enum, TCP-only → <c>rtspsrc protocols=tcp</c>. UDP omitted: interleaved TCP is the reliable
/// default across NAT / lossy Wi-Fi (mirrors the RTSPS TCP-only stance of ADR-0019). See
/// <see href="../../../docs/adr/0038-generalized-video-sourcetype-taxonomy.md">ADR-0038</see>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<IpCameraTransport>))]
public enum IpCameraTransport
{
    /// <summary>Force RTSP-over-TCP (interleaved). Default — maps to <c>rtspsrc protocols=tcp</c>.</summary>
    [JsonStringEnumMemberName("tcp")]
    Tcp = 0,
}
