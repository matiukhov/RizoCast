/**
 * Default values and normalisation for optional SourceConfig blocks plus the new-source
 * factory seeds shared by lib/poolModel.ts.
 *
 * Per the ADR-0057 rework the global testMode / confidentiality / audioPrivacy /
 * instrumentation blocks are GONE from SourceConfig — the processing defaults below are now
 * the per-device `devices[].processing` seeds (DeviceEditor Processing section, W10.10 J2),
 * not global-config backfills.
 *
 * All defaults mirror the C# record defaults so the UI round-trip is consistent
 * (ADR-0035 / ADR-0036 / ADR-0057).
 */

import type {
  AudioPrivacyConfig,
  ConfidentialityConfig,
  DesktopCaptureConfig,
  InstrumentationConfig,
  IpCameraConfig,
  SourceConfig,
  TestAudioConfig,
  VideoFormat,
} from '../api/contracts';

/** Mirrors InstrumentationConfig C# defaults — seed for `devices[].processing.instrumentation` (ADR-0057 (c)). */
export const INSTRUMENTATION_DEFAULT: InstrumentationConfig = {
  overlay: { enabled: false },
  burst: { enabled: false, intervalSec: 10 },
};

/**
 * Mirrors ConfidentialityConfig C# defaults (ADR-0035): YuNet detector,
 * detect every 4 frames, 320 px downscale, 0.4 margin, Gaussian 64-cell, score 0.6.
 * Seed for `devices[].processing.confidentiality` (ADR-0057 (c)); only `enabled`/preset
 * knobs surface in the UI, the rest ride these defaults.
 */
export const CONFIDENTIALITY_DEFAULT: ConfidentialityConfig = {
  enabled: false,
  detector: 'yunet',
  detectEveryNFrames: 4,
  downscaleWidth: 320,
  marginPercent: 0.4,
  method: 'gaussian',
  kernelSize: 64,
  confidenceThreshold: 0.6,
};

/**
 * Mirrors AudioPrivacyConfig C# defaults (ADR-0036): McAdams, α∈[1.15,1.2],
 * 12 ms frame / 4 ms hop / LPC 20 / 0 semitones.
 * Seed for `devices[].processing.audioPrivacy` (ADR-0057 (c)).
 */
export const AUDIO_PRIVACY_DEFAULT: AudioPrivacyConfig = {
  enabled: false,
  method: 'mcadams',
  mcAdamsAlphaMin: 1.15,
  mcAdamsAlphaMax: 1.2,
  frameMs: 12,
  hopMs: 4,
  lpcOrder: 20,
  pitchSemitones: 0,
};

/**
 * Mirrors C# IpCameraConfig defaults (ADR-0038/0039). Empty url, no credentials, TCP
 * interleaved transport, passthrough mode (operator default — retransmits the encoded camera
 * stream with no decode → no preview/face-blur/overlay). Only meaningful for a video pool source
 * whose kind === 'ipcamera'; carries addressing only, never codec facts.
 */
export const IP_CAMERA_DEFAULT: IpCameraConfig = {
  url: '',
  username: null,
  password: null,
  transport: 'tcp',
  mode: 'passthrough',
};

/**
 * Mirrors C# DesktopCaptureConfig defaults (ADR-0040). monitorIndex 0 = first monitor (not the
 * element-default -1 — the operator picks an explicit monitor in the UI), 30 fps, cursor hidden. The
 * whole monitor is captured at its NATIVE resolution (resolved at runtime) — the operator configures
 * only the frame rate. Materialised as the new-source factory seed (lib/poolModel.ts) for 'desktop'.
 */
export const DESKTOP_DEFAULT: DesktopCaptureConfig = {
  monitorIndex: 0,
  frameRate: 30,
  showCursor: false,
};

/**
 * Default test-video profile (mirrors C# TestSourceDefaults.Video — 720p30 NV12). Seed for a fresh
 * 'test-video' pool source (ADR-0057 (b)); the UI's test-profile preset dropdown (lib/testProfiles.ts)
 * overwrites it.
 */
