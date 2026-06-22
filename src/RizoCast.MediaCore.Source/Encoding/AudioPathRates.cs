namespace RizoCast.MediaCore.Source.Encoding;

/// <summary>
/// Single source of truth for the audio pipeline's <em>working sample rate</em> — the rate the producer
/// resamples captured PCM to (via <c>audioresample</c>) and every device encoder encodes at, so the device's
/// native rate is irrelevant downstream
/// (<see href="../../../../docs/adr/0053-source-native-audio-capture-working-rate.md">ADR-0053</see>).
///
/// <para>
/// Constant 48 kHz (<see href="../../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057 (f)</see>):
/// with per-device codec mixing the rate can't depend on codec choice, and Opus mandates 48 kHz anyway
/// (<c>opusenc</c> caps + fixed RTP clock, RFC 7587/7845 —
/// <see href="../../../../docs/adr/0051-opus-encoder-output-pinned-48khz.md">ADR-0051</see>); AAC handles it too.
/// </para>
/// </summary>
internal static class AudioPathRates
{
    /// <summary>Opus's mandatory sample rate (RFC 7587/7845; <c>opusenc</c> sink caps). See ADR-0051.</summary>
    internal const int OpusSampleRate = 48000;

    /// <summary>The constant working sample rate (ADR-0057 (f): <c>workingRate = 48000</c> unconditionally, for both device audio codecs).</summary>
    internal const int WorkingRate = OpusSampleRate;
}
