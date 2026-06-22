// LL-DASH rework Wave 1 — pure-TS diagnostic collector for ONE dash.js player +
// its media element. No React dependency: a PlaybackPage/AudioMixer owner constructs
// one per player, calls start()/stop(), and reads exportJson(). Sampling is throttled
// (SAMPLE_MS) — NOT per 'timeupdate' — so the hot path stays allocation-light; samples
// land in a fixed-capacity ring buffer (RING_CAP) that overwrites oldest.
//
// dashjs v5 ships ESM with named exports + `export as namespace dashjs` — no default
// export. We match PlaybackPage.tsx: `import * as dashjs` for the runtime namespace
// (events) and named `type MediaPlayerClass` for the player handle.
import * as dashjs from 'dashjs';
import {type MediaPlayerClass} from 'dashjs';

const SAMPLE_MS = 250; // 4 Hz — fine enough for ~0.42 s gap onset, cheap.
const RING_CAP = 4096; // ~17 min at 4 Hz; overwrites oldest, bounded memory.
// A buffered "gap" = a hole between two TimeRanges ahead of currentTime. The known
// tail-chunk-loss signature (memory dash-video-stall-chunkmode-enum) is a gap whose
// onset sits at segPos ≈ .75 (chunk 6-of-8 boundary) of a 1.6 s segment — dash.js
// loses the last ~2 chunks of a live segment, so the hole opens three-quarters into it.
const GAP_EPS = 0.02; // ranges <20 ms apart are contiguous (rounding noise).

/** One throttled telemetry observation of a dash.js player + its media element. */
export interface TelemetrySample {
  t: number; // performance.now() ms
  label: string; // 'primary' | 'audio-1' | ...
  currentTime: number;
  readyState: number; // HTMLMediaElement.readyState 0..4
  bufferLevelVideo: number; // dashMetrics.getCurrentBufferLevel('video')
  bufferLevelAudio: number;
  liveLatency: number; // player.getCurrentLiveLatency()
  gaps: Array<{start: number; end: number}>; // holes ahead of currentTime
  paused: boolean;
}

/** A discrete dash.js playback event (stall/waiting/buffer transitions). */
export interface TelemetryEvent {
  t: number;
  label: string;
  kind: string;
  detail?: string;
}

/**
 * Pure-TS collector bound to one {@link MediaPlayerClass} and its media element.
 * Owner (a React component) drives lifecycle via start()/stop() and harvests
 * exportJson(); the class itself never touches React.
 */
export class DashTelemetryCollector {
  private readonly samples: TelemetrySample[] = [];
  private readonly events: TelemetryEvent[] = [];
  private timer: number | null = null;
  private sampleHead = 0;
  // Registered [eventName, handler] pairs so stop() can player.off() them. Without this,
  // a stop()→start() cycle (e.g. reconnect / player.reset()) double-registers every
  // handler → duplicate event entries + double pushEvent calls (review #3).
  private readonly handlers: Array<[string, (e: unknown) => void]> = [];
  // Explicit field assignment (not TS parameter properties): the project's tsconfig
  // sets `erasableSyntaxOnly`, which forbids constructor-param shorthand.
  private readonly player: MediaPlayerClass;
  private readonly media: HTMLMediaElement;
  private readonly label: string;

  constructor(player: MediaPlayerClass, media: HTMLMediaElement, label: string) {
    this.player = player;
    this.media = media;
    this.label = label;
  }

  start(): void {
    const ev = dashjs.MediaPlayer.events;
    // bind() registers the handler AND records [eventName, handler] so stop() can remove it.
    const bind = (eventName: string, kind: string): void => {
      const handler = (e: unknown): void => this.pushEvent(kind, e);
      this.handlers.push([eventName, handler]);
      this.player.on(eventName, handler);
    };
    bind(ev.PLAYBACK_WAITING, 'waiting');
    bind(ev.PLAYBACK_PLAYING, 'playing');
    bind(ev.PLAYBACK_STALLED, 'stalled');
    bind(ev.BUFFER_EMPTY, 'buffer-empty');
    bind(ev.BUFFER_LOADED, 'buffer-loaded');
    this.timer = window.setInterval(() => this.sample(), SAMPLE_MS);
  }

  stop(): void {
    if (this.timer !== null) {
      window.clearInterval(this.timer);
      this.timer = null;
    }
    // Unsubscribe every handler registered in start() so the collector leaves no live
    // listeners on the player (prevents double-registration on a later start()).
    for (const [eventName, handler] of this.handlers) {
      this.player.off(eventName, handler);
    }
    this.handlers.length = 0;
  }

  private pushEvent(kind: string, e: unknown): void {
    const detail = (e as {mediaType?: string} | undefined)?.mediaType;
    // `exactOptionalPropertyTypes` rejects an explicit `undefined` for an optional
    // field — only set `detail` when the event actually carried a mediaType.
    const event: TelemetryEvent = {t: performance.now(), label: this.label, kind};
    if (detail !== undefined) {
      event.detail = detail;
    }
    this.events.push(event);
  }

  private computeGaps(): Array<{start: number; end: number}> {
    const b = this.media.buffered;
    const ct = this.media.currentTime;
    const gaps: Array<{start: number; end: number}> = [];
    for (let i = 0; i < b.length - 1; i += 1) {
      const gapStart = b.end(i);
      const gapEnd = b.start(i + 1);
      // Only holes AHEAD of the playhead matter for stall analysis.
      if (gapEnd - gapStart > GAP_EPS && gapEnd > ct) {
        gaps.push({start: gapStart, end: gapEnd});
      }
    }
    return gaps;
  }

  private sample(): void {
    const m = this.player.getDashMetrics();
    const s: TelemetrySample = {
      t: performance.now(),
      label: this.label,
      currentTime: this.media.currentTime,
      readyState: this.media.readyState,
      bufferLevelVideo: safe(() => m?.getCurrentBufferLevel('video')),
      bufferLevelAudio: safe(() => m?.getCurrentBufferLevel('audio')),
      liveLatency: safe(() => this.player.getCurrentLiveLatency()),
      gaps: this.computeGaps(),
      paused: this.media.paused,
    };
    // Ring buffer: overwrite oldest past RING_CAP — bounded memory on long soaks.
    if (this.samples.length < RING_CAP) {
      this.samples.push(s);
    } else {
      this.samples[this.sampleHead] = s;
      this.sampleHead = (this.sampleHead + 1) % RING_CAP;
    }
  }

  exportJson(): string {
    // After the ring buffer wraps, the backing array is rotated (oldest at sampleHead).
    // Re-order to chronological on export so the harness can compute consecutive-sample
    // deltas without a spurious jump at the seam (review #5). Allocation is export-time
    // only — never in the hot sampling path.
    const ordered =
      this.samples.length < RING_CAP
        ? this.samples
        : [...this.samples.slice(this.sampleHead), ...this.samples.slice(0, this.sampleHead)];
    return JSON.stringify({label: this.label, samples: ordered, events: this.events});
  }
}

/**
 * Wraps a dash.js metric getter that can throw (e.g. before STREAM_INITIALIZED) or
 * return undefined; yields -1 as a sentinel so samples stay numeric & allocation-free.
 */
function safe(fn: () => number | undefined): number {
  try {
    const v = fn();
    return typeof v === 'number' && Number.isFinite(v) ? v : -1;
  } catch {
    return -1;
  }
}
