using System;
using System.Numerics;
using NWaves.Utils;
using NWaves.Windows;

namespace RizoCast.MediaCore.Source.Pipeline.Anonymize;

/// <summary>
/// Per-channel streaming voice anonymizer implementing the <b>McAdams-coefficient</b> formant
/// transform (the default <see cref="RizoCast.Contracts.Source.VoiceAnonymizationMethod.McAdams"/>;
/// VoicePrivacy 2022 B2 baseline, M. Maouche et al. arXiv:2011.01130). Each analysis frame is:
/// <list type="number">
/// <item>Hann-windowed (analysis window, OLA-normalized).</item>
/// <item>LPC-analyzed (autocorrelation → Levinson-Durbin → polynomial <c>A(z)=1+a₁z⁻¹+…+aₚz⁻ᵖ</c>).</item>
/// <item>Pole-shifted: each complex pole's <i>phase</i> angle φ is raised to the power α
/// (<c>φ → φ^α</c>, magnitude preserved, conjugate symmetry preserved), moving the formants while
/// keeping the speech intelligible. α is randomized per session (no fixed inverse — ADR-0036).</item>
/// <item>Inverse-filtered to a residual excitation, re-synthesized through the <i>shifted</i> all-pole
/// filter, synthesis-windowed, and overlap-added back into the output stream.</item>
/// </list>
///
/// <para>
/// <b>Streaming.</b> The appsink delivers variable-length buffers; this class accumulates them into a
/// frame buffer, processes every full <c>FrameMs</c> frame at <c>HopMs</c> hops, and emits finalized
/// output samples as they leave the overlap region. Total emitted == total received after
/// <see cref="Flush"/>, so stream duration is preserved (the bridge's manual PTS relies on this). The
/// algorithmic delay is one overlap (<c>FrameMs − HopMs</c> ≈ 10 ms at the defaults) — the bounded
/// audio-only latency accepted in ADR-0036 §Decision 3.
/// </para>
///
/// <para>
/// <b>DSP library.</b> NWaves (MIT, pure-managed) supplies the two non-trivial primitives:
/// <see cref="Window.Hann"/> and <see cref="MathUtils.PolynomialRoots"/> (Aberth/Durand-Kerner root
/// finder; verified highest-degree-first coefficient ordering, matching numpy <c>np.roots</c>).
/// Autocorrelation, Levinson-Durbin, the per-pole α transform, and root→polynomial expansion
/// (<c>np.poly</c>) are hand-rolled here so the sign/coefficient conventions are fully under our
/// control. See <see href="../../../docs/adr/0036-source-audio-privacy-voice-anonymization.md">ADR-0036</see>.
/// </para>
/// </summary>
internal sealed class McAdamsVoiceAnonymizer : IVoiceAnonymizer
{
    /// <summary>
    /// Max iterations for <see cref="MathUtils.PolynomialRoots"/> (NWaves Durand-Kerner/Aberth). Run
    /// once per hop, so the cap is on the audio real-time budget — <b>not</b> a free safety margin. The
    /// degree-≈20 LPC polynomial converges to machine precision in well under 50 iterations; the
    /// iteration does NOT reliably early-exit, so a high cap is spent in full to no accuracy gain. A
    /// high cap (e.g. 25000 ≈ 22 ms/frame) drove the DSP sub-real-time, back-pressuring the no-drop
    /// appsink and stalling the shared producer → corrupted audio. 256 is ~0.2 ms/frame with identical
    /// root accuracy.
    /// </summary>
    private const int RootFindingIterations = 256;

    /// <summary>|Imaginary part| above which a pole is treated as complex (real poles — at 0 or π — keep their angle, only the magnitude clamp applies).</summary>
    private const double ComplexPoleTolerance = 1e-7;

