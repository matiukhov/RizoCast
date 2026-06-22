using System;
using System.Globalization;
using System.Text;
using RizoCast.Contracts.Source;

namespace RizoCast.MediaCore.Source.Rtsp;

/// <summary>
/// Composes the <c>gst_parse_launch</c> string for the IP-camera <b>passthrough</b> mount
/// (<see href="../../../../docs/adr/0039-ip-camera-ingest-dual-mode.md">ADR-0039</see>): the camera's encoded
/// RTSP is re-payloaded into the Source's own mount WITHOUT decoding — one <c>rtspsrc</c> head feeds per-codec
/// <c>rtp*depay → parse → rtp*pay</c> chains. No raw frames, so preview/face-blur/overlay/re-encode are
/// unavailable by construction (that is <see cref="IpCameraMode.Decode"/>).
///
/// <para>
/// <b>Topology.</b>
/// <code>
/// ( rtspsrc location="&lt;url&gt;" protocols=tcp latency=200 [user-id=… user-pw=…] name=cam
///     cam. ! application/x-rtp,media=video,encoding-name=H264 ! rtph264depay ! h264parse config-interval=-1 ! rtph264pay name=pay0 pt=96
///     cam. ! application/x-rtp,media=audio,encoding-name=MPEG4-GENERIC ! rtpmp4gdepay ! aacparse ! rtpmp4gpay name=pay1 pt=97 )
/// </code>
/// </para>
///
/// <para>
/// <b>Payloader naming is a factory contract.</b> gst-rtsp-server scans the bin for <c>pay0</c>, <c>pay1</c>, …
/// — each becomes one SDP stream. Video is always <c>pay0</c> (mandatory); audio, when present, is <c>pay1</c>;
/// a video-only camera yields a valid single-stream mount.
/// </para>
///
/// <para>
/// Codec selection keys off <paramref name="codecs"/> — the encoding-names the camera advertised in DESCRIBE
/// (media-plane, NOT config). A token outside the passthrough allow-list throws
/// <see cref="IpCameraCodecUnsupportedException"/> (→ <c>ip_camera_codec_unsupported</c>).
/// </para>
/// </summary>
public static class IpCameraPassthroughLaunchBuilder
{
    /// <summary>
    /// Build the passthrough <c>gst_parse_launch</c> string for the camera described by
    /// <paramref name="ip"/> with the probed <paramref name="codecs"/>. The video branch is
    /// mandatory and takes <c>pay0</c>; the audio branch is emitted only when the camera advertised a
    /// supported audio codec and takes <c>pay1</c>.
    /// </summary>
    /// <param name="ip">Camera addressing (URL + optional credentials + transport). Url/Username/Password are escaped into the launch string.</param>
    /// <param name="codecs">RTP <c>encoding-name</c>s from the camera's DESCRIBE probe (video mandatory, audio optional).</param>
    /// <returns>A complete <c>( … )</c>-wrapped launch string ready for <c>gst_rtsp_media_factory_set_launch</c>.</returns>
    /// <exception cref="IpCameraCodecUnsupportedException">
    /// Video encoding-name is null/unknown, or audio encoding-name is non-null but unsupported.
    /// </exception>
    public static string Build(IpCameraConfig ip, IpCameraCodecs codecs)
    {
        ArgumentNullException.ThrowIfNull(ip);
        ArgumentNullException.ThrowIfNull(codecs);

        var launch = new StringBuilder(512);
        launch.Append('(').Append(' ');

        // rtspsrc head "cam" re-referenced by each branch (cam.) — one connection fanned out to per-media
        // depay/pay chains. protocols=tcp keeps RTP interleaved; latency=200ms bounds the jitterbuffer.
        // URL/credentials are operator strings → MUST be escaped (this builder only emits text; redaction is
        // the probe/host's job).
        launch.Append(CultureInfo.InvariantCulture,
            $"rtspsrc location=\"{Escape(ip.Url)}\" protocols=tcp latency=200 ");
        // Emit user-id/user-pw only when present — absence is the anonymous DESCRIBE/PLAY path.
        if (!string.IsNullOrEmpty(ip.Username))
        {
            launch.Append(CultureInfo.InvariantCulture, $"user-id=\"{Escape(ip.Username)}\" ");
        }
        if (!string.IsNullOrEmpty(ip.Password))
        {
            launch.Append(CultureInfo.InvariantCulture, $"user-pw=\"{Escape(ip.Password)}\" ");
        }
        launch.Append("name=cam ");

        AppendVideoBranch(launch, codecs.VideoEncodingName);
        AppendAudioBranch(launch, codecs.AudioEncodingName);

        launch.Append(')');
        return launch.ToString();
    }

