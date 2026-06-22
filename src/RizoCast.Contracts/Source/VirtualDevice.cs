using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RizoCast.Contracts.Source;

/// <summary>
/// Grid layout of a <see cref="VirtualDevice"/>'s composited canvas. <b>Computed, never stored</b> —
/// derived from <c>videoSourceIds.Count</c> via <see cref="VirtualDeviceLayout.ComputedLayout"/>,
/// surfaced read-only in <c>GET /api/devices</c> (ADR-0057 (e)). Explicit <c>[JsonConverter]</c>
/// keeps the wire token stable independent of the context-level converter.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ViewLayout>))]
public enum ViewLayout
{
    /// <summary>Single full-canvas cell (quadrant 0 only). Derived from 1 video source.</summary>
    [JsonStringEnumMemberName("1-up")]
    OneUp = 0,

    /// <summary>Two side-by-side cells (quadrants 0..1, each half-width full-height). Derived from 2 video sources.</summary>
    [JsonStringEnumMemberName("2-up")]
    TwoUp = 1,

    /// <summary>2×2 grid (quadrants 0..3). Derived from 3..4 video sources; with 3 the fourth quadrant stays background-black.</summary>
    [JsonStringEnumMemberName("2x2")]
    TwoByTwo = 2,
}

/// <summary>
/// Derives the computed <see cref="ViewLayout"/> from the video source count (ADR-0057 (e)); the
/// index in <see cref="VirtualDevice.VideoSourceIds"/> = quadrant. The former explicit
/// <c>layout</c>/<c>quadrant</c> fields were redundant and an error surface (duplicate/out-of-range
/// quadrants can't exist in an ordered list).
/// </summary>
public static class VirtualDeviceLayout
{
    /// <summary>Computed layout for <paramref name="videoSourceCount"/> sources:
    /// 1 → <see cref="ViewLayout.OneUp"/>, 2 → <see cref="ViewLayout.TwoUp"/>, 3..4 →
    /// <see cref="ViewLayout.TwoByTwo"/> (with 3 the fourth quadrant stays background-black).
    /// 0 is reached only for audio-only devices
    /// (<see href="../../../docs/adr/0058-audio-only-virtual-device.md">ADR-0058</see>), which never
    /// derive video geometry — the launch builder skips the video lane, so this method is not called
    /// with 0 in any visible path.</summary>
    public static ViewLayout ComputedLayout(int videoSourceCount) => videoSourceCount switch
    {
        1 => ViewLayout.OneUp,
        2 => ViewLayout.TwoUp,
        // 3..4 → 2x2. 0 is reachable only for an audio-only device (ADR-0058), which never derives
        // video geometry; >4 is rejected by CheckDeviceRunnability before any caller reaches here.
        _ => ViewLayout.TwoByTwo,
    };
}

/// <summary>
/// Per-device video output settings (<c>devices[].video</c>): codec, bitrate, frame rate, encoder
/// GOP — independent of the audio lane (any video/audio codec combination is valid). The GStreamer
/// element implementing the codec stays node-global on <see cref="EncoderConfig"/> (ADR-0057 (f)).
/// Not validated at save (ADR-0010).
/// </summary>
public sealed record DeviceVideoSettings
{
    /// <summary>Video codec of the device output — any mix with <see cref="DeviceAudioSettings.Codec"/> is valid (ADR-0057 (f)).</summary>
    public required DeviceVideoCodec Codec { get; init; }

    /// <summary>Target video bitrate (kbps) for the composited output.</summary>
    public required int BitrateKbps { get; init; }

    /// <summary>Output frame rate as an INTEGER fps pinned on the device compositor (UI presets
    /// 15/24/25/30/50/60; the pipeline builds the <c>N/1</c> caps fraction internally). Fractional
    /// NTSC rates are out of scope; the contract accepts any positive int per ADR-0010.</summary>
    public required int FrameRateFps { get; init; }

    /// <summary>Per-device encoder keyframe interval in seconds. Default 1.6 per the ADR-0029
    /// LL-DASH segment-cadence alignment — deviating affects Receiver LL-DASH latency if this
    /// mount feeds it (the UI hints this).</summary>
    public required double GopSeconds { get; init; }
}

