using System.Collections.Generic;
using System.Linq;
using RizoCast.Contracts.Source;

namespace RizoCast.Source.Capture;

/// <summary>
/// Pure, stateless mapping from the prober's flat <see cref="ProbeResult"/> list to the public
/// <see cref="CodecMap"/> shape. Vendor / <see cref="EncoderKind"/> derivation lives here (not
/// the prober) because the rule is purely lexical (element-name prefix) and belongs next to the
/// catalog shape it feeds.
/// </summary>
internal static class CodecMapBuilder
{
    /// <summary>
    /// Canonical encoder set. Order matters for the UI's default-pick logic: the operator
    /// sees encoders listed in this order, and the first <c>available: true</c> entry per
    /// codec is the default selection. Hardware encoders come first per codec because
    /// the project's <see href="../../../docs/runtime-states.md">runtime-states.md</see>
    /// performance budget assumes hardware encode when available.
    /// </summary>
    public static readonly IReadOnlyDictionary<ProbeCategory, IReadOnlyList<string>> CanonicalEncoders =
        new Dictionary<ProbeCategory, IReadOnlyList<string>>
        {
            // AV1: hardware (nv → qsv → amf) first, software last. amfav1enc (AMD AMF, RDNA3+)
            // sits after Intel per the vendor order; rav1enc (Rust AV1) is the bundled SW element —
            // the upstream MSVC x64 bundle ships rav1e, not SVT-AV1 (ADR-0013 §SW AV1). See ADR-0067
            // for AMF (driver-provisioned amfrt64.dll, no CUDA-style redist).
            [ProbeCategory.VideoAv1] = new[] { "nvav1enc", "qsvav1enc", "amfav1enc", "rav1enc" },

            // H.264: NVENC → QSV → Media Foundation → AMD AMF → x264. mfh264enc is the canonical
            // element name (older docs say mfh264device). amfh264enc = AMD AMF (ADR-0067).
            [ProbeCategory.VideoH264] = new[] { "nvh264enc", "qsvh264enc", "mfh264enc", "amfh264enc", "x264enc" },

            // Opus has only one viable GStreamer encoder.
            [ProbeCategory.AudioOpus] = new[] { "opusenc" },

            // AAC preference (operator default = first available): fdkaacenc → avenc_aac.
            // fdkaacenc listed FIRST because at channels=4 it emits a PCE matching our channel-mask,
            // which Chrome MSE plays, whereas avenc_aac hard-codes channel_configuration=4 (MPEG 4.0
            // surround) which Chrome refuses — see [[project_aac_4ch_chrome_unplayable]]. avenc_aac
            // (ffmpeg/gst-libav) handles 1/2/3/5/6/8ch in Chrome. faac dropped 2026-06-22: absent
            // from the GStreamer MSVC bundle (always unavailable) and a low-quality legacy encoder.
            [ProbeCategory.AudioAac] = new[] { "fdkaacenc", "avenc_aac" },
        };

    /// <summary>
    /// Canonical RTP payloader set — one element per codec. Pinned to the
    /// <c>rtp&lt;codec&gt;pay</c> names that the RTSP-server mount expects;
    /// vendor variants are explicitly not supported (TDD §RTP payload).
    /// </summary>
    public static readonly IReadOnlyDictionary<ProbeCategory, string> CanonicalRtpPay =
        new Dictionary<ProbeCategory, string>
        {
            [ProbeCategory.RtpAv1] = "rtpav1pay",
            [ProbeCategory.RtpH264] = "rtph264pay",
            [ProbeCategory.RtpOpus] = "rtpopuspay",
            [ProbeCategory.RtpAac] = "rtpmp4apay",
        };