    /// <summary>
    /// Append the mandatory video re-payload branch as <c>pay0</c>. Switches on the probed RTP
    /// <c>encoding-name</c>; any token outside the passthrough allow-list (including <c>null</c>) is a
    /// hard error — a passthrough camera with no/unknown video codec is unusable.
    /// </summary>
    private static void AppendVideoBranch(StringBuilder launch, string? videoEncodingName)
    {
        switch (videoEncodingName?.ToUpperInvariant())
        {
            case "H264":
                // config-interval=-1: re-insert SPS/PPS in-band with every IDR, so a mid-stream Receiver joiner
                // can negotiate caps from in-band parameter sets instead of stalling on out-of-band SDP fmtp.
                launch.Append(
                    "cam. ! application/x-rtp,media=video,encoding-name=H264 ! rtph264depay ! h264parse config-interval=-1 ! rtph264pay name=pay0 pt=96 ");
                break;

            case "AV1":
                // av1parse REQUIRED: rtpav1pay's sink demands a normalized OBU stream (stream-format=obu-stream,
                // parsed=true); feeding rtpav1depay straight into rtpav1pay fails caps negotiation. Re-frames only, no decode.
                launch.Append(
                    "cam. ! application/x-rtp,media=video,encoding-name=AV1 ! rtpav1depay ! av1parse ! rtpav1pay name=pay0 pt=96 ");
                break;

            default:
                // Video is mandatory: null (no video advertised) and any non-allow-listed codec (e.g. H265) both
                // reject here. The exception distinguishes "no video stream" from "codec not supported".
                throw new IpCameraCodecUnsupportedException("video", videoEncodingName, inner: null);
        }
    }

    /// <summary>
    /// Append the optional audio re-payload branch as <c>pay1</c>. A <c>null</c> encoding-name means
    /// the camera advertised no audio media → no branch (video-only mount is valid, <c>pay0</c> alone
    /// satisfies the factory). A non-null but unsupported token is a hard error.
    /// </summary>
    private static void AppendAudioBranch(StringBuilder launch, string? audioEncodingName)
    {
        switch (audioEncodingName?.ToUpperInvariant())
        {
            case "MPEG4-GENERIC":
                // MPEG4-GENERIC = AAC-over-RTP (RFC 3640). rtpmp4gdepay → aacparse normalizes the framing for
                // rtpmp4gpay to re-packetize. No decode.
                launch.Append(
                    "cam. ! application/x-rtp,media=audio,encoding-name=MPEG4-GENERIC ! rtpmp4gdepay ! aacparse ! rtpmp4gpay name=pay1 pt=97 ");
                break;

            case "OPUS":
                // Opus: rtpopusdepay → rtpopuspay, no parser (Opus has no parameter-set framing). No decode.
                launch.Append(
                    "cam. ! application/x-rtp,media=audio,encoding-name=OPUS ! rtpopusdepay ! rtpopuspay name=pay1 pt=97 ");
                break;

            case null:
                // No audio advertised → no audio branch. Video-only (pay0 alone) is a valid mount; absence of
                // audio is normal, not a policy violation.
                break;

            default:
                // Non-null but outside the audio allow-list (e.g. PCMA/PCMU/L16) → hard error.
                throw new IpCameraCodecUnsupportedException("audio", audioEncodingName, inner: null);
        }
    }

    /// <summary>
    /// gst-launch escape for operator-supplied URL/credentials (load-bearing here — arbitrary strings, unlike
    /// RtspLaunchBuilder's GUID names). Mirrors <see cref="RtspLaunchBuilder.Escape"/>: backslash first (so
    /// inserted backslashes aren't double-escaped), then double-quote.
    /// </summary>
    private static string Escape(string s)
    {
        // Replace backslash first to avoid double-escaping the inserted backslashes.
        return s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
    }
}
