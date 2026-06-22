/**
 * UI-only presets for the two best-effort privacy bridges (face blur — ADR-0035; voice anonymization
 * — ADR-0036). A preset is purely a SourceAdminClient convenience: selecting one writes resolved
 * values into the EXISTING SourceConfig fields (confidentiality.kernelSize/marginPercent,
 * audioPrivacy.mcAdamsAlphaMin/Max). There is no `preset` field in the contract and the host/producer
 * are unchanged — they keep reading the granular knobs.
 *
 * The PRESET is the authoritative operator control; the knobs are derived from it. The form holds the
 * picked preset in component state (not reverse-derived every render). On first load it snaps to the
 * NEAREST preset via the match helpers below — there is deliberately no 'custom' state: an operator
 * hand-edit of source.config.json simply shows as whichever preset it is closest to, and the next save
 * re-normalizes the knobs to that preset. This avoids the old failure where merely switching the audio
 * device (→ new capture sample rate → SR-relative α no longer round-trips) bounced the dropdown to
 * 'custom'; instead the held preset's α is re-resolved for the new rate, keeping the perceived strength.
 *
 * Presets control ONLY perceptual strength (operator decision 2026-05-29): blur cell size + margin for
 * video, McAdams α range for audio. All other knobs (detector / cadence / downscale / confidence;
 * frame / hop / LPC order) keep their CONFIDENTIALITY_DEFAULT / AUDIO_PRIVACY_DEFAULT values and remain
 * JSON-editable.
 */

export type PresetId = 'low' | 'normal' | 'max';

/** The three selectable presets in increasing-strength order. There is no derived 'custom'. */
export const PRESET_IDS = ['low', 'normal', 'max'] as const;

// ---------------------------------------------------------------------------------------------------
// Video — face blur. KernelSize is the obscuring CELL size in px (FaceBlurProcessor downscales the ROI
// to ROI/cell cells then upscales): BIGGER cell ⇒ fewer cells across the face ⇒ STRONGER obscuring.
// marginPercent expands each detected box (bigger = safer coverage of jaw/hairline). 'normal' mirrors
// the C# ConfidentialityConfig defaults (cell 64, margin 0.4).
// ---------------------------------------------------------------------------------------------------
interface BlurPresetValues {
  kernelSize: number;
  marginPercent: number;
}

const BLUR_PRESETS: Record<PresetId, BlurPresetValues> = {
  low: { kernelSize: 32, marginPercent: 0.25 },
  normal: { kernelSize: 64, marginPercent: 0.4 },
  max: { kernelSize: 128, marginPercent: 0.6 },
};

/** Resolve a blur preset to the granular fields it writes. */
export function resolveBlurPreset(id: PresetId): BlurPresetValues {
  return { ...BLUR_PRESETS[id] };
}

/**
 * Snap stored blur values to the NEAREST preset (never 'custom'). Used only to initialise the
 * dropdown from saved config; a config written by this UI matches a preset exactly, a hand-edit
 * resolves to whichever preset it is closest to. Distance normalises cell size by the 'normal'
 * cell (64 px) so it is comparable to the 0..1 margin term.
 */
export function nearestBlurPreset(kernelSize: number, marginPercent: number): PresetId {
  let best: PresetId = 'normal';
  let bestDist = Infinity;
  for (const id of PRESET_IDS) {
    const p = BLUR_PRESETS[id];
    const dist = Math.abs(p.kernelSize - kernelSize) / 64 + Math.abs(p.marginPercent - marginPercent);
    if (dist < bestDist) {
      bestDist = dist;
      best = id;
    }
  }
  return best;
}

