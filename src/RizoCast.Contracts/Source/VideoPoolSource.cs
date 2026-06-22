using System.Text.Json.Serialization;

namespace RizoCast.Contracts.Source;

/// <summary>
/// Closed discriminator for video pool sources (<c>videoSources[].kind</c>). Video and audio
/// kind sets are disjoint by design — the split <c>videoSources[]</c>/<c>audioSources[]</c> pools
/// let every consumer stay side-specific and never re-discriminate video vs audio
/// (<see href="../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057 (a)</see>).
/// Real kinds reuse the Phase 8/9 addressing taxonomy (ADR-0038/0039/0040);
/// <see cref="TestVideo"/> replaces the deleted node-global test mode (ADR-0057 (b)).
/// Explicit <c>[JsonConverter]</c> (like <see cref="SourceType"/>) keeps the wire token stable
/// independent of the context-level converter (no silent kind substitution).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<VideoSourceKind>))]
public enum VideoSourceKind
{
    /// <summary>Local capture hardware addressed by a DeviceMonitor structured ID (<c>mf:</c>/<c>ds:</c>/<c>dlb:</c>) in <see cref="VideoPoolSource.DeviceId"/>. Mirrors <see cref="SourceType.LocalCapture"/>.</summary>
    [JsonStringEnumMemberName("local-capture")]
    LocalCapture = 0,

    /// <summary>External RTSP IP camera, URL-addressed via <see cref="VideoPoolSource.IpCamera"/>. Mirrors <see cref="SourceType.IpCamera"/> (ADR-0038/0039).</summary>
    [JsonStringEnumMemberName("ipcamera")]
    IpCamera = 1,

    /// <summary>Desktop / screen capture via <c>d3d11screencapturesrc</c>, addressed by <see cref="VideoPoolSource.Desktop"/>. Mirrors <see cref="SourceType.Desktop"/> (ADR-0040).</summary>
    [JsonStringEnumMemberName("desktop")]
    Desktop = 2,

    /// <summary>Synthetic <c>videotestsrc</c> source carrying its own profile in <see cref="VideoPoolSource.TestVideo"/>.
    /// Always runnable (no hardware). Emits a CLEAN pattern — diagnostics are device-level instrumentation (ADR-0057 (b)/(c)).</summary>
    [JsonStringEnumMemberName("test-video")]
    TestVideo = 3,
}

/// <summary>
/// Synthetic video source profile: the <c>videotestsrc</c> bin is pinned to this raw format
/// (width/height/frameRate/pixelFormat). Honoured only when the owning source's
/// <see cref="VideoPoolSource.Kind"/> is <see cref="VideoSourceKind.TestVideo"/>. Each test source
/// carries its OWN shape, so differently-shaped synthetic feeds may coexist and mix with real
/// hardware in one virtual device
/// (<see href="../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057 (b)</see>).
/// </summary>
public sealed record TestVideoConfig
{
    /// <summary>Raw shape the <c>videotestsrc</c> capsfilter pins. Seeded from
    /// <see cref="TestSourceDefaults.Video"/> (1280×720 @ 30/1 NV12) by the UI add-flow.</summary>
    public required VideoFormat Video { get; init; }
}

/// <summary>
/// One entry in the video pool (<c>videoSources[]</c> on <see cref="SourceConfig"/>),
/// discriminated by <see cref="Kind"/>
/// (<see href="../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057 (a)</see>).
/// Flat (not nested-per-kind) by design — only the field(s) meaningful for the given
/// <see cref="Kind"/> are honoured; the rest are ignored.
///
/// <para>
/// <b>Identity rules (ADR-0057 (g)):</b> <see cref="Id"/> is internal, auto-generated on add;
/// <see cref="Name"/> is resolved from the hardware map at add time — the operator never types
/// either. Duplicate hardware is UI-enforced (add-picker only offers hardware not already pooled);
/// per <see href="../../../docs/adr/0010-no-config-validation-trust-operator.md">ADR-0010</see> the
/// server does NOT validate uniqueness — a hand-edited duplicate is the operator's responsibility.
/// </para>
/// </summary>
public sealed record VideoPoolSource
{
    /// <summary>Internal stable pool-local identifier referenced by
    /// <see cref="VirtualDevice.VideoSourceIds"/>. Auto-generated short slug (UI convention
    /// <c>vs-</c> + 4 hex; contract does not rely on the prefix), never operator-typed (ADR-0057 (g)).
    /// Exists because test sources have no deviceId and ipcamera is keyed by a long free-form URL.
    /// Unique within the video pool; an unresolved reference surfaces as
    /// <see cref="Errors.ErrorCodes.ViewSourceUnresolved"/> at device runnability.</summary>
    public required string Id { get; init; }

    /// <summary>Display name resolved from the hardware map at add time — device enumeration
    /// name for <see cref="VideoSourceKind.LocalCapture"/>, monitor name for
    /// <see cref="VideoSourceKind.Desktop"/>, <c>host[:port]/path</c> derived from the URL for
    /// <see cref="VideoSourceKind.IpCamera"/>, auto <c>"Test video N"</c> for
    /// <see cref="VideoSourceKind.TestVideo"/>. Never typed by the operator (ADR-0057 (g)).</summary>
    public required string Name { get; init; }

    /// <summary>Source discriminator. Selects which addressing/format fields below are meaningful (ADR-0057 (a)).</summary>
    public required VideoSourceKind Kind { get; init; }

    /// <summary>Structured device ID for <see cref="VideoSourceKind.LocalCapture"/>
    /// (<c>mf:</c>/<c>ds:</c>/<c>dlb:</c>). Null/empty = not yet configured (runnability rejects).
    /// Ignored for the other kinds.</summary>
    public string? DeviceId { get; init; }

    /// <summary>External RTSP camera addressing — honoured only when <see cref="Kind"/> is
    /// <see cref="VideoSourceKind.IpCamera"/>. Codec facts come from the camera's RTSP <c>DESCRIBE</c>,
    /// never this block (CLAUDE.md §Control vs media plane). Reuses the Phase 8 <see cref="IpCameraConfig"/> verbatim.</summary>
    public IpCameraConfig? IpCamera { get; init; }

    /// <summary>Desktop / screen-capture addressing — honoured only when <see cref="Kind"/> is
    /// <see cref="VideoSourceKind.Desktop"/>. Carries the monitor index + frame rate (native resolution
    /// resolved at runtime). Reuses the Phase 9 <see cref="DesktopCaptureConfig"/> verbatim (ADR-0040).</summary>
    public DesktopCaptureConfig? Desktop { get; init; }

    /// <summary>Capture format for <see cref="VideoSourceKind.LocalCapture"/> (and the ip-camera
    /// decode-mode re-pin target). Null = not yet configured. Ignored for
    /// <see cref="VideoSourceKind.Desktop"/> (native resolution) and <see cref="VideoSourceKind.TestVideo"/>
    /// (shape lives in <see cref="TestVideo"/>). Reuses <see cref="VideoFormat"/> verbatim.</summary>
    public VideoFormat? VideoFormat { get; init; }

    /// <summary>Synthetic-source profile — honoured only when <see cref="Kind"/> is
    /// <see cref="VideoSourceKind.TestVideo"/>. Null on a test-video source = not runnable (ADR-0057 (b)).</summary>
    public TestVideoConfig? TestVideo { get; init; }
}
