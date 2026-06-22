using System.Collections.Generic;
using RizoCast.Contracts.Source;

namespace RizoCast.Source.Capture;

/// <summary>
/// Lossless round-trip from persisted <see cref="CodecMap"/> to the internal
/// <see cref="ProbeResult"/> list consumed by <see cref="IEncoderProber.RefreshPresenceAsync"/>.
/// Internal only; never crosses the public API boundary.
/// </summary>
internal static class ProbeResultDigest
{
    /// <summary>
    /// Recovers one <see cref="ProbeResult"/> per codec-map element so the fast-boot path can
    /// merge presence into it. <see cref="ProbeResult.Profile"/> survives;
    /// <see cref="EncoderEntry.Kind"/>/<see cref="EncoderEntry.Vendor"/> needn't —
    /// <see cref="CodecMapBuilder"/> re-derives them from the element name each build.
    /// </summary>
    public static IReadOnlyList<ProbeResult> FromCodecMap(CodecMap codecMap)
    {
        var list = new List<ProbeResult>(
            codecMap.Video.Av1.Count
            + codecMap.Video.H264.Count
            + codecMap.Audio.Opus.Count
            + codecMap.Audio.Aac.Count
            + 4);

        foreach (var entry in codecMap.Video.Av1)
        {
            list.Add(ToProbe(entry, ProbeCategory.VideoAv1));
        }
        foreach (var entry in codecMap.Video.H264)
        {
            list.Add(ToProbe(entry, ProbeCategory.VideoH264));
        }
        foreach (var entry in codecMap.Audio.Opus)
        {
            list.Add(ToProbe(entry, ProbeCategory.AudioOpus));
        }
        foreach (var entry in codecMap.Audio.Aac)
        {
            list.Add(ToProbe(entry, ProbeCategory.AudioAac));
        }

        list.Add(ToProbe(codecMap.RtpPay.Av1, ProbeCategory.RtpAv1));
        list.Add(ToProbe(codecMap.RtpPay.H264, ProbeCategory.RtpH264));
        list.Add(ToProbe(codecMap.RtpPay.Opus, ProbeCategory.RtpOpus));
        list.Add(ToProbe(codecMap.RtpPay.Aac, ProbeCategory.RtpAac));

        return list;
    }

    private static ProbeResult ToProbe(EncoderEntry entry, ProbeCategory category) =>
        new(entry.Element, category, entry.Available, entry.UnavailableReason, entry.Profile);

    private static ProbeResult ToProbe(RtpPayEntry entry, ProbeCategory category) =>
        new(entry.Element, category, entry.Available, entry.UnavailableReason, Profile: null);
}