    /// <summary>
    /// White-noise compensation added to the zero-lag autocorrelation before Levinson-Durbin. Lifting
    /// r[0] slightly makes the autocorrelation matrix strictly positive-definite, so reflection
    /// coefficients stay |k|&lt;1 → a minimum-phase (stable) <c>A(z)</c>. Without it a near-singular
    /// autocorrelation (e.g. a pure tone) yields poles outside the unit circle → a divergent synthesis
    /// filter. 1e-4 ≈ a −40 dB floor — negligible on speech, decisive on degenerate inputs.
    /// </summary>
    private const double LpcWhiteNoiseFloor = 1e-4;

    /// <summary>
    /// Maximum LPC pole radius (bandwidth expansion). Every pole is clamped to strictly inside the unit
    /// circle so the resynthesis all-pole filter <c>1/A'(z)</c> cannot diverge and its resonance Q is
    /// bounded — belt-and-suspenders with <see cref="LpcWhiteNoiseFloor"/>. 0.998 leaves speech formants
    /// essentially untouched (their poles sit at ~0.9–0.99) while capping any runaway resonance.
    /// </summary>
    private const double MaxPoleRadius = 0.998;

    /// <summary>Frame autocorrelation r[0] (energy) at/below which the frame is treated as silence and passed through unchanged — avoids dividing by ~0 in Levinson-Durbin and pointless root finding on noise.</summary>
    private const double SilenceEnergyFloor = 1e-9;

    /// <summary>
    /// Upper bound on the per-frame resynthesis gain — <b>1.0 = attenuate-only</b>. Energy
    /// normalization only ever reduces a frame, never amplifies. A &gt;1 gain rails on narrow-band
    /// tones: the McAdams shift attenuates the tone, then the boost amplifies the residual/noise floor
    /// to full scale. Attenuate-only guarantees output energy ≤ input energy so the OLA can't rail;
    /// broadband speech preserves LPC energy, so gain sits at ~1 and loudness is retained.
    /// </summary>
    private const double MaxResynthesisGain = 1.0;

    private readonly int _frameLen;     // analysis/synthesis frame length in samples
    private readonly int _hopLen;       // OLA hop in samples
    private readonly int _order;        // LPC order
    private readonly double _alpha;     // McAdams coefficient (per-session randomized)
    private readonly float[] _window;   // OLA window = sqrt(hann / K); applied on both analysis and synthesis

    // ---- Per-frame scratch (allocated once; no steady-state allocation) ----
    private readonly double[] _frame;   // windowed frame, length _frameLen
    private readonly double[] _autocorr;// autocorrelation lags 0.._order
    private readonly double[] _lpc;      // A(z) coeffs, length _order+1, _lpc[0]=1
    private readonly double[] _lpcPrev;  // Levinson-Durbin simultaneous-update snapshot
    private readonly double[] _lpcShifted; // pole-shifted A'(z) coeffs, length _order+1
    private readonly double[] _residual;   // inverse-filter output, length _frameLen
    private readonly double[] _recon;      // synthesis-filter output, length _frameLen
    private Complex[] _polyA;              // root→poly accumulator buffers
    private Complex[] _polyB;

    // ---- Streaming buffers ----
    private float[] _in;     // pending input samples [0.._inLen)
    private int _inLen;
    private readonly float[] _ola; // overlap-add accumulator, length _frameLen; _ola[0] = next output position
    private float[] _out;    // output staging returned to caller; grows as needed
    private int _outLen;

    private long _received;  // total input samples seen (for exact-duration flush)
    private long _emitted;   // total output samples returned