/// <summary>
/// Per-device audio output settings (<c>devices[].audio</c>): codec + bitrate + output sample rate,
/// independent of the video lane (ADR-0057 (f)). The pipeline's internal working rate stays a constant
/// 48 kHz (ADR-0053 / ADR-0057 (f) — producer resample, fan-out, voice-anon and burst all run there);
/// <see cref="SampleRate"/> is the rate the device's encoder re-samples to just before encoding
/// (<see href="../../../docs/adr/0068-per-device-audio-output-sample-rate.md">ADR-0068</see>).
/// Not validated at save (ADR-0010).
/// </summary>
public sealed record DeviceAudioSettings
{
    /// <summary>Audio codec of the device output — any mix with <see cref="DeviceVideoSettings.Codec"/> is valid (ADR-0057 (f)).</summary>
    public required DeviceAudioCodec Codec { get; init; }

    /// <summary>Target audio bitrate (kbps) for the device's audio tracks.</summary>
    public required int BitrateKbps { get; init; }

    /// <summary>Output sample rate (Hz) the device's audio encoder encodes at (ADR-0068). For AAC this is
    /// operator-chosen (UI presets 8000/16000/22050/32000/44100/48000); the encoder feed resamples the
    /// 48 kHz working rate to it. For <see cref="DeviceAudioCodec.Opus"/> this field is IGNORED — the
    /// launch builder forces 48000 (ADR-0051: Opus's RTP/CMAF clock is fixed at 48 kHz, a mismatch
    /// silently breaks DASH audio), and the UI locks the control. Not validated at save (ADR-0010); an
    /// unsupported rate faults the encoder at <c>runtime/start</c>, never silently.</summary>
    public required int SampleRate { get; init; }
}

/// <summary>
/// Composited canvas size of a <see cref="VirtualDevice"/> (<c>devices[].output</c>). Canvas
/// size ONLY — codec/bitrate/fps moved to <see cref="DeviceVideoSettings"/> in the Phase 10
/// rework (ADR-0057 (f)). Not validated at save (ADR-0010).
/// </summary>
public sealed record DeviceOutput
{
    /// <summary>Composited canvas pixel width.</summary>
    public required int Width { get; init; }

    /// <summary>Composited canvas pixel height.</summary>
    public required int Height { get; init; }
}

/// <summary>
/// Per-device output processing (ADR-0057 (c)): applied post-compositor / pre-encode on the device
/// composition pipeline, NOT in the producers. Null block or null member = stage off. Bridge
/// mechanics unchanged from their ADRs (fresh <c>Gst.Buffer</c>, no in-place mutation); only the
/// insertion point moved — video <c>compositor → face blur (ADR-0035) → overlay → encoder</c>;
/// audio <c>track → voice-anon (ADR-0036) → burst mix (ADR-0056, track 0 only) → encoder</c>.
/// Privacy is a property of the DEVICE OUTPUT, not the source — one source may feed a blurred and an
/// unblurred device at once; processing is source-kind-agnostic and the desktop-blur restriction is
/// lifted (cost bounded by the output canvas).
///
/// <para>
/// <b>INVARIANT — keep this and its nested records SCALAR-ONLY.</b> Per-device RTSP recycle diffing
/// (<c>RtspServerHost.DevicesEqual</c>) relies on record <c>Equals</c> being structural for the whole
/// processing block. Record equality is structural only while every field is a scalar/enum/nested
/// scalar-record; adding an <c>IReadOnlyList</c>/array/dictionary here (or to
/// <see cref="ConfidentialityConfig"/>/<see cref="AudioPrivacyConfig"/>/<see cref="InstrumentationConfig"/>)
/// silently switches that field to REFERENCE comparison, making every config save recycle ALL device
/// mounts (kicking all clients — the gate-critical isolation breaks with no compile error). If a
/// collection is ever needed, also extend <c>DevicesEqual</c> to compare it element-wise.
/// </para>
/// </summary>
public sealed record DeviceProcessingConfig
{
    /// <summary>Face blur on the composited canvas (ADR-0035 mechanics, device-anchored per ADR-0057 (c)). Null = off.</summary>
    public ConfidentialityConfig? Confidentiality { get; init; }

    /// <summary>Voice anonymization per audio track (ADR-0036 mechanics, device-anchored per ADR-0057 (c)). Null = off.</summary>
    public AudioPrivacyConfig? AudioPrivacy { get; init; }

    /// <summary>Diagnostic overlay (timeoverlay/clockoverlay, applied AFTER blur so timestamps are never
    /// blurred) + audio burst (ADR-0056 bridge in track 0 only). Null = off. Applies regardless of source
    /// kinds — test sources emit clean patterns (ADR-0057 (b)/(c)).</summary>
    public InstrumentationConfig? Instrumentation { get; init; }
}

