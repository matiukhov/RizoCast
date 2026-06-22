using System;
using RizoCast.Contracts.Source;

namespace RizoCast.MediaCore.Source.Pipeline.Anonymize;

/// <summary>
/// Per-channel streaming voice anonymizer — the DSP seam behind <see cref="VoiceAnonymizerBridge"/>
/// (<see href="../../../docs/adr/0036-source-audio-privacy-voice-anonymization.md">ADR-0036</see> §Decision 5).
/// One instance per channel; holds overlap-add (OLA) + framing state across the appsink's variable-length
/// buffers, turning raw chunks into a contiguous anonymized stream. <see cref="VoiceAnonymizerFactory"/> maps
/// the closed <see cref="VoiceAnonymizationMethod"/> enum to implementations (today only
/// <see cref="McAdamsVoiceAnonymizer"/>).
/// </summary>
internal interface IVoiceAnonymizer
{
    /// <summary>
    /// Push F32 mono samples, receive anonymized output. The returned span may be shorter (early calls fill
    /// the first analysis frame) or longer (one call may flush several frames). It is backed by an instance-owned
    /// reusable buffer valid only until the next <see cref="Process"/>/<see cref="Flush"/>, so consume it before
    /// re-invoking. Streaming OLA — no per-call allocation in steady state.
    /// </summary>
    ReadOnlySpan<float> Process(ReadOnlySpan<float> monoF32);

    /// <summary>
    /// Flush the trailing OLA tail at pipeline close so emitted sample count equals received count (preserving
    /// duration). EOS only; a few ms of reduced-amplitude tail is fine for best-effort (ADR-0036 §Consequences).
    /// Same reuse-until-next-call lifetime as <see cref="Process"/>.
    /// </summary>
    ReadOnlySpan<float> Flush();
}

/// <summary>
/// Immutable DSP parameters for an <see cref="IVoiceAnonymizer"/>, derived once per session from
/// <see cref="AudioPrivacyConfig"/> + the capture <see cref="AudioFormat.SampleRate"/>, with
/// <see cref="Alpha"/> already randomized per session (<see cref="VoiceAnonymizerBridge"/>). Sample
/// counts (frame/hop length) are computed by the implementation from the ms values + sample rate.
/// </summary>
/// <param name="SampleRate">Capture sample rate (Hz). Frame/hop sample lengths derive from this.</param>
/// <param name="FrameMs">LPC analysis frame length in ms (must be &gt; <paramref name="HopMs"/>).</param>
/// <param name="HopMs">Overlap-add hop in ms (must be &gt; 0 and &lt; <paramref name="FrameMs"/>).</param>
/// <param name="LpcOrder">Linear-prediction order (number of spectral-envelope poles; must be &gt;= 1).</param>
/// <param name="Alpha">McAdams coefficient α applied to complex-pole phase angles (already drawn from the per-session range).</param>
/// <param name="PitchSemitones">Optional post-transform pitch shift in semitones. <b>Reserved — must be 0 in this release</b> (the McAdams formant transform alone removes the voiceprint); non-zero fails fast at producer open. See ADR-0036 §Decision 5.</param>
internal sealed record AnonymizerParams(
    int SampleRate,
    int FrameMs,
    int HopMs,
    int LpcOrder,
    double Alpha,
    float PitchSemitones);

/// <summary>
/// Maps a <see cref="VoiceAnonymizationMethod"/> to its <see cref="IVoiceAnonymizer"/>. Unhandled methods throw
/// (fail loud, no silent substitution; CLAUDE.md §Fail fast), mirroring <c>FaceDetectorFactory</c>.
/// </summary>
internal static class VoiceAnonymizerFactory
{
    /// <summary>Create a fresh per-channel anonymizer for <paramref name="method"/> with <paramref name="parameters"/>.</summary>
    /// <exception cref="InvalidOperationException">The method is not implemented, or the parameters are out of range (validated by the concrete ctor — surfaces as <c>pipeline_build_failed</c>).</exception>
    public static IVoiceAnonymizer Create(VoiceAnonymizationMethod method, AnonymizerParams parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return method switch
        {
            VoiceAnonymizationMethod.McAdams => new McAdamsVoiceAnonymizer(parameters),
            // No silent fallback — a method added to the enum without an implementation must fail loud.
            _ => throw new InvalidOperationException(
                $"VoiceAnonymizerFactory has no implementation for method '{method}'. Add one when the enum grows (ADR-0036 §Alternatives)."),
        };
    }
}