    /// <param name="parameters">Per-session DSP parameters (frame/hop ms, LPC order, randomized α).</param>
    /// <exception cref="InvalidOperationException">A parameter is out of range — surfaces as <c>pipeline_build_failed</c> at producer open (CLAUDE.md §Fail fast; ADR-0036 fail-fast on DSP init).</exception>
    /// <exception cref="NotSupportedException"><see cref="AnonymizerParams.PitchSemitones"/> is non-zero — pitch shift is reserved for a future method (ADR-0036 §Alternatives), not implemented here.</exception>
    public McAdamsVoiceAnonymizer(AnonymizerParams parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        if (parameters.SampleRate <= 0)
        {
            throw new InvalidOperationException($"McAdamsVoiceAnonymizer requires SampleRate > 0; got {parameters.SampleRate}.");
        }
        if (parameters.LpcOrder < 1)
        {
            throw new InvalidOperationException($"McAdamsVoiceAnonymizer requires LpcOrder >= 1; got {parameters.LpcOrder}.");
        }
        if (parameters.HopMs <= 0 || parameters.FrameMs <= parameters.HopMs)
        {
            throw new InvalidOperationException(
                $"McAdamsVoiceAnonymizer requires 0 < HopMs < FrameMs; got FrameMs={parameters.FrameMs}, HopMs={parameters.HopMs}.");
        }
        // PitchSemitones is in the contract for a future phase-vocoder method but is not implemented by
        // McAdams. Fail loud rather than silently ignoring an operator-set value (CLAUDE.md §Fail fast).
        if (parameters.PitchSemitones != 0f)
        {
            throw new NotSupportedException(
                $"McAdamsVoiceAnonymizer does not implement pitch shift (PitchSemitones={parameters.PitchSemitones}); it is reserved for a future method (ADR-0036 §Alternatives). Set audioPrivacy.pitchSemitones=0.");
        }

        _frameLen = (int)((long)parameters.FrameMs * parameters.SampleRate / 1000);
        _hopLen = (int)((long)parameters.HopMs * parameters.SampleRate / 1000);
        _order = parameters.LpcOrder;
        _alpha = parameters.Alpha;

        if (_hopLen < 1 || _frameLen <= _hopLen)
        {
            // Can happen if FrameMs/HopMs are valid in ms but collapse at a very low sample rate.
            throw new InvalidOperationException(
                $"McAdamsVoiceAnonymizer frame/hop collapse at sampleRate={parameters.SampleRate}: frameLen={_frameLen}, hopLen={_hopLen}.");
        }
        if (_order >= _frameLen)
        {
            throw new InvalidOperationException(
                $"McAdamsVoiceAnonymizer requires LpcOrder < frame length; order={_order}, frameLen={_frameLen}.");
        }

        // OLA window (VoicePrivacy reference): wPR = Hann(frame); K = sum(wPR)/hop; win = sqrt(wPR/K).
        // Applied on BOTH analysis and synthesis so win² is the effective OLA weight, and the K
        // normalization makes the overlap-add sum ≈ 1 at 50% hop — no whole-signal peak normalization
        // needed for streaming.
        var hann = Window.Hann(_frameLen);
        double sum = 0;
        for (var i = 0; i < _frameLen; i++) sum += hann[i];
        var k = sum / _hopLen;
        _window = new float[_frameLen];
        for (var i = 0; i < _frameLen; i++) _window[i] = (float)Math.Sqrt(hann[i] / k);

        _frame = new double[_frameLen];
        _autocorr = new double[_order + 1];
        _lpc = new double[_order + 1];
        _lpcPrev = new double[_order + 1];
        _lpcShifted = new double[_order + 1];
        _residual = new double[_frameLen];
        _recon = new double[_frameLen];
        _polyA = new Complex[_order + 1];
        _polyB = new Complex[_order + 1];

        // Input buffer starts at two frames; grows if a single appsink buffer is larger.
        _in = new float[_frameLen * 2];
        _ola = new float[_frameLen];
        _out = new float[_frameLen * 2];
    }