export const TEST_VIDEO_DEFAULT: VideoFormat = {
  width: 1280,
  height: 720,
  frameRate: '30/1',
  pixelFormat: 'NV12',
  bitDepth: 8,
};

/** Default test-audio profile: stereo routing tones (ADR-0057 (b)). Seed for a fresh 'test-audio' source. */
export const TEST_AUDIO_DEFAULT: TestAudioConfig = {
  channelCount: 2,
};

// ─── Face-blur preset helpers (W10.10 J2 DeviceEditor Processing section) ─────────────────

/**
 * Named blur strength presets surfaced in the DeviceEditor Processing section.
 * Maps to `ConfidentialityConfig.kernelSize` (larger = stronger blur — the ROI is downscaled to
 * ~ROI/kernelSize cells then upscaled). Only `kernelSize` varies; all other fields ride
 * {@link CONFIDENTIALITY_DEFAULT}. Hand-matched to ADR-0035 sample values.
 */
export type BlurPresetId = 'low' | 'normal' | 'max';

const BLUR_KERNEL_SIZE: Record<BlurPresetId, number> = {
  low: 32,
  normal: 64,
  max: 128,
};

/**
 * Build a `ConfidentialityConfig` with `enabled: true` and the preset's `kernelSize`.
 * All other fields come from {@link CONFIDENTIALITY_DEFAULT} so a round-trip through the API
 * preserves detector/margin/etc. defaults the operator never needs to touch (ADR-0035).
 */
export function resolveBlurPreset(presetId: BlurPresetId): ConfidentialityConfig {
  return {
    ...CONFIDENTIALITY_DEFAULT,
    enabled: true,
    kernelSize: BLUR_KERNEL_SIZE[presetId],
  };
}

/**
 * Reverse mapping: given a `ConfidentialityConfig`, return the nearest preset id by finding the
 * preset whose `kernelSize` is closest to `cfg.kernelSize`. Used to initialize the preset
 * dropdown when loading an existing device whose `kernelSize` was set by a previous save.
 */
export function nearestBlurPreset(cfg: ConfidentialityConfig): BlurPresetId {
  const ids: BlurPresetId[] = ['low', 'normal', 'max'];
  let best: BlurPresetId = 'normal';
  let bestDiff = Infinity;
  for (const id of ids) {
    const diff = Math.abs(cfg.kernelSize - BLUR_KERNEL_SIZE[id]);
    if (diff < bestDiff) {
      bestDiff = diff;
      best = id;
    }
  }
  return best;
}

// ─── Config normalisation ────────────────────────────────────────────────────────────────────

/**
 * Fills in optional blocks that may be null/absent in on-disk configs. Returns fresh objects —
 * react-hook-form mutates draft values during dirty-tracking and would otherwise contaminate
 * future form mounts if we returned the module-level constants directly.
 *
 * The pre-ADR-0057 backfills (testMode, global confidentiality/audioPrivacy/instrumentation,
 * audio.layout) are GONE with their config blocks — per the greenfield rule the old shapes are
 * not parsed at all.
 */
export function normalizeSourceConfig(cfg: SourceConfig): SourceConfig {
  let out = cfg;
  // Split pools + devices (ADR-0057 (a)): the C# contract defaults these to empty arrays, but a
  // hand-authored minimal document may omit the keys (undefined at runtime even though the
  // contract type says non-optional) — backfill empty arrays so the pool/device pages stay
  // null-safe. Read through a loose view that makes the keys optional, keeping `=== undefined`
  // valid under strict tsc.
  const view = out as {
    videoSources?: SourceConfig['videoSources'];
    audioSources?: SourceConfig['audioSources'];
    devices?: SourceConfig['devices'];
  };
  if (view.videoSources === undefined || view.audioSources === undefined || view.devices === undefined) {
    out = {
      ...out,
      videoSources: view.videoSources ?? [],
      audioSources: view.audioSources ?? [],
      devices: view.devices ?? [],
    };
  }
  return out;
}
