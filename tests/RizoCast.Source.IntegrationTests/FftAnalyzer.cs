using System;
using MathNet.Numerics.IntegralTransforms;

namespace RizoCast.Source.IntegrationTests;

/// <summary>
/// Single-shot dominant-frequency detector. Used by the routing-tone verification: for a
/// given accumulated PCM buffer per channel, find which frequency bin holds the most
/// energy and report it.
///
/// <para>
/// <b>Window size.</b> 4096 samples @ 48 kHz → 11.72 Hz FFT-bin width. Routing tones are
/// spaced 200 Hz apart (300, 500, 700, ...) → ~17 bins between adjacent peaks. Easily
/// resolved with a Hann window's main-lobe width of ~3 bins.
/// </para>
///
/// <para>
/// <b>Hann window.</b> Applied to reduce spectral leakage from non-periodic boundaries
/// of the captured PCM. Without it, a 300 Hz tone sampled across 4096 samples (≈85 ms)
/// would have non-integer cycle count → energy smeared across multiple bins. The Hann
/// envelope tapers both ends to zero, eliminating the boundary discontinuity.
/// </para>
/// </summary>
internal static class FftAnalyzer
{
    public const int WindowSize = 4096;

    /// <summary>
    /// Apply Hann window + forward-real FFT to <paramref name="samples"/> and return the
    /// frequency in Hz of the bin with maximum magnitude. <paramref name="samples"/> must
    /// have at least <see cref="WindowSize"/> values; only the LAST <see cref="WindowSize"/>
    /// are analysed (so a long accumulator can be fed in directly without trimming).
    /// </summary>
    /// <param name="samples">Mono PCM in [-1.0, 1.0]. Channel selection / extraction is the caller's job.</param>
    /// <param name="sampleRate">Sample rate of the source — used to convert bin index → Hz.</param>
    public static double DetectDominantFrequency(ReadOnlySpan<float> samples, int sampleRate)
    {
        if (samples.Length < WindowSize)
        {
            throw new ArgumentException(
                $"Need at least {WindowSize} samples for FFT, got {samples.Length}.",
                nameof(samples));
        }

        // MathNet's Fourier.ForwardReal takes a double[] in-place (real input becomes
        // packed complex output in the same array, length N+2). The trailing 2 entries
        // store the Nyquist bin's complex value per the packed-real convention.
        var windowed = new double[WindowSize + 2];
        var start = samples.Length - WindowSize;
        for (var i = 0; i < WindowSize; i++)
        {
            // Hann: 0.5 * (1 - cos(2π * i / (N - 1))). Standard symmetric form.
            var w = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (WindowSize - 1)));
            windowed[i] = samples[start + i] * w;
        }

        Fourier.ForwardReal(windowed, WindowSize);

        // Packed-real output layout: bin k's complex value is (windowed[2k], windowed[2k+1]).
        // We scan bins 1..N/2 (skip DC; tones we expect are well above 0 Hz). Magnitude
        // is sqrt(re² + im²); we compare magnitude-squared to avoid the sqrt in the loop.
        var bestBin = 1;
        var bestMagSq = 0.0;
        var halfBins = WindowSize / 2;
        for (var k = 1; k < halfBins; k++)
        {
            var re = windowed[2 * k];
            var im = windowed[2 * k + 1];
            var magSq = re * re + im * im;
            if (magSq > bestMagSq)
            {
                bestMagSq = magSq;
                bestBin = k;
            }
        }

        return (double)bestBin * sampleRate / WindowSize;
    }
}