    /// <inheritdoc />
    public ReadOnlySpan<float> Process(ReadOnlySpan<float> monoF32)
    {
        _outLen = 0;
        _received += monoF32.Length;

        // Append incoming samples to the pending input buffer.
        EnsureInputCapacity(_inLen + monoF32.Length);
        monoF32.CopyTo(_in.AsSpan(_inLen));
        _inLen += monoF32.Length;

        // Process every full frame currently available, advancing by one hop each time.
        while (_inLen >= _frameLen)
        {
            ProcessFrame(_in.AsSpan(0, _frameLen));

            // The first hop of the OLA accumulator is now final (no later frame overlaps it).
            EnsureOutputCapacity(_outLen + _hopLen);
            _ola.AsSpan(0, _hopLen).CopyTo(_out.AsSpan(_outLen));
            _outLen += _hopLen;
            _emitted += _hopLen;

            // Slide the OLA accumulator left by one hop; zero the freed tail for the next frame.
            Array.Copy(_ola, _hopLen, _ola, 0, _frameLen - _hopLen);
            Array.Clear(_ola, _frameLen - _hopLen, _hopLen);

            // Drop one hop of consumed input.
            Array.Copy(_in, _hopLen, _in, 0, _inLen - _hopLen);
            _inLen -= _hopLen;
        }

        return _out.AsSpan(0, _outLen);
    }

    /// <inheritdoc />
    public ReadOnlySpan<float> Flush()
    {
        _outLen = 0;

        // Any full frames still buffered (normally none — the steady loop drains them).
        while (_inLen >= _frameLen)
        {
            ProcessFrame(_in.AsSpan(0, _frameLen));
            EnsureOutputCapacity(_outLen + _hopLen);
            _ola.AsSpan(0, _hopLen).CopyTo(_out.AsSpan(_outLen));
            _outLen += _hopLen;
            _emitted += _hopLen;
            Array.Copy(_ola, _hopLen, _ola, 0, _frameLen - _hopLen);
            Array.Clear(_ola, _frameLen - _hopLen, _hopLen);
            Array.Copy(_in, _hopLen, _in, 0, _inLen - _hopLen);
            _inLen -= _hopLen;
        }

        // Emit the remaining tail so total output == total input (exact stream duration). The tail
        // content comes from the OLA accumulator's front (partial sums from the last processed frame);
        // any positions past the accumulator are zero-filled (end-of-stream silence, ms-scale).
        var tail = (int)(_received - _emitted);
        if (tail > 0)
        {
            EnsureOutputCapacity(_outLen + tail);
            var fromOla = Math.Min(tail, _frameLen);
            _ola.AsSpan(0, fromOla).CopyTo(_out.AsSpan(_outLen));
            if (tail > fromOla)
            {
                Array.Clear(_out, _outLen + fromOla, tail - fromOla);
            }
            _outLen += tail;
            _emitted += tail;
        }

        return _out.AsSpan(0, _outLen);
    }