// ---------------------------------------------------------------------------------------------------
// Audio — voice anonymization. The McAdams shift φ → φ^α acts on pole ANGLE, which is Nyquist-relative,
// so a FIXED α produces a different (even reversed, below ~1.15) perceived formant shift at a different
// capture sample rate (measured 2026-05-29). Presets are therefore anchored at a 16 kHz reference and
// rescaled to the capture sample rate so 'normal' feels the same on a 16 k or a 48 k microphone. The
// anchor preserves the per-formant shift ratio φ^(α−1) at a reference formant f_ref:
//   α(SR) = 1 + (α16k − 1) · ln(φ16k) / ln(φSR),   φ = 2π·f_ref/SR.
// 'normal' @16k = [1.15, 1.20] — the operator-ratified bass-leaning range (Phase 5 gate 2026-05-29).
// ---------------------------------------------------------------------------------------------------
interface VoiceAlpha16k {
  min: number;
  max: number;
}

const VOICE_PRESETS: Record<PresetId, VoiceAlpha16k> = {
  low: { min: 1.08, max: 1.11 },
  normal: { min: 1.15, max: 1.2 },
  max: { min: 1.25, max: 1.32 },
};

/** Reference sample rate the preset α ranges are authored at. */
const VOICE_REF_SR = 16000;
/** Reference formant (Hz) whose shift ratio is held constant across sample rates (~mid voiced energy). */
const VOICE_REF_HZ = 1000;

/**
 * Rescale a 16 kHz-anchored α to the actual capture sample rate so the perceived formant shift is
 * sample-rate invariant. Clamped to [1.0, 2.0]: α ≤ 1 would flip the effect direction (brighter), and
 * an over-large α over-shifts / worsens the onset-attack softening.
 */
function scaleAlphaForSampleRate(alpha16k: number, sampleRate: number): number {
  if (!Number.isFinite(sampleRate) || sampleRate <= 0) {
    return alpha16k;
  }
  const lnRef = Math.log((2 * Math.PI * VOICE_REF_HZ) / VOICE_REF_SR);
  const lnSr = Math.log((2 * Math.PI * VOICE_REF_HZ) / sampleRate);
  // φ ≈ 1 (SR ≈ 2π·f_ref ≈ 6283 Hz) drives ln(φSR) → 0 → unstable division; fall back to the anchor.
  if (!Number.isFinite(lnSr) || Math.abs(lnSr) < 1e-6) {
    return alpha16k;
  }
  const alpha = 1 + (alpha16k - 1) * (lnRef / lnSr);
  return Math.min(2.0, Math.max(1.0, alpha));
}

/** 4-decimal rounding keeps the written config tidy and the round-trip match robust. */
function round4(x: number): number {
  return Math.round(x * 1e4) / 1e4;
}

interface VoicePresetValues {
  mcAdamsAlphaMin: number;
  mcAdamsAlphaMax: number;
}

/** Resolve a voice preset to its α range at the given capture sample rate (SR-aware). */
export function resolveVoicePreset(id: PresetId, sampleRate: number): VoicePresetValues {
  const p = VOICE_PRESETS[id];
  return {
    mcAdamsAlphaMin: round4(scaleAlphaForSampleRate(p.min, sampleRate)),
    mcAdamsAlphaMax: round4(scaleAlphaForSampleRate(p.max, sampleRate)),
  };
}

/**
 * Snap stored α to the NEAREST voice preset at the given capture sample rate (never 'custom'). Used
 * only to initialise the dropdown from saved config. The caller holds the picked preset in state and
 * re-resolves α on sample-rate change, so this is NOT re-run to "re-derive" the preset on a device
 * switch (which is exactly what used to bounce it to 'custom', since α is SR-relative).
 */
export function nearestVoicePreset(alphaMin: number, alphaMax: number, sampleRate: number): PresetId {
  let best: PresetId = 'normal';
  let bestDist = Infinity;
  for (const id of PRESET_IDS) {
    const r = resolveVoicePreset(id, sampleRate);
    const dist = Math.abs(r.mcAdamsAlphaMin - alphaMin) + Math.abs(r.mcAdamsAlphaMax - alphaMax);
    if (dist < bestDist) {
      bestDist = dist;
      best = id;
    }
  }
  return best;
}