/// <summary>
/// A virtual device (<c>devices[]</c> on <see cref="SourceConfig"/>): an ordered set of 0..4 video
/// pool sources composited into a derived grid, plus concatenated audio from ordered audio pool
/// sources, processed (optional <see cref="Processing"/>) and re-encoded at per-device settings,
/// published at its own RTSP mount. May be audio-only (0 video, ≥1 audio) or video-only (≥1 video,
/// 0 audio) — floor is ≥1 of {video, audio} (ADR-0058). One Source exposes MANY mounts, one per
/// device (ADR-0044); in-process raw fan-out feeds the per-device compositor (ADR-0043); ordered
/// source ids + per-device codec settings replace the old cells/layout/preset (ADR-0057).
///
/// <para>
/// <b>No save-time validation</b> (ADR-0010). Structural runnability (≥1 of {video, audio}; video
/// 1..4 when present per ADR-0058; ids resolve, constituents runnable, encoder elements selected)
/// is checked at runtime by <see cref="SourceConfigRunnability.CheckDeviceRunnability"/>.
/// </para>
/// </summary>
public sealed record VirtualDevice
{
    /// <summary>Device name — the middle RTSP mount segment <c>/&lt;prefix&gt;/&lt;name&gt;/&lt;suffix&gt;</c>
    /// (see <see cref="MountPath"/>). Expected pattern <c>^[a-zA-Z0-9._-]{1,32}$</c> (the dot is allowed —
    /// dotted device names like <c>media.amp</c> are a valid operator convention and carry no special
    /// meaning in the mount path); not validated at save
    /// (ADR-0010). Duplicate full mount paths across devices collide at mount time →
    /// <see cref="Errors.ErrorCodes.DeviceMountConflict"/>.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// Stable internal device identifier — <c>dev-</c> + 4 lowercase hex (e.g. <c>dev-a1b2</c>), unique
    /// within the config. The UI addresses edit/delete targets by this id (not array index) so live
    /// cross-tab config updates can't hit the wrong row; <see cref="Name"/> stays the RTSP mount
    /// segment and display label. NOT part of any mount path (Receiver resolves by name, ADR-0044).
    /// Nullable on the wire so legacy <c>source.config.json</c> files still deserialize; the config
    /// store (<see cref="Config.SourceConfigStore"/>) mints any missing id on load, so every snapshot
    /// the UI sees carries one. See ADR-0065.
    /// </summary>
    public string? Id { get; init; }

    /// <summary>Optional leading mount-path segment, replacing the default <c>devices</c>
    /// (<see cref="MountPath"/>). <c>null</c> (never set) ⇒ <c>devices</c> (preserves the historical
    /// <c>/devices/&lt;name&gt;</c> path); an <b>explicit empty string</b> ⇒ NO leading segment
    /// (path <c>/&lt;name&gt;</c>) so the operator can remove the prefix entirely. Lets each device
    /// mount at its own path. Not validated at save (ADR-0010); surrounding slashes are trimmed by
    /// the builder.</summary>
    public string? MountPrefix { get; init; }

    /// <summary>Optional trailing mount-path segment appended after the name (<see cref="MountPath"/>).
    /// Null/blank ⇒ omitted (no trailing segment). Not validated at save (ADR-0010); surrounding slashes
    /// are trimmed by the builder.</summary>
    public string? MountSuffix { get; init; }

    /// <summary>The device's full RTSP mount path, the single source of truth for both the Source mount
    /// (<c>RtspMountTable.MountPathFor</c>) and the <c>GET /api/devices</c> DTO the Receiver resolves
    /// against (ADR-0044). Joins the non-empty segments <c>[prefix|"devices", name, suffix?]</c> with
    /// <c>/</c>: e.g. <c>/devices/main-1</c> (no prefix/suffix), <c>/cams/main-1/hd</c>
    /// (prefix=<c>cams</c>, suffix=<c>hd</c>). Computed, never stored.</summary>
    public string MountPath() => VirtualDeviceMount.Build(MountPrefix, Name, MountSuffix);

