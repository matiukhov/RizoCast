using System.Collections.Generic;
using System.Linq;

namespace RizoCast.Contracts.Source;

/// <summary>
/// A single runnability verdict — per pool source
/// (<see cref="SourceConfigRunnability.CheckVideoSourceRunnability"/> /
/// <see cref="SourceConfigRunnability.CheckAudioSourceRunnability"/>) and per virtual device
/// (<see cref="SourceConfigRunnability.CheckDeviceRunnability"/>). "Runnable" = the addressing/profile
/// fields required by the subject's kind are populated (sources), or every structural rule +
/// constituent verdict holds (devices). ADR-0057 replaced the global substream verdicts with these
/// per-source + per-device checks.
/// </summary>
public sealed record SubstreamRunnability
{
    /// <summary><c>true</c> when the subject can open/mount. For devices this is the gate behind
    /// <see cref="Errors.ErrorCodes.DeviceNotRunnable"/>.</summary>
    public required bool IsRunnable { get; init; }

    /// <summary>Tokens naming what blocks the subject (empty when <see cref="IsRunnable"/> is
    /// <c>true</c>). Per-source tokens are dotted field paths (e.g. <c>deviceId</c>,
    /// <c>ipCamera.url</c>); per-device tokens follow the grammar documented on
    /// <see cref="SourceConfigRunnability.CheckDeviceRunnability"/>. Stable across reruns for
    /// the same config — order matches declaration order. The token set must stay in sync with
    /// <c>docs/error-catalog.md</c>.</summary>
    public required IReadOnlyList<string> MissingFields { get; init; }
}

/// <summary>
/// Single source of truth for "is this source / device runnable?"
/// (<see href="../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057</see>):
/// checked per pool source (capture side only — encode is per-device) and per virtual device
/// (structure + constituent sources + encoder element selection). RTSP mount, device preview/levels,
/// and <c>GET /api/devices</c> all gate on <see cref="CheckDeviceRunnability"/>.
/// </summary>
/// <remarks>
/// Lives in <c>RizoCast.Contracts</c> so <c>RizoCast.Source</c> (API layer) can call it without a
/// dependency on the media-plane assembly.
/// </remarks>
public static class SourceConfigRunnability
{
    /// <summary>
    /// Per-video-source runnability (ADR-0057 (a)/(b)) — can THIS pool source open and feed the
    /// raw fan-out? Capture side only; encoder requirements are per-device
    /// (<see cref="CheckDeviceRunnability"/>). Tokens are dotted field paths relative to the source.
    /// <list type="bullet">
    ///   <item><description><see cref="VideoSourceKind.LocalCapture"/> → <see cref="VideoPoolSource.DeviceId"/> + <see cref="VideoPoolSource.VideoFormat"/>.</description></item>
    ///   <item><description><see cref="VideoSourceKind.IpCamera"/> → <see cref="IpCameraConfig.Url"/> only (both modes; decode no longer needs a VideoFormat — camera-native shape flows through, ADR-0039 amend 2026-06-21).</description></item>
    ///   <item><description><see cref="VideoSourceKind.Desktop"/> → <see cref="VideoPoolSource.Desktop"/> (native resolution; no format).</description></item>
    ///   <item><description><see cref="VideoSourceKind.TestVideo"/> → <see cref="VideoPoolSource.TestVideo"/> non-null (always runnable with a valid profile — no hardware).</description></item>
    /// </list>
    /// </summary>
    public static SubstreamRunnability CheckVideoSourceRunnability(this VideoPoolSource source)
    {
        var missing = new List<string>(capacity: 2);
        switch (source.Kind)
        {
            case VideoSourceKind.LocalCapture:
                if (string.IsNullOrEmpty(source.DeviceId)) missing.Add("deviceId");
                if (source.VideoFormat is null) missing.Add("videoFormat");
                break;
            case VideoSourceKind.IpCamera:
                // URL is the only required field for BOTH modes; codec facts come from the camera
                // DESCRIBE (CLAUDE.md §Control vs media plane). Decode no longer needs a VideoFormat:
                // the decoded camera-native shape flows through unconstrained and per-device composition
                // (per-cell videoscale → device.output) does the resizing, symmetric to the desktop
                // source (ADR-0039 amend 2026-06-21 — was: decode required videoFormat as a re-pin target).
                if (string.IsNullOrEmpty(source.IpCamera?.Url)) missing.Add("ipCamera.url");
                break;
            case VideoSourceKind.Desktop:
                // Native resolution resolved at runtime → no format; only the monitor addressing block.
                if (source.Desktop is null) missing.Add("desktop");
                break;
            case VideoSourceKind.TestVideo:
                // Synthetic — no hardware. The profile carries the shape, so it must exist.
                if (source.TestVideo is null) missing.Add("testVideo");
                break;
        }
        return new SubstreamRunnability { IsRunnable = missing.Count == 0, MissingFields = missing };
    }

