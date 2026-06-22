namespace RizoCast.Source.Capture;

/// <summary>
/// Internal probe-result envelope from <see cref="IEncoderProber"/> to
/// <see cref="CodecMapBuilder"/>. Source-local (not in <c>RizoCast.Contracts</c>) — a transient
/// shape between collaborators; the public contract is
/// <see cref="RizoCast.Contracts.Source.EncoderEntry"/> / <see cref="RizoCast.Contracts.Source.RtpPayEntry"/>.
/// </summary>
/// <param name="Element">GStreamer element name, exactly as passed to <c>gst_element_factory_find</c>.</param>
/// <param name="Category">Codec/payloader category the element belongs to. Drives routing in <see cref="CodecMapBuilder"/>.</param>
/// <param name="Available">True iff the probe pipeline reached <c>PAUSED</c>. False when the plugin is missing or the state change failed.</param>
/// <param name="UnavailableReason">Short reason string. Null iff <paramref name="Available"/> is true. Matches the surface in <see cref="RizoCast.Contracts.Source.EncoderEntry.UnavailableReason"/>. Values: <c>"plugin_missing"</c> (plugin DLL absent), <c>"hardware_unsupported"</c> (vendor plugin loaded but the GPU has no engine for this codec — e.g. <c>qsvav1enc</c> on an Intel iGPU without AV1 encode), <c>"factory_create_failed"</c>, <c>"link_failed"</c>, <c>"state_change_failed"</c>, <c>"probe_timeout"</c>, <c>"probe_crashed"</c> (subprocess), <c>"probe_exception:&lt;Type&gt;"</c>, or an extracted GStreamer error message.</param>
/// <param name="Profile">Encoder profile observed during the probe (e.g. <c>"main"</c>). Null for RTP payloaders and audio encoders.</param>
internal sealed record ProbeResult(
    string Element,
    ProbeCategory Category,
    bool Available,
    string? UnavailableReason,
    string? Profile);

/// <summary>
/// Codec / payloader category each probe targets. Combined with the element name, this
/// determines (a) which list in <see cref="RizoCast.Contracts.Source.CodecMap"/> the entry
/// goes into and (b) the vendor/kind hint <see cref="CodecMapBuilder"/> derives from the name.
/// </summary>
internal enum ProbeCategory
{
    /// <summary>AV1 video encoder. Goes into <see cref="RizoCast.Contracts.Source.CodecMapVideo.Av1"/>.</summary>
    VideoAv1,

    /// <summary>H.264 video encoder. Goes into <see cref="RizoCast.Contracts.Source.CodecMapVideo.H264"/>.</summary>
    VideoH264,

    /// <summary>Opus audio encoder. Goes into <see cref="RizoCast.Contracts.Source.CodecMapAudio.Opus"/>.</summary>
    AudioOpus,

    /// <summary>AAC audio encoder. Goes into <see cref="RizoCast.Contracts.Source.CodecMapAudio.Aac"/>.</summary>
    AudioAac,

    /// <summary>AV1 RTP payloader (<c>rtpav1pay</c>). Single-entry slot <see cref="RizoCast.Contracts.Source.RtpPayMap.Av1"/>.</summary>
    RtpAv1,

    /// <summary>H.264 RTP payloader (<c>rtph264pay</c>). Single-entry slot <see cref="RizoCast.Contracts.Source.RtpPayMap.H264"/>.</summary>
    RtpH264,

    /// <summary>Opus RTP payloader (<c>rtpopuspay</c>). Single-entry slot <see cref="RizoCast.Contracts.Source.RtpPayMap.Opus"/>.</summary>
    RtpOpus,

    /// <summary>AAC RTP payloader (<c>rtpmp4apay</c>). Single-entry slot <see cref="RizoCast.Contracts.Source.RtpPayMap.Aac"/>.</summary>
    RtpAac,
}