    /// <summary>Ordered <see cref="VideoPoolSource.Id"/> list (0..4 entries) — replaces the deleted
    /// <c>layout</c> + <c>cells[]</c>: list index = quadrant, layout derives from the count via
    /// <see cref="VirtualDeviceLayout.ComputedLayout"/> (ADR-0057 (e)). 0 entries is valid <b>iff</b>
    /// <see cref="AudioSourceIds"/> is non-empty → audio-only device
    /// (<see href="../../../docs/adr/0058-audio-only-virtual-device.md">ADR-0058</see>: no compositor,
    /// audio takes pay0). When present (1..4) it drives the computed layout.</summary>
    public required IReadOnlyList<string> VideoSourceIds { get; init; }

    /// <summary>Ordered <see cref="AudioPoolSource.Id"/> list whose channels are concatenated into the
    /// device's audio tracks (channel order = list order, chunked into ≤4-ch <c>1×C</c> tracks per
    /// ADR-0043). Includes <see cref="AudioSourceKind.TestAudio"/> entries — renamed from the deleted
    /// <c>audioMicSourceIds</c> (ADR-0057 (e)). May be empty (video-only device); must be ≥1 when
    /// <see cref="VideoSourceIds"/> is empty (audio-only device, ADR-0058).</summary>
    public required IReadOnlyList<string> AudioSourceIds { get; init; }

    /// <summary>Per-device video codec/bitrate/fps/GOP settings (ADR-0057 (f)). Structurally required on
    /// every device, but ignored by the launch builder when <see cref="VideoSourceIds"/> is empty — an
    /// audio-only device carries no video lane to encode (ADR-0058).</summary>
    public required DeviceVideoSettings Video { get; init; }

    /// <summary>Per-device audio codec/bitrate settings (ADR-0057 (f)). Structurally required on every
    /// device, but ignored by the launch builder when <see cref="AudioSourceIds"/> is empty — a
    /// video-only device carries no audio lane to encode (symmetric to the audio-only case, ADR-0058).</summary>
    public required DeviceAudioSettings Audio { get; init; }

    /// <summary>Composited canvas size (W×H only — fps/codec live in <see cref="Video"/>).</summary>
    public required DeviceOutput Output { get; init; }

    /// <summary>Optional per-device output processing (blur / voice-anon / instrumentation),
    /// applied post-composition pre-encode (ADR-0057 (c)). Null = all stages off.</summary>
    public DeviceProcessingConfig? Processing { get; init; }
}

/// <summary>
/// Single source of truth for a virtual device's RTSP mount path (ADR-0044). Both the Source mount
/// (<c>RtspMountTable.MountPathFor</c>) and the <c>GET /api/devices</c> DTO build the path through
/// here so they can never diverge. The path is <c>/&lt;prefix&gt;/&lt;name&gt;/&lt;suffix&gt;</c> with
/// the optional segments collapsing out when blank — see <see cref="VirtualDevice.MountPath"/>.
/// </summary>
public static class VirtualDeviceMount
{
    /// <summary>Default leading segment when no prefix is set — keeps the historical
    /// <c>/devices/&lt;name&gt;</c> path for devices that don't opt into a custom prefix.</summary>
    public const string DefaultPrefix = "devices";

    /// <summary>Builds <c>/[&lt;prefix&gt;/]&lt;name&gt;[/&lt;suffix&gt;]</c>. The prefix distinguishes
    /// <b>absent</b> (<c>null</c> — never set) from <b>explicitly cleared</b> (empty/whitespace):
    /// <c>null</c> ⇒ the default <c>devices</c> segment (preserves the historical
    /// <c>/devices/&lt;name&gt;</c>); an explicit empty string ⇒ NO leading segment (path
    /// <c>/&lt;name&gt;</c>) so an operator can remove the prefix entirely. Blank suffix ⇒ omitted.
    /// Each supplied segment is trimmed of surrounding whitespace and slashes so an operator pasting
    /// <c>/cams/</c> still yields a single clean segment (no validation otherwise — ADR-0010).</summary>
    public static string Build(string? prefix, string name, string? suffix)
    {
        // null = never set → default "devices"; an explicit "" (operator cleared the field) → no
        // leading segment. Trim()/Trim('/') of an all-whitespace/slash string yields "" → also dropped.
        var head = prefix is null ? DefaultPrefix : prefix.Trim().Trim('/');
        var tail = string.IsNullOrWhiteSpace(suffix) ? null : suffix.Trim().Trim('/');
        var headPart = head.Length > 0 ? head + "/" : string.Empty;
        return tail is null ? $"/{headPart}{name}" : $"/{headPart}{name}/{tail}";
    }
}
