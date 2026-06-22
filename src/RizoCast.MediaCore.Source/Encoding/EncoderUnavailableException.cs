using System;

namespace RizoCast.MediaCore.Source.Encoding;

/// <summary>
/// Thrown when the operator-configured encoder element is missing from the GStreamer
/// installation, mismatches the codec, or names a vendor element this build cannot drive
/// (no bitrate-unit/keyframe-property map entry). Mapped to <c>encoder_unavailable</c>
/// (or <c>encoder_codec_mismatch</c>) at the API boundary; carries the offending element
/// name so logs identify the bad config.
/// </summary>
internal sealed class EncoderUnavailableException : InvalidOperationException
{
    public EncoderUnavailableException(string elementName, string? reason = null)
        : base(reason is null
            ? $"Encoder element '{elementName}' is not available in this build."
            : $"Encoder element '{elementName}' unavailable: {reason}")
    {
        ElementName = elementName;
    }

    /// <summary>The element name from <c>encoder.video.element</c> / <c>encoder.audio.element</c> that triggered the failure.</summary>
    public string ElementName { get; }
}

/// <summary>
/// Thrown when a numeric encoder/payloader parameter cannot produce a valid pipeline
/// (e.g. zero-denominator frame rate makes GOP undefined). Mapped to
/// <c>encoder_param_invalid</c> at the API boundary.
/// </summary>
internal sealed class EncoderParamInvalidException : InvalidOperationException
{
    public EncoderParamInvalidException(string parameter, string value, string reason)
        : base($"Encoder parameter '{parameter}'='{value}' is invalid: {reason}")
    {
        Parameter = parameter;
        Value = value;
    }

    public string Parameter { get; }
    public string Value { get; }
}