    /// <summary>
    /// Per-audio-source runnability (ADR-0057 (a)/(b)) — capture side only; encoder requirements
    /// are per-device. Tokens are dotted field paths relative to the source.
    /// <list type="bullet">
    ///   <item><description><see cref="AudioSourceKind.Mic"/> → <see cref="AudioPoolSource.DeviceId"/> + <see cref="AudioPoolSource.AudioFormat"/>.</description></item>
    ///   <item><description><see cref="AudioSourceKind.TestAudio"/> → <see cref="AudioPoolSource.TestAudio"/> non-null with <see cref="TestAudioConfig.ChannelCount"/> ≥ 1.</description></item>
    /// </list>
    /// </summary>
    public static SubstreamRunnability CheckAudioSourceRunnability(this AudioPoolSource source)
    {
        var missing = new List<string>(capacity: 2);
        switch (source.Kind)
        {
            case AudioSourceKind.Mic:
                if (string.IsNullOrEmpty(source.DeviceId)) missing.Add("deviceId");
                if (source.AudioFormat is null) missing.Add("audioFormat");
                break;
            case AudioSourceKind.TestAudio:
                // Synthetic — no hardware. A zero/negative channel count cannot produce a stream,
                // so the profile must exist and carry ≥ 1 channel.
                if (source.TestAudio is null || source.TestAudio.ChannelCount < 1) missing.Add("testAudio.channelCount");
                break;
        }
        return new SubstreamRunnability { IsRunnable = missing.Count == 0, MissingFields = missing };
    }

