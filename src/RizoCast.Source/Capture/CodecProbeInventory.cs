using System;
using System.Collections.Generic;

namespace RizoCast.Source.Capture;

/// <summary>
/// Authoritative ordered inventory of every GStreamer element probed for encoder/payloader
/// availability — the single source of truth shared by the in-process path
/// (<see cref="GstEncoderProber.ProbeAllAsync"/>) and the out-of-process orchestrator
/// (<see cref="SubprocessCodecProber"/>); the child↔parent contract
/// (<see href="../../../docs/adr/0048-subprocess-isolated-codec-probe.md">ADR-0048</see>)
/// requires both sides to agree on the element set and order. Adding an element here without
/// updating <see cref="CodecMapBuilder.CanonicalEncoders"/> /
/// <see cref="CodecMapBuilder.CanonicalRtpPay"/> silently drops its result.
/// </summary>
internal static class CodecProbeInventory
{
    /// <summary>
    /// All elements probed in a single full pass, in canonical order. Order is contractual:
    /// <see cref="SubprocessCodecProber"/> assembles its final result list in this order and
    /// guarantees one entry per element, so consumers (<see cref="CodecMapBuilder"/>) see a
    /// complete, deterministically-ordered picture per
    /// <see href="../../../docs/hardware-detection.md#encoder-probe">hardware-detection.md §Encoder probe</see>.
    /// </summary>
    internal static readonly IReadOnlyList<(string Element, ProbeCategory Category)> Elements = new[]
    {
        // Video AV1 — hardware vendors first per the operator's default-pick rule
        // (CodecMapBuilder.CanonicalEncoders XML-doc).
        ("nvav1enc", ProbeCategory.VideoAv1),
        ("qsvav1enc", ProbeCategory.VideoAv1),
        ("amfav1enc", ProbeCategory.VideoAv1),
        ("rav1enc", ProbeCategory.VideoAv1),

        // Video H.264 — NVENC → QSV → MF → x264 (matches CanonicalEncoders[VideoH264]).
        // mfh264enc re-enabled per ADR-0050: its MFT enumeration was the ADR-0024 crash vector,
        // but ADR-0048 now probes it in a dedicated child ("mf" prefix → IsHardwareRisky), so any
        // crash is contained. Has an OS software-MFT fallback, so usually probes Available.
        ("nvh264enc", ProbeCategory.VideoH264),
        ("qsvh264enc", ProbeCategory.VideoH264),
        ("mfh264enc", ProbeCategory.VideoH264),
        // amfh264enc — AMD AMF (ADR-0067). Hardware-risky (loads amfrt64.dll), probed in a
        // dedicated child per ADR-0048. amfav1enc covers AV1 above; amfh265enc (HEVC) is out of
        // scope (H.265 not in RizoCast's codec set).
        ("amfh264enc", ProbeCategory.VideoH264),
        ("x264enc", ProbeCategory.VideoH264),

        // Audio Opus — single viable encoder.
        ("opusenc", ProbeCategory.AudioOpus),

        // Audio AAC. Preference fdkaacenc > avenc_aac (see CodecMapBuilder). Probe order doesn't
        // affect default selection (CodecMapBuilder is authoritative) but listing fdkaacenc first
        // keeps prober output consistent with the codec-map ordering. faac dropped 2026-06-22:
        // absent from the GStreamer MSVC bundle (always unavailable) + low-quality legacy encoder.
        ("fdkaacenc", ProbeCategory.AudioAac),
        ("avenc_aac", ProbeCategory.AudioAac),

        // RTP payloaders — pure plugin-presence checks (see GstEncoderProber.ProbeRtpPay).
        ("rtpav1pay", ProbeCategory.RtpAv1),
        ("rtph264pay", ProbeCategory.RtpH264),
        ("rtpopuspay", ProbeCategory.RtpOpus),
        ("rtpmp4apay", ProbeCategory.RtpAac),
    };

    /// <summary>
    /// True iff <paramref name="element"/> is a hardware-vendor encoder whose first
    /// instantiation can crash the process (CUDA/NVENC/MFT LoadLibrary + ABI mismatch, ADR-0024
    /// incident class). Such elements get a dedicated child process per
    /// <see href="../../../docs/adr/0048-subprocess-isolated-codec-probe.md">ADR-0048</see>.
    /// Detection by name prefix (<c>nv</c>/<c>qsv</c>/<c>mf</c> = NVIDIA / Intel Quick Sync /
    /// Media Foundation backends).
    /// </summary>
    internal static bool IsHardwareRisky(string element) =>
        element.StartsWith("nv", StringComparison.Ordinal)
        || element.StartsWith("qsv", StringComparison.Ordinal)
        || element.StartsWith("mf", StringComparison.Ordinal)
        || element.StartsWith("amf", StringComparison.Ordinal);

    /// <summary>
    /// The GStreamer <b>plugin</b> name that owns a vendor hardware-encoder <paramref name="element"/>,
    /// or <c>null</c> for software encoders / payloaders. Used by the prober to tell a missing DLL
    /// apart from a hardware-capability gap: a vendor plugin gates element registration on the GPU's
    /// media engine (e.g. <c>gstqsv.dll</c> registers <c>qsvh264enc</c> but NOT <c>qsvav1enc</c> on an
    /// Intel iGPU without an AV1 encode engine), so <c>ElementFactory.Find</c> returning null while
    /// this plugin IS loaded means <c>hardware_unsupported</c>, not <c>plugin_missing</c>. Mapping is
    /// by the same <c>nv</c>/<c>qsv</c>/<c>mf</c> prefix as <see cref="IsHardwareRisky"/>:
    /// NVIDIA → <c>nvcodec</c>, Intel Quick Sync → <c>qsv</c>, Media Foundation → <c>mediafoundation</c>,
    /// AMD AMF → <c>amfcodec</c>. Software encoders register their single element unconditionally when
    /// their plugin loads, so a null factory there is always a genuinely-missing plugin (hence
    /// <c>null</c> here → no GPU check). For AMF the gstamfcodec plugin loads even without the GPU but
    /// registers zero elements when amfrt64.dll (the Adrenalin driver runtime) is absent, so the
    /// hardware_unsupported classification also covers "no AMD GPU/driver" (ADR-0067).
    /// </summary>
    internal static string? OwningHardwarePlugin(string element) =>
        element.StartsWith("amf", StringComparison.Ordinal) ? "amfcodec"
        : element.StartsWith("nv", StringComparison.Ordinal) ? "nvcodec"
        : element.StartsWith("qsv", StringComparison.Ordinal) ? "qsv"
        : element.StartsWith("mf", StringComparison.Ordinal) ? "mediafoundation"
        : null;
}
