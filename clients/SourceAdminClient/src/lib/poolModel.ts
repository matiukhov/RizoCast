/**
 * Phase 10 pool / virtual-device model helpers (ADR-0042/0043/0044, reshaped by ADR-0057).
 *
 * Pure functions shared by the Sources + Devices pages and the DeviceEditor:
 *  - computed layout + quadrant geometry (layout derives from videoSourceIds.length; index =
 *    quadrant — ADR-0057 (e)) — the single source of truth the picker, runnability hint, and
 *    server's `CheckDeviceRunnability` agree on.
 *  - new-source / new-device factory defaults (ADR-0057 (g): ids auto-generated, names from
 *    the hardware map — the operator never types either).
 *  - the derived audio track-plan hint (channels concatenated, chunked ≤4 → N tracks).
 */

import type {
  AudioPoolSource,
  AudioSourceKindToken,
  VideoPoolSource,
  VideoSourceKindToken,
  VirtualDevice,
  ViewLayoutToken,
} from '../api/contracts';
import { DESKTOP_DEFAULT, IP_CAMERA_DEFAULT, TEST_AUDIO_DEFAULT, TEST_VIDEO_DEFAULT } from './configDefaults';

/** Operator-facing label for a video source kind (used in lists + the add-picker). */
export function videoSourceKindLabel(kind: VideoSourceKindToken): string {
  switch (kind) {
    case 'local-capture': return 'Local capture';
    case 'ipcamera': return 'IP camera (RTSP)';
    case 'desktop': return 'Desktop / screen';
    case 'test-video': return 'Test video';
  }
}

/** Operator-facing label for an audio source kind. */
export function audioSourceKindLabel(kind: AudioSourceKindToken): string {
  switch (kind) {
    case 'mic': return 'Microphone';
    case 'test-audio': return 'Test audio';
  }
}

/**
 * Client-side mirror of the server's `SourceConfigRunnability.CheckVideoSourceRunnability`
 * (SourceConfigRunnability.cs) — returns the dotted field tokens that block THIS video source from
 * opening, or an empty array when it is runnable. Used by the source editor save guard so the UI
 * cannot persist a source that the runtime gate would later reject (closing the "save a source
 * without a format" hole, Path 2). The token vocabulary is kept identical to the server so the
 * operator sees the same names in the editor as in `GET /api/devices` missingFields.
 */
export function checkVideoSourceRunnable(source: VideoPoolSource): string[] {
  const missing: string[] = [];
  switch (source.kind) {
    case 'local-capture':
      if (!source.deviceId) missing.push('deviceId');
      if (source.videoFormat == null) missing.push('videoFormat');
      break;
    case 'ipcamera':
      // URL is the only required field for both modes; decode no longer needs a format — the
      // camera-native shape flows through and per-device composition resizes (ADR-0039 amend 2026-06-21).
      if (!source.ipCamera?.url?.trim()) missing.push('ipCamera.url');
      break;
    case 'desktop':
      if (source.desktop == null) missing.push('desktop');
      break;
    case 'test-video':
      if (source.testVideo == null) missing.push('testVideo');
      break;
  }
  return missing;
}

/**
 * Client-side mirror of the server's `SourceConfigRunnability.CheckAudioSourceRunnability`. Returns
 * the blocking field tokens for an audio source (empty = runnable). Drives the audio source editor
 * save guard (Path 2).
 */
export function checkAudioSourceRunnable(source: AudioPoolSource): string[] {
  const missing: string[] = [];
  switch (source.kind) {
    case 'mic':
      if (!source.deviceId) missing.push('deviceId');
      if (source.audioFormat == null) missing.push('audioFormat');
      break;
    case 'test-audio':
      if (source.testAudio == null || source.testAudio.channelCount < 1) missing.push('testAudio.channelCount');
      break;
  }
  return missing;
}

/**
 * Computed layout for a device's video source count (ADR-0057 (e); mirrors C#
 * `VirtualDeviceLayout.ComputedLayout`): 1 → '1-up', 2 → '2-up', 3..4 → '2x2' (with 3 the fourth
 * quadrant stays background-black). Layout is never stored — the index in `videoSourceIds` is the
 * quadrant.
 *
 * A count of 0 is reachable only for an audio-only device (ADR-0058): such a device derives no
 * video geometry — DeviceEditor / DevicesPage gate every layout badge on `videoSourceIds.length > 0`,
 * so this function is never called with 0 in a visible path. The `<= 1` branch still returns '1-up'
 * defensively, but that value is never rendered for an audio-only device.
 */
export function computedLayout(videoSourceCount: number): ViewLayoutToken {
  if (videoSourceCount <= 1) return '1-up';
  if (videoSourceCount === 2) return '2-up';
  return '2x2';
}

/**
 * Quadrant geometry for a (computed) layout: how many cells it composites and how the grid is
 * shaped. `cols`/`rows` drive the picker's CSS grid; `quadrantCount` is the number of grid slots
 * (a 3-source device renders a 2×2 grid with the fourth slot black).
 */
export interface LayoutGeometry {
  cols: number;
  rows: number;
  quadrantCount: number;
}

/** Resolve the {@link LayoutGeometry} for a layout token. */
export function layoutGeometry(layout: ViewLayoutToken): LayoutGeometry {
  switch (layout) {
    case '1-up': return { cols: 1, rows: 1, quadrantCount: 1 };
    case '2-up': return { cols: 2, rows: 1, quadrantCount: 2 };
    case '2x2': return { cols: 2, rows: 2, quadrantCount: 4 };
  }
}