    /// <summary>
    /// Run the full McAdams transform over one <c>_frameLen</c> frame and overlap-add the result into
    /// <see cref="_ola"/>. Silent/degenerate frames pass through windowed (identity), which the OLA
    /// reconstructs faithfully.
    /// </summary>
    private void ProcessFrame(ReadOnlySpan<float> raw)
    {
        // 1. Analysis window into the working frame (double precision for the LPC math).
        for (var i = 0; i < _frameLen; i++)
        {
            _frame[i] = raw[i] * _window[i];
        }

        // 2. Autocorrelation lags 0.._order.
        for (var lag = 0; lag <= _order; lag++)
        {
            double acc = 0;
            for (var n = lag; n < _frameLen; n++)
            {
                acc += _frame[n] * _frame[n - lag];
            }
            _autocorr[lag] = acc;
        }

        // Silence guard: no energy → reconstruct the windowed frame unchanged (residual == frame
        // through an identity filter). Avoids /0 in Levinson-Durbin and meaningless root finding.
        if (_autocorr[0] <= SilenceEnergyFloor)
        {
            for (var i = 0; i < _frameLen; i++)
            {
                _ola[i] += (float)(_frame[i] * _window[i]);
            }
            return;
        }

        // White-noise compensation: lift the zero-lag autocorrelation slightly so the matrix is
        // strictly positive-definite (keeps Levinson-Durbin |k|<1 → stable, minimum-phase A(z)). The
        // ~0.01% bump is negligible for the energy-match gain that reads _autocorr[0] in step 9.
        _autocorr[0] *= 1.0 + LpcWhiteNoiseFloor;

        // 3. Levinson-Durbin → LPC polynomial A(z) = 1 + a₁z⁻¹ + … + aₚz⁻ᵖ.
        LevinsonDurbin();

        // 4. Roots of A(z) = poles of the all-pole vocal-tract filter (highest-degree-first ordering,
        //    matching MathUtils.PolynomialRoots / np.roots — verified empirically).
        var poles = MathUtils.PolynomialRoots(_lpc, RootFindingIterations);

        // 5. McAdams pole-phase shift: φ → φ^α for each complex pole, magnitude + conjugate symmetry
        //    preserved. Real poles (phase 0 or π) are left untouched (as in the VoicePrivacy reference).
        //    Transforming each pole independently by sign(φ)·|φ|^α keeps conjugate pairs symmetric
        //    without relying on the root finder returning them adjacently.
        for (var i = 0; i < poles.Length; i++)
        {
            var p = poles[i];
            // Clamp every pole's radius strictly inside the unit circle (bandwidth expansion) so the
            // synthesis filter is guaranteed stable + bounded-Q regardless of input conditioning.
            var magnitude = Math.Min(p.Magnitude, MaxPoleRadius);
            if (Math.Abs(p.Imaginary) <= ComplexPoleTolerance)
            {
                // Real pole — keep its angle (0 or π), apply only the magnitude clamp.
                poles[i] = Complex.FromPolarCoordinates(magnitude, p.Phase);
                continue;
            }
            var phi = Math.Atan2(p.Imaginary, p.Real); // (−π, π]
            var shifted = Math.Sign(phi) * Math.Min(Math.Pow(Math.Abs(phi), _alpha), Math.PI);
            poles[i] = Complex.FromPolarCoordinates(magnitude, shifted);
        }

        // 6. Expand shifted roots back to a (monic, real) polynomial A'(z) — np.poly.
        PolynomialFromRoots(poles, _lpcShifted);

        // 7. Inverse filter the windowed frame through A(z) → residual excitation (FIR, zero initial
        //    state per frame; valid because the frame is windowed to ~0 at its edges).
        for (var n = 0; n < _frameLen; n++)
        {
            double acc = 0;
            var kMax = Math.Min(_order, n);
            for (var kk = 0; kk <= kMax; kk++)
            {
                acc += _lpc[kk] * _frame[n - kk];
            }
            _residual[n] = acc;
        }

        // 8. Re-synthesize through the shifted all-pole filter 1/A'(z) (IIR, zero initial state).
        for (var n = 0; n < _frameLen; n++)
        {
            var acc = _residual[n];
            var kMax = Math.Min(_order, n);
            for (var kk = 1; kk <= kMax; kk++)
            {
                acc -= _lpcShifted[kk] * _recon[n - kk];
            }
            _recon[n] = acc;
        }

        // 9. Energy-normalize the resynthesized frame to the analysis-frame energy. LPC is
        //    energy-preserving in principle, but the McAdams pole-angle shift reshapes the spectrum and
        //    can change the per-frame gain substantially (extreme for narrow-band tones, which rail to
        //    0 dBFS without this). The VoicePrivacy reference uses a whole-signal peak-normalize, which
        //    is impossible when streaming; per-frame energy match keeps loudness ≈ input on any signal.
        //    `_autocorr[0]` is exactly the analysis-frame energy (Σ windowed-frame²).
        double recEnergy = 0;
        for (var i = 0; i < _frameLen; i++)
        {
            recEnergy += _recon[i] * _recon[i];
        }
        var gain = recEnergy > 1e-12 ? Math.Sqrt(_autocorr[0] / recEnergy) : 0.0;
        if (gain > MaxResynthesisGain)
        {
            gain = MaxResynthesisGain;
        }

        // 10. Synthesis window + overlap-add into the output accumulator. Soft-clamp to the valid F32
        //     PCM range so a rare residual overshoot can't emit out-of-range samples downstream.
        for (var i = 0; i < _frameLen; i++)
        {
            var v = _recon[i] * gain * _window[i];
            if (v > 1.0) v = 1.0;
            else if (v < -1.0) v = -1.0;
            _ola[i] += (float)v;
        }
    }