    /// <summary>
    /// Builds the codec map from the flat probe list. Non-canonical probes are ignored (the
    /// canonical set is authoritative — an experimental probe can't leak into the public API).
    /// Canonical elements absent from <paramref name="probes"/> surface as
    /// <c>available: false</c> / <c>missing_probe</c> — a programming-error signal (prober
    /// skipped a canonical element) rendered rather than crashed so the UI still shows something.
    /// </summary>
    public static CodecMap Build(IReadOnlyList<ProbeResult> probes)
    {
        // Index by (category, element): element alone isn't unique since one name could appear
        // in multiple categories (e.g. a future AV1+H.264 encoder).
        var byKey = probes.ToDictionary(p => (p.Category, p.Element));

        var av1 = BuildEncoderList(byKey, ProbeCategory.VideoAv1);
        var h264 = BuildEncoderList(byKey, ProbeCategory.VideoH264);
        var opus = BuildEncoderList(byKey, ProbeCategory.AudioOpus);
        var aac = BuildEncoderList(byKey, ProbeCategory.AudioAac);

        return new CodecMap
        {
            Video = new CodecMapVideo { Av1 = av1, H264 = h264 },
            Audio = new CodecMapAudio { Opus = opus, Aac = aac },
            RtpPay = new RtpPayMap
            {
                Av1 = BuildRtp(byKey, ProbeCategory.RtpAv1),
                H264 = BuildRtp(byKey, ProbeCategory.RtpH264),
                Opus = BuildRtp(byKey, ProbeCategory.RtpOpus),
                Aac = BuildRtp(byKey, ProbeCategory.RtpAac),
            },
        };
    }

    private static IReadOnlyList<EncoderEntry> BuildEncoderList(
        Dictionary<(ProbeCategory, string), ProbeResult> byKey,
        ProbeCategory category)
    {
        var canonical = CanonicalEncoders[category];
        var list = new EncoderEntry[canonical.Count];
        for (var i = 0; i < canonical.Count; i++)
        {
            var element = canonical[i];
            var (kind, vendor) = ClassifyEncoder(element);
            if (byKey.TryGetValue((category, element), out var probe))
            {
                list[i] = new EncoderEntry
                {
                    Element = element,
                    Kind = kind,
                    Vendor = vendor,
                    Available = probe.Available,
                    Profile = probe.Profile,
                    UnavailableReason = probe.UnavailableReason,
                };
            }
            else
            {
                // Defensive branch — see §Build XML-doc. Should never hit unless the
                // prober was changed without updating CanonicalEncoders in lockstep.
                list[i] = new EncoderEntry
                {
                    Element = element,
                    Kind = kind,
                    Vendor = vendor,
                    Available = false,
                    Profile = null,
                    UnavailableReason = "missing_probe",
                };
            }
        }
        return list;
    }

    private static RtpPayEntry BuildRtp(
        Dictionary<(ProbeCategory, string), ProbeResult> byKey,
        ProbeCategory category)
    {
        var element = CanonicalRtpPay[category];
        if (byKey.TryGetValue((category, element), out var probe))
        {
            return new RtpPayEntry
            {
                Element = element,
                Available = probe.Available,
                UnavailableReason = probe.UnavailableReason,
            };
        }
        return new RtpPayEntry
        {
            Element = element,
            Available = false,
            UnavailableReason = "missing_probe",
        };
    }

    /// <summary>
    /// Lexical vendor/kind rule (element-name prefix determines both) from
    /// <see href="../../../docs/hardware-detection.md#codec-map">hardware-detection.md §Codec map</see>.
    /// One place to edit per new vendor variant (here + <see cref="CanonicalEncoders"/>).
    /// </summary>
    private static (EncoderKind Kind, string? Vendor) ClassifyEncoder(string element)
    {
        if (element.StartsWith("nv", System.StringComparison.Ordinal))
        {
            return (EncoderKind.Hardware, "nvidia");
        }
        if (element.StartsWith("qsv", System.StringComparison.Ordinal))
        {
            return (EncoderKind.Hardware, "intel");
        }
        if (element.StartsWith("mf", System.StringComparison.Ordinal))
        {
            return (EncoderKind.Hardware, "microsoft");
        }
        if (element.StartsWith("amf", System.StringComparison.Ordinal))
        {
            // AMD AMF (amfh264enc/amfav1enc). Runtime amfrt64.dll ships with the Adrenalin driver
            // (driver-provisioned, no redist) — see ADR-0067.
            return (EncoderKind.Hardware, "amd");
        }
        // rav1enc, x264enc, opusenc, avenc_aac, fdkaacenc — all software, no vendor hint.
        return (EncoderKind.Software, null);
    }
}