/** Operator-facing label for a (computed, read-only) layout token. */
export function layoutLabel(layout: ViewLayoutToken): string {
  switch (layout) {
    case '1-up': return 'Single (1-up)';
    case '2-up': return 'Side by side (2-up)';
    case '2x2': return 'Grid (2×2)';
  }
}

/**
 * Generate a fresh pool-local source id: `<prefix>-` + 4 random lowercase hex chars, retried until
 * unique against `existing` (ADR-0057 (g): ids are internal, auto-generated, never operator-typed
 * or shown). The `vs-`/`as-` prefixes are a UI convention only — the contract does not rely on them
 * (producer keying is made side-explicit server-side in W10.8 H1).
 */
export function generateSourceId(prefix: 'vs' | 'as' | 'dev', existing: string[]): string {
  const taken = new Set(existing);
  // Bounded retry: 4 hex chars = 65536 ids per pool; collisions are vanishingly rare at operator
  // pool sizes, but loop defensively rather than return a duplicate.
  for (;;) {
    let hex = '';
    for (let i = 0; i < 4; i++) {
      hex += Math.floor(Math.random() * 16).toString(16);
    }
    const id = `${prefix}-${hex}`;
    if (!taken.has(id)) return id;
  }
}

/**
 * Maximum channels packed into a single output audio track. The device audio lane concatenates the
 * picked audio sources' channels and chunks them into tracks of at most this many channels
 * (ADR-0043 audio track plan). Kept as a constant so the hint math and any future producer-side
 * check read one number.
 */
export const MAX_CHANNELS_PER_TRACK = 4;

/**
 * Derive the audio track plan for a device's ordered audio-source selection: concatenate each
 * picked source's channel count (in list order), then chunk the running total into tracks of ≤
 * {@link MAX_CHANNELS_PER_TRACK} channels. Returns the per-track channel counts. A source with an
 * unknown channel count contributes 0; empty selection → no tracks (video-only device).
 *
 * This is a HINT only — the authoritative plan is computed server-side at mount; the UI shows it
 * so the operator understands how many tracks their source ordering yields.
 */
export function deriveTrackPlan(channelCounts: number[]): number[] {
  const total = channelCounts.reduce((sum, c) => sum + Math.max(0, c), 0);
  if (total <= 0) return [];
  const tracks: number[] = [];
  let remaining = total;
  while (remaining > 0) {
    const take = Math.min(MAX_CHANNELS_PER_TRACK, remaining);
    tracks.push(take);
    remaining -= take;
  }
  return tracks;
}

/**
 * Build a fresh VIDEO pool source of the requested kind with sane addressing defaults so RHF's
 * nested register paths (ipCamera.*, desktop.*, testVideo.*) resolve immediately. `id` comes from
 * {@link generateSourceId}('vs', …) and `name` from the hardware map / URL / auto "Test video N" —
 * never typed by the operator (ADR-0057 (g)). Fresh objects — never share the module-level
 * DEFAULT constants (RHF mutates drafts during dirty-tracking).
 */
export function newVideoPoolSource(kind: VideoSourceKindToken, id: string, name: string): VideoPoolSource {
  return {
    id,
    name,
    kind,
    deviceId: kind === 'local-capture' ? '' : null,
    // Only the kind's own addressing/profile block is non-null; the rest are ignored by the host
    // for this kind (the source is flat + discriminated by kind — ADR-0057 (a)).
    ipCamera: kind === 'ipcamera' ? { ...IP_CAMERA_DEFAULT } : null,
    desktop: kind === 'desktop' ? { ...DESKTOP_DEFAULT } : null,
    videoFormat: null,
    testVideo: kind === 'test-video' ? { video: { ...TEST_VIDEO_DEFAULT } } : null,
  };
}

/** Audio-pool counterpart of {@link newVideoPoolSource} (`id` from generateSourceId('as', …)). */
export function newAudioPoolSource(kind: AudioSourceKindToken, id: string, name: string): AudioPoolSource {
  return {
    id,
    name,
    kind,
    deviceId: kind === 'mic' ? '' : null,
    audioFormat: null,
    testAudio: kind === 'test-audio' ? { ...TEST_AUDIO_DEFAULT } : null,
  };
}

/**
 * Build a fresh, empty virtual device (ADR-0057 shape). Both source lists start EMPTY — the
 * operator must add at least one video source via the picker before the editor's commit guard
 * (videoSourceIds.length > 0) unlocks. Seeding a placeholder `['']` would defeat that guard (an
 * empty-string id passes the length check yet resolves to no VideoPoolSource → device commits as
 * permanently not-runnable / mount 404 with no UI signal). Defaults: H.264 4 Mbps 30 fps GOP 1.6 s
 * (ADR-0029 LL-DASH cadence alignment), AAC 128 kbps, 1280×720 canvas.
 */
export function newVirtualDevice(name: string): VirtualDevice {
  return {
    id: generateSourceId('dev', []),
    name,
    // Default prefix shown/edited as the literal "devices" (not a blank fallback) so the operator
    // sees the effective leading segment and can change OR clear it (empty string → no prefix).
    mountPrefix: 'devices',
    videoSourceIds: [],
    audioSourceIds: [],
    video: { codec: 'h264', bitrateKbps: 4000, frameRateFps: 30, gopSeconds: 1.6 },
    // 48 kHz default matches the working rate (ADR-0068): no extra resample, and it is the only
    // legal value for Opus (forced server-side) so switching codec needs no rate fix-up at creation.
    audio: { codec: 'aac', bitrateKbps: 128, sampleRate: 48000 },
    output: { width: 1280, height: 720 },
    processing: null,
  };
}
