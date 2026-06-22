using System;

namespace RizoCast.Source.IntegrationTests;

/// <summary>
/// Goertzel-based single-frequency detector that fires <see cref="OnBurst"/> when the
/// 8 kHz audio burst injected by the source's test-mode appsrc shows up on the wire.
/// Per-channel state is tracked outside this class — one detector instance per channel.
///
/// <para>
/// <b>Algorithm.</b> Standard Goertzel recurrence for a single bin:
/// <list type="bullet">
/// <item><c>k = floor(0.5 + N * targetFreq / sampleRate)</c></item>
/// <item><c>ω = 2π·k/N</c>; coefficient <c>c = 2·cos(ω)</c></item>
/// <item>Per sample: <c>s₀ = sample + c·s₁ − s₂; s₂ = s₁; s₁ = s₀</c></item>
/// <item>After N samples: <c>power = s₁² + s₂² − c·s₁·s₂</c></item>
/// </list>
/// At sampleRate=48 kHz, targetFreq=3 kHz, integration window of 2400 samples (50 ms),
/// k = 150, c = 2·cos(2π·150/2400) ≈ 1.84. The window is a sliding integrator
/// reset after each fire — every <see cref="IntegrationSamples"/> samples we compute
/// power, compare against <see cref="PowerThreshold"/>, fire if above, then reset.
/// </para>
///
/// <para>
/// <b>Hysteresis.</b> After firing, suppress retriggers for
/// <see cref="SuppressionSamples"/> (500 ms) to avoid counting a single 100 ms burst as
/// multiple overlapping detections.
/// </para>
/// </summary>
internal sealed class BurstDetector
{
    /// <summary>50 ms @ 48 kHz. Long enough to integrate most of a 100 ms burst; short enough that adjacent bursts (10 s apart) never overlap.</summary>
    public const int IntegrationSamples = 2400;

    /// <summary>500 ms @ 48 kHz. Single 100 ms burst should fire exactly once; the 500 ms gap is comfortably under any reasonable BurstIntervalSec ≥ 1 s.</summary>
    public const int SuppressionSamples = 24_000;

    /// <summary>
    /// Power threshold. Pure 0.7-amplitude 3 kHz burst over 2400 samples yields Goertzel
    /// power ≈ (0.7 · 2400 / 2)² ≈ 7e5. Off-frequency routing tones (300-1700 Hz)
    /// contribute negligibly (Goertzel band-pass at 3 kHz attenuates them ~40 dB; the
    /// nearest tone at 1700 Hz is &gt; 1 kHz / ~65 bins away).
    /// 1e5 sits well between, leaving 7× margin against burst signal and 100× margin
    /// against typical baseline.
    /// </summary>
    public const double PowerThreshold = 1e5;

    private readonly double _sampleRate;
    private readonly double _coefficient;
    private double _s1;
    private double _s2;
    private int _samplesAccumulated;
    private int _suppressionRemaining;

    public event Action<BurstEvent>? OnBurst;

    public sealed record BurstEvent(double EstimatedPower, int SampleOffsetInWindow);

    public BurstDetector(double sampleRate, double targetFrequencyHz)
    {
        _sampleRate = sampleRate;
        var k = (int)Math.Round(IntegrationSamples * targetFrequencyHz / sampleRate);
        var omega = 2.0 * Math.PI * k / IntegrationSamples;
        _coefficient = 2.0 * Math.Cos(omega);
    }

    /// <summary>
    /// Feed a buffer of mono samples. Fires <see cref="OnBurst"/> 0..N times depending
    /// on how many integration windows + suppression intervals elapse.
    /// </summary>
    public void Feed(ReadOnlySpan<float> samples)
    {
        for (var i = 0; i < samples.Length; i++)
        {
            // Suppression countdown — we skip both integrating AND processing while in
            // the post-burst dead zone. This keeps the next-burst detection latency
            // bounded by SuppressionSamples (≤ 500 ms) regardless of buffer cadence.
            if (_suppressionRemaining > 0)
            {
                _suppressionRemaining--;
                continue;
            }

            var s0 = samples[i] + _coefficient * _s1 - _s2;
            _s2 = _s1;
            _s1 = s0;
            _samplesAccumulated++;

            if (_samplesAccumulated >= IntegrationSamples)
            {
                var power = _s1 * _s1 + _s2 * _s2 - _coefficient * _s1 * _s2;
                if (power > PowerThreshold)
                {
                    OnBurst?.Invoke(new BurstEvent(power, i));
                    _suppressionRemaining = SuppressionSamples;
                }
                // Reset accumulator every integration window — sliding it would mean
                // re-detecting the same burst across overlapping windows.
                _samplesAccumulated = 0;
                _s1 = 0;
                _s2 = 0;
            }
        }
    }
}