    /// <summary>
    /// Device-level runnability (ADR-0044 mount gate, reshaped by ADR-0057 (e)/(f)): can this
    /// virtual device mount and composite? Structural checks only (ADR-0010 — not validated at
    /// save). The runnability floor is <b>≥1 of {video, audio}</b>
    /// (<see href="../../../docs/adr/0058-audio-only-virtual-device.md">ADR-0058</see>, lifting the
    /// <see href="../../../docs/adr/0026-optional-substream-chains-and-per-substream-runnability.md">ADR-0026</see>
    /// producer precedent to the device layer): video is 0..4 (1..4 when present — the computed-layout
    /// floor), audio is 0..N, and 0 video is valid iff ≥1 audio (audio-only mount). Token grammar (must
    /// match <c>docs/error-catalog.md</c>; synced in wave AO.5):
    /// <list type="bullet">
    ///   <item><description><c>device.no-sources</c> — neither pool is referenced (0 video AND 0 audio) → nothing to mount (ADR-0058).</description></item>
    ///   <item><description><c>videoSources.count=&lt;n&gt;</c> — <see cref="VirtualDevice.VideoSourceIds"/> is present but &gt; 4 (0 is no longer an error — audio-only, ADR-0058).</description></item>
    ///   <item><description><c>video[&lt;i&gt;].sourceId=&lt;id&gt;</c> — entry i does not resolve in
    ///   <see cref="SourceConfig.VideoSources"/> (<see cref="Errors.ErrorCodes.ViewSourceUnresolved"/> semantics).</description></item>
    ///   <item><description><c>video[&lt;i&gt;].source-not-runnable=&lt;id&gt;</c> — resolves, but the source itself is not runnable.</description></item>
    ///   <item><description><c>audio[&lt;id&gt;]</c> — an <see cref="VirtualDevice.AudioSourceIds"/> entry does not resolve in <see cref="SourceConfig.AudioSources"/>.</description></item>
    ///   <item><description><c>audio[&lt;id&gt;].not-runnable</c> — resolves, but the source itself is not runnable.</description></item>
    ///   <item><description><c>encoder.&lt;codec&gt;.element</c> — the node-global element for the device's
    ///   video/audio codec is empty (<c>encoder_unavailable</c> semantics at mount; codec = JSON token
    ///   <c>h264|av1|aac|opus</c>).</description></item>
    /// </list>
    /// Duplicate-quadrant / out-of-range checks are gone — the ordered list cannot express them
    /// (index = quadrant, layout computed from count; ADR-0057 (e)). The matching error codes are
    /// <see cref="Errors.ErrorCodes.ViewSourceUnresolved"/> and <see cref="Errors.ErrorCodes.DeviceNotRunnable"/>.
    /// </summary>
    public static SubstreamRunnability CheckDeviceRunnability(this SourceConfig config, VirtualDevice device)
    {
        var missing = new List<string>();

        // Audio-only OR video-only OR mixed — the floor is "≥1 of {video, audio}" (ADR-0058, lifting
        // the ADR-0026 producer ≥1-substream precedent to the device layer). When video IS present it
        // must be 1..4 (the 2x2 computed-layout floor, ADR-0057 (e)); 0 video is valid iff audio is
        // present (audio-only mount — DeviceLaunchBuilder skips the compositor/pay0-video lane, audio
        // takes pay0). Video < 1 is therefore NO LONGER an error; only > 4 is.
        var hasVideo = device.VideoSourceIds.Count > 0;
        var hasAudio = device.AudioSourceIds.Count > 0;
        if (!hasVideo && !hasAudio)
        {
            missing.Add("device.no-sources"); // neither pool referenced → nothing to mount (ADR-0058)
        }
        else if (hasVideo && device.VideoSourceIds.Count > 4)
        {
            missing.Add($"videoSources.count={device.VideoSourceIds.Count}");
        }

        // Each ordered entry must resolve in the video pool and be runnable (index = quadrant).
        for (var i = 0; i < device.VideoSourceIds.Count; i++)
        {
            var id = device.VideoSourceIds[i];
            // FirstOrDefault (not Single): ids are not validated for uniqueness at save (ADR-0010);
            // a duplicate id resolves to the first declared, deterministically.
            var src = config.VideoSources.FirstOrDefault(s => s.Id == id);
            if (src is null)
            {
                missing.Add($"video[{i}].sourceId={id}");
            }
            else if (!src.CheckVideoSourceRunnability().IsRunnable)
            {
                missing.Add($"video[{i}].source-not-runnable={id}");
            }
        }

        // Each audio entry must resolve in the audio pool and be runnable (order = channel order).
        foreach (var id in device.AudioSourceIds)
        {
            var src = config.AudioSources.FirstOrDefault(s => s.Id == id);
            if (src is null)
            {
                missing.Add($"audio[{id}]");
            }
            else if (!src.CheckAudioSourceRunnability().IsRunnable)
            {
                missing.Add($"audio[{id}].not-runnable");
            }
        }

        // Encoder element selection is node-global per codec (ADR-0057 (f)); an empty element for a
        // carried codec blocks the mount (encoder_unavailable semantics — fail-fast, never silent
        // substitution). The check is CONDITIONAL on the lane the device actually carries (ADR-0058):
        // an audio-only device needs no video encoder, a video-only device needs no audio encoder.
        // (Was unconditional — a latent over-strict check that wrongly gated video-only devices on the
        // audio element.) Codec→(token,element) resolved via EncoderConfig (same helper the launch
        // builder uses) so the token + selection can't drift between the two.
        if (hasVideo)
        {
            var (videoToken, videoElement) = config.Encoder.ResolveVideo(device.Video.Codec);
            if (string.IsNullOrEmpty(videoElement))
            {
                missing.Add($"encoder.{videoToken}.element");
            }
        }
        if (hasAudio)
        {
            var (audioToken, audioElement) = config.Encoder.ResolveAudio(device.Audio.Codec);
            if (string.IsNullOrEmpty(audioElement))
            {
                missing.Add($"encoder.{audioToken}.element");
            }
        }

        return new SubstreamRunnability { IsRunnable = missing.Count == 0, MissingFields = missing };
    }
}
