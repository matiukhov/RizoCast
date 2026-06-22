/**
 * UI-only test-source profiles. A profile is a SourceAdminClient convenience: selecting one writes
 * resolved values into a test-video source's granular `testVideo.video` field
 * (ADR-0057 (b): test sources are pool kinds; the global test mode is gone). There is no `profile`
 * field in the contract — the host reads the granular fields. On load the editor snaps to the
 * NEAREST profile (there is no derived 'custom'); a hand-edited source.config.json simply shows as
 * whichever profile it is closest to.
 *
 * Audio channel count is NOT part of these profiles — it lives on the AudioPoolSource
 * `testAudio.channelCount` field and is edited independently in the audio source editor.
 *
 * All profiles are NV12 8-bit (the only format the synthetic videotestsrc bin produces).
 */

import type { VideoFormat } from '../api/contracts';
import { videoFormatKey } from './format';

export type TestProfileId = '480p30' | '720p30' | '1080p30' | '1080p60';

/** The selectable profiles in increasing-cost order. There is no derived 'custom'. */
export const TEST_PROFILE_IDS = ['480p30', '720p30', '1080p30', '1080p60'] as const;

interface TestProfileDef {
  label: string;
  video: VideoFormat;
}

function video(width: number, height: number, frameRate: string): VideoFormat {
  return { width, height, frameRate, pixelFormat: 'NV12', bitDepth: 8 };
}

const TEST_PROFILES: Record<TestProfileId, TestProfileDef> = {
  '480p30':  { label: '480p 30 fps',  video: video(854,  480,  '30/1') },
  '720p30':  { label: '720p 30 fps',  video: video(1280, 720,  '30/1') },
  '1080p30': { label: '1080p 30 fps', video: video(1920, 1080, '30/1') },
  '1080p60': { label: '1080p 60 fps', video: video(1920, 1080, '60/1') },
};

/** Display label for a profile id. */
export function testProfileLabel(id: TestProfileId): string {
  return TEST_PROFILES[id].label;
}

/** Resolve a profile id to a VideoFormat (fresh object — never share the module-level constant). */
export function resolveTestProfile(id: TestProfileId): VideoFormat {
  return { ...TEST_PROFILES[id].video };
}

/** Parse a GStreamer fraction frame-rate string ("30/1") to fps; 0 on malformed input. */
function parseFps(frameRate: string): number {
  const [num, den] = frameRate.split('/');
  const n = Number(num);
  const d = Number(den ?? '1');
  return Number.isFinite(n) && Number.isFinite(d) && d !== 0 ? n / d : 0;
}

/**
 * Snap a stored test-video VideoFormat to the NEAREST profile (never 'custom'). Used only to
 * initialise the dropdown from saved config; a config written by this UI matches a profile
 * exactly, a hand-edit resolves to the closest by pixel area then fps. A null VideoFormat falls
 * back to the host's 720p30 default.
 */
export function nearestTestProfile(videoFormat: VideoFormat | null): TestProfileId {
  // null → host default 720p30 NV12 (see C# TestSourceDefaults.Video).
  const vf: VideoFormat = videoFormat ?? { width: 1280, height: 720, frameRate: '30/1', pixelFormat: 'NV12', bitDepth: 8 };
  const key = videoFormatKey(vf);
  // Exact match first — a profile-written config always lands here.
  for (const id of TEST_PROFILE_IDS) {
    if (videoFormatKey(TEST_PROFILES[id].video) === key) return id;
  }
  // Off-profile hand-edit: pick the closest. Area normalised by 1 MP, fps by 30, so each term is ~O(1).
  const area = vf.width * vf.height;
  const fps = parseFps(vf.frameRate);
  let best: TestProfileId = '720p30';
  let bestDist = Infinity;
  for (const id of TEST_PROFILE_IDS) {
    const p = TEST_PROFILES[id].video;
    const dist =
      Math.abs(p.width * p.height - area) / 1_000_000 +
      Math.abs(parseFps(p.frameRate) - fps) / 30;
    if (dist < bestDist) {
      bestDist = dist;
      best = id;
    }
  }
  return best;
}
