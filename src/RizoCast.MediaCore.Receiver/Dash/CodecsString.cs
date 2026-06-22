using System;
using RizoCast.Contracts.Receiver;

namespace RizoCast.MediaCore.Receiver.Dash;

/// <summary>
/// Derives RFC 6381 codec strings for <c>&lt;Representation @codecs&gt;</c> from
/// <see cref="MediaFactsSnapshot"/> at AttachStream time. Best-guess from the RTP encoding-name
/// only (profile/level/tier are invisible until the first init segment); the real string is
/// swapped in by <see cref="InitSegmentCodecParser"/> + <see cref="MpdWriter.RefineRepresentationCodecs"/>
/// before the first MPD emission.
///
/// <para>
/// The static strings cover the brief window before first ftyp arrival and act as a fallback when
/// the init segment is malformed. Chrome MSE accepts them so the SourceBuffer can be created
/// speculatively — but on real encoder output (e.g. <c>qsvh264enc</c> High@L4.0) refinement is
/// mandatory: otherwise the avcC inside init.mp4 mismatches the MPD codec string and Chrome rejects
/// the bitstream.
/// </para>
///
/// <para>
/// See <see href="../../../docs/adr/0004-codecs-av1-opus-primary-h264-aac-fallback.md">ADR-0004</see>
/// (codec inventory) and
/// <see href="../../../docs/adr/0025-cmafmux-with-managed-mpd-writer.md">ADR-0025</see>
/// (cmafmux + managed MpdWriter contract).
/// </para>
/// </summary>
internal static class CodecsString
{
    /// <summary>
    /// Derive video codecs string. Returns:
    /// <list type="bullet">
    ///   <item><description><c>av01.0.05M.08.0.110.01.01.01.0</c> for AV1 Main profile, level 5.0, 8-bit 4:2:0, BT.709 default colour.</description></item>
    ///   <item><description><c>avc1.42E01E</c> for H.264 Baseline (profile 66, constraint set 0+1, level 30 ≈ 720p30) as a safe default that Chrome MSE always accepts. Source-side encoder presets stay within this profile/level set per ADR-0004.</description></item>
    /// </list>
    /// </summary>
    public static string ForVideo(VideoMediaFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return facts.EncodingName switch
        {
            // Static AV1 string per ADR-0025: av01 . 0 (Main) . 05M (level 5.0 Main tier) . 08
            // (8-bit) . 0 (4:2:0) . 110 (BT.709 primaries) . 01 (transfer) . 01 (matrix) . 01
            // (limited range) . 0 (chroma sample position unknown). Chrome MSE accepts; the
            // decoder reads precise values from the sequence header.
            "AV1" => "av01.0.05M.08.0.110.01.01.01.0",
            // avc1.42E01E = H.264 Baseline, constraint set 0+1, level 30 — handles 1080p30
            // baseline output from any Source encoder (x264/qsvh264/nvh264) without negotiation.
            "H264" => "avc1.42E01E",
            _ => throw new InvalidOperationException(
                $"CodecsString.ForVideo: unsupported encoding-name '{facts.EncodingName}'. Expected AV1 or H264 — fix MediaFactsDetector if a new encoder lands."),
        };
    }

    /// <summary>
    /// Derive audio codecs string. Returns:
    /// <list type="bullet">
    ///   <item><description><c>opus</c> for Opus (per RFC 6381 + Opus-in-ISOBMFF registration).</description></item>
    ///   <item><description><c>mp4a.40.2</c> for AAC-LC (MPEG-4 audio object type 2; matches MPEG4-GENERIC RTP payload our Source emits).</description></item>
    /// </list>
    /// </summary>
    public static string ForAudio(AudioMediaFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return facts.EncodingName switch
        {
            // OPUS + MULTIOPUS (multichannel Opus, ADR-0043) share the "opus" RFC 6381 string —
            // channel layout lives in the dOps box, not the codec string.
            "OPUS" or "MULTIOPUS" => "opus",
            // mp4a.40.2 = MPEG-4 audio (.40), object type 2 (AAC-LC) — matches Source's
            // avenc_aac output.
            "MPEG4-GENERIC" => "mp4a.40.2",
            _ => throw new InvalidOperationException(
                $"CodecsString.ForAudio: unsupported encoding-name '{facts.EncodingName}'. Expected OPUS, MULTIOPUS or MPEG4-GENERIC."),
        };
    }
}