    /// <summary>
    /// Standard Levinson-Durbin recursion: <see cref="_autocorr"/> (lags 0.._order) →
    /// <see cref="_lpc"/> with <c>_lpc[0]=1</c> and <c>A(z)=1+a₁z⁻¹+…+aₚz⁻ᵖ</c> (librosa/np convention,
    /// so <c>np.roots(_lpc)</c> gives stable poles inside the unit circle). Uses a per-order snapshot
    /// (<see cref="_lpcPrev"/>) for the simultaneous coefficient update — unambiguous, O(p²) with
    /// p≈20 (negligible), and free of the in-place midpoint-aliasing trap.
    /// </summary>
    private void LevinsonDurbin()
    {
        Array.Clear(_lpc, 0, _order + 1);
        _lpc[0] = 1.0;
        var error = _autocorr[0];

        for (var i = 1; i <= _order; i++)
        {
            double acc = _autocorr[i];
            for (var j = 1; j < i; j++)
            {
                acc += _lpc[j] * _autocorr[i - j];
            }
            var reflection = -acc / error;

            Array.Copy(_lpc, _lpcPrev, i); // snapshot a[0..i-1] for the simultaneous update
            for (var j = 1; j < i; j++)
            {
                _lpc[j] = _lpcPrev[j] + reflection * _lpcPrev[i - j];
            }
            _lpc[i] = reflection;

            error *= 1 - reflection * reflection;
            if (error <= 0)
            {
                // Numerical floor (degenerate autocorrelation). Remaining coeffs stay 0 → those poles
                // land at the origin and are ignored as "real" in the shift step. Stop refining.
                break;
            }
        }
    }

    /// <summary>
    /// Expand monic polynomial <c>∏(z − root)</c> into real coefficients (numpy <c>np.poly</c>), writing
    /// <paramref name="dest"/> in <b>highest-degree-first</b> order (<c>dest[0]=1</c> = leading
    /// coefficient, matching <see cref="MathUtils.PolynomialRoots"/> and the filter coefficient
    /// convention <c>A(z)=1+a₁z⁻¹+…</c>). Multiplies the running complex polynomial by each linear factor
    /// <c>(z − root)</c>; imaginary parts cancel for conjugate-symmetric root sets, so only real parts
    /// are kept. <b>Coefficient order is load-bearing</b> — building this ascending instead of descending
    /// (an earlier bug) feeds the synthesis IIR a reversed polynomial → an arbitrary, divergent filter.
    /// </summary>
    private void PolynomialFromRoots(Complex[] roots, double[] dest)
    {
        var current = _polyA;
        var next = _polyB;
        current[0] = Complex.One; // monic leading coefficient (z^p); never modified
        var len = 1; // number of valid coeffs in `current` (degree len-1)

        foreach (var root in roots)
        {
            // Multiply `current` (highest-first) by (z − root): the leading coeff stays, each interior
            // coeff gets −root·(previous), and a new trailing (constant) coeff appears.
            next[0] = current[0];
            for (var i = 1; i < len; i++)
            {
                next[i] = current[i] - root * current[i - 1];
            }
            next[len] = -root * current[len - 1];
            len++;
            (current, next) = (next, current);
        }

        for (var i = 0; i < _order + 1; i++)
        {
            dest[i] = i < len ? current[i].Real : 0.0;
        }
        dest[0] = 1.0; // leading coeff is exactly 1 by construction; pin against fp drift
    }

    private void EnsureInputCapacity(int needed)
    {
        if (_in.Length < needed)
        {
            Array.Resize(ref _in, Math.Max(needed, _in.Length * 2));
        }
    }

    private void EnsureOutputCapacity(int needed)
    {
        if (_out.Length < needed)
        {
            Array.Resize(ref _out, Math.Max(needed, _out.Length * 2));
        }
    }
}
