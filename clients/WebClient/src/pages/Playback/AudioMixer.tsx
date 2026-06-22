// Namespace import — see PlaybackPage.tsx top comment for rationale.
import * as dashjs from 'dashjs';
import {type MediaPlayerClass, type MediaPlayerSettingClass} from 'dashjs';
import { useEffect, useRef, useState } from 'react';
import { DashTelemetryCollector } from './dashTelemetry';

/**
 * Web Audio mixer driven by the DASH MPD's audio shape (ADR-0057 (i), ADR-0043).
 * PlaybackPage derives <c>channelCounts</c> — one entry per audio AdaptationSet,
 * each the track's channel count decoded from <c>AudioChannelConfiguration</c> —
 * via dash.js manifest events and mounts this component whenever the shape has
 * more than one cell: multi-track, multi-channel on a single track (e.g. plain
 * stereo), or both. A single mono track bypasses the mixer. Audio shape is a
 * MEDIA-PLANE fact — never read from Source config (CLAUDE.md §Control vs media
 * plane); per ADR-0043 devices emit one ≤4-channel audio track per RTSP audio
 * stream, so tracks may have HETEROGENEOUS channel counts.
 *
 * <para>
 * <b>Routing model.</b> All N tracks flow through the shared
 * <see cref="AudioContext"/> owned by <see cref="PlaybackPage"/>. Track 0 is the
 * primary <c>&lt;video&gt;</c>'s audio captured via <c>createMediaElementSource</c>;
 * tracks 1..N-1 each get a hidden <c>&lt;audio&gt;</c> element + dedicated
 * dash.js sub-player wired to the matching audio AdaptationSet (the sub-player
 * branch is skipped entirely when N=1). Track <c>t</c> is fanned into
 * <c>channelCounts[t]</c> per-channel <c>GainNode</c>s (channel splitter → gain
 * → destination). Each per-channel gain is MONO and connects straight to the
 * destination; Web Audio up-mixes that mono signal to ALL output speakers (no
 * per-channel→per-speaker pinning), and the gains sum at the destination with no
 * limiter/normalization (most original sound — operator preference). The result:
 * per-channel <b>enable / gain</b> controls work uniformly across all tracks,
 * every enabled channel is audible on every speaker, with row labels
 * <c>Track T (C ch)</c> / <c>Track T ch.C</c> (1-based).
 * </para>
 *
 * <para>
 * <b>Transparent Play/Stop.</b> Sub-players initialize with <c>autoPlay=true</c>
 * inside this effect. Since G4 the mixer mounts on the primary player's
 * STREAM_INITIALIZED (shape derivation) rather than synchronously inside the
 * Play click — autoplay still succeeds because the Play click gave the page
 * STICKY user activation (Chrome allows subsequent unmuted <c>play()</c> calls
 * after any qualifying gesture on the page) and the AudioContext was created
 * inside that gesture. No separate "Enable extra tracks" button.
 * </para>
 *
 * <para>
 * <b>A/V sync.</b> Each sub-player runs its OWN dash.js liveCatchup against the
 * same MPD <c>suggestedPresentationDelay</c> as the primary, so every track
 * independently converges on the same live edge — that is the steady-state sync.
 * The 250 ms tick + transport listeners only propagate play/pause and perform a
 * COARSE safety hard-seek when drift exceeds 1 s (a real desync). We do NOT trim
 * the sub's playbackRate per-tick anymore: that layered a 3rd controller over the
 * two liveCatchup controllers and injected the primary's wobbling rate into the
 * sub, causing audible tempo wobble + ~1/s thrashing seeks on heavier (e.g.
 * multichannel-Opus) tracks.
 * </para>
 *
 * <para>
 * <b>Sub-player track selection.</b> dash.js exposes per-AdaptationSet selection
 * via two hooks (<see href="https://dashif.org/dash.js/pages/usage/track-selection.html"/>):
 * <c>registerCustomCapabilitiesFilter</c> blocks video Representations so a
 * sub-player only buffers its audio set, and
 * <c>setCustomInitialTrackSelectionFunction</c> pre-picks the matching audio
 * track before the first segment fetch. After STREAM_INITIALIZED we confirm
 * the choice with <c>setCurrentTrack</c>.
 * </para>
 *
 * <para>
 * <b>CORS rule</b> (MDN, <c>createMediaElementSource</c>): if the media element
 * lacks <c>crossOrigin="anonymous"</c>, the graph silently outputs zero. Set
 * defensively even though Receiver serves DASH same-origin.
 * </para>
 */

const SYNC_INTERVAL_MS = 250;
// Resync threshold — 5 s. The sub is hard-seeked to the video clock ONLY on a user scrub
// or a CATASTROPHIC (>5 s) desync. It must NOT seek on ordinary drift: a seek flushes the
// sub's MediaElement buffer → rebuffer from empty → audible freeze. Earlier thresholds
// (250 ms, then 1 s) fired constantly while the primary's liveCatchup was still converging
// to a changed liveDelay (primary/sub latency differed >1 s transiently) → buf sawtoothed
// to 0 (the freezes seen in [mixer-latency] buf=n/a). We also never trim playbackRate: each
// sub-player runs its OWN dash.js liveCatchup against the same liveDelay as the primary, so
// the tracks converge on the same latency on their own. The old per-tick rate-nudge layered
// a 3rd controller on top of the two liveCatchups and injected the primary's ±8 % wobbling
// rate into the sub → audible tempo wobble. Seeking is now a coarse safety net only; each
// player's liveDelay + liveCatchup owns
// steady-state alignment.
const SYNC_RESYNC_THRESHOLD = 5.0;

interface ChannelSetting {
  enabled: boolean;
  gain: number;
}

function channelKey(trackIndex: number, channelIndex: number): string {
  return `t${trackIndex}c${channelIndex}`;
}

// Default mix: EVERY channel of EVERY track starts enabled (operator request —
// "display and control all channels of all tracks"). Earlier we defaulted to
// only Track 1 ch.1 audible; the operator wants the full set live on Play so
// nothing appears missing/uncontrollable. There is no limiter/normalization on
// the sum (operator wants the most original sound) — if all-on ever clips, the
// per-channel gain sliders are the manual headroom control. channelCounts[t] =
// channel count of track t (MPD-derived, may differ per track per ADR-0043).
function defaultChannelSettings(channelCounts: number[]): Record<string, ChannelSetting> {
  const out: Record<string, ChannelSetting> = {};
  channelCounts.forEach((channelCount, t) => {
    for (let c = 0; c < channelCount; c += 1) {
      out[channelKey(t, c)] = { enabled: true, gain: 1 };
    }
  });
  return out;
}

function effectiveGain(setting: ChannelSetting): number {
  return setting.enabled ? setting.gain : 0;
}

interface TrackGraph {
  splitter: ChannelSplitterNode;
  gains: GainNode[];
  // Present only for tracks 1..N-1 (track 0 reuses the visible <video>).
  subPlayer?: MediaPlayerClass;
  audioEl?: HTMLAudioElement;
}

interface AudioMixerProps {
  audioContext: AudioContext;
  // Resolves to a stable MediaElementAudioSourceNode for the given media
  // element. createMediaElementSource can only be called ONCE per element per
  // AudioContext, so the parent caches the node and we reuse across
  // Play/Stop cycles within the same AudioContext lifetime.
  getOrCreateSource: (element: HTMLMediaElement) => MediaElementAudioSourceNode;
  videoEl: HTMLVideoElement;
  primaryPlayer: MediaPlayerClass;
  mpdUrl: string;
  // Channel count per audio track, in MPD AdaptationSet order — derived by
  // PlaybackPage from dash.js getTracksFor('audio') + AudioChannelConfiguration
  // (media-plane facts, ADR-0057 (i)). The parent keeps the array identity
  // stable across manifest refreshes; this component additionally keys its
  // graph rebuild off the SERIALIZED shape so even a fresh-but-equal array
  // cannot re-mount the sub-players.
  channelCounts: number[];
  // Target live-edge delay (seconds) — the configured DashConfig.LiveDelayMs. Pinned
  // EXPLICITLY on each sub-player (streaming.delay.liveDelay) so it holds the same
  // latency behind the live edge as the primary. useSuggestedPresentationDelay alone
  // proved insufficient for the audio-only sub-players: their LOLP liveCatchup chased
  // to the very edge and long-polled not-yet-written segments (heavy-track stutter,
  // confirmed via the dash-serve `longpoll-hit` diagnostic). An explicit liveDelay
  // makes liveCatchup TARGET this latency instead of the edge.
  liveDelaySeconds: number;
  // LL-DASH rework Wave 1 — hand PlaybackPage a STABLE getter for this mixer's
  // per-sub-player telemetry collectors (keyed by track index). Called exactly
  // once with a getter that closes over the ref, so PlaybackPage can harvest
  // sub-player exportJson() headlessly (autonomy requirement 2026-06-18) without
  // PlaybackPage owning the sub-players' lifecycle. Optional so the mixer renders
  // standalone in any future context that doesn't need telemetry.
  registerCollectors?: (getter: () => Map<number, DashTelemetryCollector>) => void;
}

// Audio sub-player dash.js settings — mirror of the primary's buildDashSettings (PlaybackPage):
// pin liveDelay = DashConfig.liveDelayMs client-side and ignore the MPD (classic-live, no ATO →
// dash.js never enters LL mode, see PlaybackPage header). Each sub-player MUST hold the SAME delay
// as the primary so all audio tracks converge on the same live edge.
function buildSubPlayerSettings(liveDelaySeconds: number): MediaPlayerSettingClass {
  return {
    streaming: {
      delay: {
        liveDelay: liveDelaySeconds,
        useSuggestedPresentationDelay: false
      },
      liveCatchup: {
        enabled: true,
        maxDrift: 0.5,
        playbackRate: {
          min: -0.1,
          max: 0.1
        }
      }
    }
  };
}

export function AudioMixer({
  audioContext,
  getOrCreateSource,
  videoEl,
  primaryPlayer: _primaryPlayer,
  mpdUrl,
  channelCounts,
  liveDelaySeconds,
  registerCollectors,
}: AudioMixerProps): React.JSX.Element | null {
  // _primaryPlayer is used by the diagnostic latency logger (effect below, after the
  // refs/trackCount are declared) to compare the primary's live latency against each
  // sub-player's — the rest of the component drives transport from the visible
  // <video> element, not this reference.

  const audioElementsRef = useRef<Map<number, HTMLAudioElement>>(new Map());
  const graphsRef = useRef<Map<number, TrackGraph>>(new Map());
  // LL-DASH rework Wave 1 — per-sub-player telemetry collectors keyed by track
  // index. Held in a ref (NOT state) so the 250 ms sampling never triggers a
  // React render. Created/destroyed in the SAME graph-build effect that owns the
  // sub-players (keyed off shapeKey), so a Playback-mode toggle never churns them.
  const subCollectorsRef = useRef<Map<number, DashTelemetryCollector>>(new Map());
  // Hand PlaybackPage a stable getter ONCE on mount so it can export sub-player
  // telemetry headlessly. registerCollectors identity is irrelevant after the
  // first call — the getter closes over the ref, whose contents stay live.
  useEffect(() => {
    registerCollectors?.(() => subCollectorsRef.current);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
  const syncTimerRef = useRef<number | undefined>(undefined);
  // Latest live-delay target, read by the graph-build effect when seeding a NEW
  // sub-player via a ref — so the build effect does NOT depend on liveDelaySeconds and
  // a value settling after the one-shot config fetch never re-mounts the subs.
  const liveDelaySecondsRef = useRef(liveDelaySeconds);
  liveDelaySecondsRef.current = liveDelaySeconds;

  const trackCount = channelCounts.length;
  // Serialized shape — the ONLY graph-affecting dependency derived from
  // channelCounts. Effects below key off this string instead of the array so a
  // new-but-value-equal array (defensive parent copy, future refactors) can
  // never tear down and rebuild the Web Audio graph / sub-players.
  const shapeKey = channelCounts.join('x');
  // Latest per-track counts for the graph-build effect, read via ref so the
  // effect's dependency stays the value-stable shapeKey (same ref idiom as
  // liveDelaySecondsRef). Identical values whenever shapeKey is unchanged.
  const channelCountsRef = useRef(channelCounts);
  channelCountsRef.current = channelCounts;

  // DIAGNOSTIC (temporary): every 2 s log the ACTUAL live latency dash.js settled on
  // for the primary and each sub-player, so we can see whether the configured liveDelay
  // (3.2 s) is honoured or liveCatchup keeps players at the edge. The dash-serve server
  // log shows waitMs=0 always (server never blocks) but a1 oscillating disk-closed/
  // live-inflight — i.e. the player hovers at the live edge. This confirms client-side
  // which latency each player runs at; remove once tuned.
  useEffect(() => {
    if (trackCount <= 1) return undefined;
    const fmt = (p: MediaPlayerClass | undefined): string => {
      try {
        const l = p?.getCurrentLiveLatency?.();
        return typeof l === 'number' && Number.isFinite(l) ? `${l.toFixed(2)}s` : 'n/a';
      } catch {
        return 'err';
      }
    };
    const bufLen = (p: MediaPlayerClass | undefined): string => {
      try {
        const b = (p?.getBufferLength as ((t: string) => number) | undefined)?.('audio');
        return typeof b === 'number' && Number.isFinite(b) ? `${b.toFixed(1)}s` : 'n/a';
      } catch {
        return 'err';
      }
    };
    const id = window.setInterval(() => {
      const vt = videoEl.currentTime;
      const subs = Array.from(graphsRef.current.entries())
        .filter(([, g]) => g.subPlayer)
        .map(([t, g]) => {
          // skew = audioEl.currentTime − video.currentTime: positive ⇒ this audio track
          // is AHEAD of the video by that many seconds (the A/V desync we're chasing).
          const at = g.audioEl?.currentTime ?? Number.NaN;
          const skew = Number.isFinite(at) ? (at - vt).toFixed(2) : 'n/a';
          return `t${t}=${fmt(g.subPlayer)} skew=${skew}s rate=${(g.audioEl?.playbackRate ?? 0).toFixed(3)} buf=${bufLen(g.subPlayer)}`;
        })
        .join(' | ');
      // eslint-disable-next-line no-console
      console.info(`[mixer-latency] primary=${fmt(_primaryPlayer)} vt=${vt.toFixed(2)} | ${subs}`);
    }, 2000);
    return () => window.clearInterval(id);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [trackCount, _primaryPlayer]);

  const [settings, setSettings] = useState<Record<string, ChannelSetting>>(() =>
    defaultChannelSettings(channelCounts),
  );

  // Re-seed defaults when the MPD-derived shape changes (e.g. a new session
  // exposes a different device/track set). Keyed off shapeKey — value-equal
  // arrays must not wipe the operator's slider state.
  useEffect(() => {
    setSettings(defaultChannelSettings(channelCountsRef.current));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [shapeKey]);

  // Build the full multi-track audio graph + sub-players on mount, tear down
  // on unmount. We deliberately depend only on the stable identities of
  // audioContext/videoEl/mpdUrl + the serialized shape — primaryPlayer changes
  // on every Play but this effect runs once per Play because the parent
  // re-mounts AudioMixer (shape resets to null on player swap, unmounting us).
  useEffect(() => {
    // Build the primary track's graph for any shape the parent decided is
    // worth a mixer (at least one non-trivial axis). Critically, we must NOT
    // early-return when trackCount===1: the parent calls
    // getOrCreateSource(videoEl) only via this component, so creating a
    // MediaElementAudioSourceNode without wiring it to destination would mute
    // the visible <video> for single-track multichannel shapes (Web Audio
    // rerouting hijacks the native HTMLMediaElement audio path).
    const ctx = audioContext;
    const builtTracks: number[] = [];
    // Per-track channel counts captured at build time (ref keeps the effect's
    // dependency on the value-stable shapeKey — see channelCountsRef comment).
    const counts = channelCountsRef.current;

    const buildChannelChain = (
      source: MediaElementAudioSourceNode,
      initialSettings: ChannelSetting[],
      channelCount: number,
    ): {
      splitter: ChannelSplitterNode;
      gains: GainNode[];
    } => {
      const splitter = ctx.createChannelSplitter(channelCount);
      const gains: GainNode[] = [];
      source.connect(splitter);
      for (let c = 0; c < channelCount; c += 1) {
        const gain = ctx.createGain();
        gain.gain.value = effectiveGain(initialSettings[c] ?? { enabled: false, gain: 1 });
        splitter.connect(gain, c);
        // Route every channel's MONO gain straight into ctx.destination. A
        // 1-channel signal connected into the 2-channel destination is up-mixed
        // by Web Audio (speakers interpretation) to BOTH L and R equally, so every
        // enabled channel is heard from all output speakers — NOT pinned to one
        // speaker by its source-channel index. The old gain.connect(merger,0,c)
        // mapped channel c → merger bus c → speaker c, so ch.1 was left-only and
        // ch.2 right-only; that per-channel→per-speaker layout is exactly the bug.
        //
        // No master limiter / normalization: the operator wants the most original
        // sound after the split, so the per-channel gains sum straight at the
        // destination (a DynamicsCompressor was tried but its limiting coloured the
        // mix audibly). Summing several hot channels can clip — accepted trade-off;
        // per-channel gain sliders are the manual headroom control if needed.
        gain.connect(ctx.destination);
        gains.push(gain);
      }
      return { splitter, gains };
    };

    // Track 0 — primary <video>.
    try {
      const primarySource = getOrCreateSource(videoEl);
      // Defensive 1-channel floor: counts[0] is always present when the parent
      // mounts us (shape derived before mount), but an empty array must not
      // build a zero-way splitter (Web Audio throws on channel count 0).
      const primaryChannels = counts[0] ?? 1;
      const primaryInitial: ChannelSetting[] = [];
      for (let c = 0; c < primaryChannels; c += 1) {
        primaryInitial.push(settings[channelKey(0, c)] ?? { enabled: c === 0, gain: 1 });
      }
      const chain = buildChannelChain(primarySource, primaryInitial, primaryChannels);
      graphsRef.current.set(0, chain);
      builtTracks.push(0);
    } catch {
      // createMediaElementSource throws if the element is already bound to a
      // different AudioContext. We surface nothing here — the visible video
      // continues to play through its native HTMLMediaElement audio path,
      // just without per-channel control. The primary error reporter on the
      // playback page would already have caught a real playback failure.
    }

    // Tracks 1..N-1 — hidden <audio> + dash.js sub-player. Each track carries
    // its OWN channel count (heterogeneous per ADR-0043 — one ≤4-channel track
    // per device audio stream).
    for (let t = 1; t < counts.length; t += 1) {
      const trackChannels = counts[t] ?? 1;
      const audioEl = audioElementsRef.current.get(t);
      if (!audioEl) continue;

      audioEl.muted = false;
      audioEl.preload = 'auto';
      audioEl.crossOrigin = 'anonymous';

      const subPlayer = dashjs.MediaPlayer().create();
      // Apply sub-player dash.js settings at init. Read the live-delay via ref so this graph-build
      // effect does NOT depend on liveDelaySeconds (a settling value must not re-mount subs); the
      // live-delay effect below re-applies the settled value live.
      (subPlayer.updateSettings as (s: unknown) => void)(buildSubPlayerSettings(liveDelaySecondsRef.current));

      // Block video Representations so this sub-player only fetches its audio set.
      (subPlayer.registerCustomCapabilitiesFilter as (fn: (rep: unknown) => boolean) => void)(
        (rep) => {
          const r = rep as { mediaInfo?: { type?: string | null } | null };
          return r.mediaInfo?.type !== 'video';
        },
      );
      // Pre-select audio AdaptationSet index `t` before the first fetch.
      (subPlayer.setCustomInitialTrackSelectionFunction as (fn: (tracks: unknown[]) => unknown[]) => void)(
        (tracks) => {
          const arr = tracks as Array<{ type?: string }>;
          if (arr[0]?.type === 'audio') {
            return [arr[t] ?? arr[0]];
          }
          return arr;
        },
      );
      subPlayer.on(dashjs.MediaPlayer.events.STREAM_INITIALIZED, () => {
        // Re-confirm the selection after dash.js parses the MPD — protects
        // against drift between custom selection callback and the runtime
        // MediaInfo array order on edge MPD shapes.
        const audioTracks = subPlayer.getTracksFor('audio');
        if (audioTracks[t]) {
          subPlayer.setCurrentTrack(audioTracks[t] as never);
        }
      });

      // autoPlay=true here is safe — we are inside the React commit phase
      // triggered by the user's Play click (which also created `audioContext`),
      // so Chrome's autoplay heuristic sees a recent user gesture.
      subPlayer.initialize(audioEl, mpdUrl, true);
      void audioEl.play().catch(() => undefined);

      // Per-sub-player collector (multi-audio N>1 verify). Label by track index so the
      // harness attributes a buffered-gap to a specific audio AdaptationSet.
      const subCollector = new DashTelemetryCollector(subPlayer, audioEl, `audio-${t}`);
      subCollectorsRef.current.set(t, subCollector);
      subCollector.start();

      try {
        const subSource = getOrCreateSource(audioEl);
        const subInitial: ChannelSetting[] = [];
        for (let c = 0; c < trackChannels; c += 1) {
          subInitial.push(settings[channelKey(t, c)] ?? { enabled: false, gain: 1 });
        }
        const chain = buildChannelChain(subSource, subInitial, trackChannels);
        graphsRef.current.set(t, { ...chain, subPlayer, audioEl });
        builtTracks.push(t);
      } catch {
        // Same fallback as for the primary — log nothing, sub-player will
        // still emit audio natively from its hidden <audio> element if the
        // graph can't be wired (won't be per-channel, but won't be silent).
        graphsRef.current.set(t, {
          splitter: ctx.createChannelSplitter(trackChannels),
          gains: [],
          subPlayer,
          audioEl,
        });
      }
    }

    void ctx.resume();

    syncTimerRef.current = window.setInterval(() => alignSubAudio(false), SYNC_INTERVAL_MS);

    return () => {
      if (syncTimerRef.current !== undefined) {
        window.clearInterval(syncTimerRef.current);
        syncTimerRef.current = undefined;
      }
      builtTracks.forEach((t) => {
        const graph = graphsRef.current.get(t);
        if (!graph) return;
        // Stop + drop this track's collector BEFORE reset() so it removes its
        // player listeners while the sub-player is still alive (created/destroyed
        // in lock-step with the sub-player — never on a Playback-mode toggle).
        const subCollector = subCollectorsRef.current.get(t);
        if (subCollector) {
          subCollector.stop();
          subCollectorsRef.current.delete(t);
        }
        if (graph.subPlayer) {
          try { graph.subPlayer.reset(); } catch { /* already torn down */ }
        }
        // Disconnect the cached MediaElementAudioSourceNode's outputs so the
        // splitter we built can be GC'd. createMediaElementSource cannot be
        // re-called, so the source itself stays alive in the parent cache —
        // next Play re-connects it through a fresh splitter via the
        // buildChannelChain path. Without this disconnect, the source holds
        // strong refs to disposed splitters and the output list grows
        // unbounded across Play→Stop→Play cycles.
        const sourceEl: HTMLMediaElement | undefined = t === 0 ? videoEl : graph.audioEl;
        if (sourceEl) {
          try { getOrCreateSource(sourceEl).disconnect(); } catch { /* ignore */ }
        }
        try { graph.splitter.disconnect(); } catch { /* ignore */ }
        graph.gains.forEach((gain) => { try { gain.disconnect(); } catch { /* ignore */ } });
        if (graph.audioEl) {
          graph.audioEl.pause();
          graph.audioEl.removeAttribute('src');
          graph.audioEl.load();
        }
      });
      graphsRef.current.clear();
    };
    // alignSubAudio is captured by closure; settings is intentionally read
    // via the stable settings-gain effect below, not re-running the whole
    // graph build on every slider tick. shapeKey (value-stable) stands in for
    // channelCounts so the graph rebuilds ONLY on a real MPD shape change.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [audioContext, getOrCreateSource, videoEl, mpdUrl, shapeKey]);

  // Mirror a settled live-delay value onto every live sub-player WITHOUT re-mounting
  // them. updateSettings is a runtime deep-merge, so the live-delay change takes effect
  // on the existing sub-player instances immediately — keeping them in lock-step with
  // the primary player.
  useEffect(() => {
    graphsRef.current.forEach((graph) => {
      if (graph.subPlayer) {
        (graph.subPlayer.updateSettings as (s: unknown) => void)(buildSubPlayerSettings(liveDelaySeconds));
      }
    });
  }, [liveDelaySeconds]);

  // Apply per-channel settings to live GainNodes. Decoupled from graph
  // build so slider drags don't re-mount everything.
  useEffect(() => {
    graphsRef.current.forEach((graph, trackIndex) => {
      graph.gains.forEach((gain, channelIndex) => {
        const s = settings[channelKey(trackIndex, channelIndex)];
        if (s) gain.gain.value = effectiveGain(s);
      });
    });
  }, [settings]);

  // Resync the sub to the visible video clock ONLY on an explicit user scrub (forceSeek
  // from the 'seeked' listener). We deliberately do NOT seek on drift anymore: each player
  // holds the SAME liveDelay so they stay aligned on their own, and a drift-triggered seek
  // FLUSHES the sub's MediaElement buffer → it rebuffers from empty → audible freeze. That
  // was the dominant stutter once latency was healthy: while the primary's liveCatchup was
  // still converging to a changed target, primary/sub latency differed >1 s, firing a seek
  // every tick → buffer flush → buf sawtoothing to 0 (seen in [mixer-latency] buf=n/a). We
  // also never touch playbackRate (liveCatchup owns it). SYNC_RESYNC_THRESHOLD is kept only
  // as a last-resort catastrophic-desync guard.
  const alignAudioElement = (el: HTMLAudioElement, video: HTMLVideoElement, forceSeek: boolean): void => {
    const videoTime = video.currentTime;
    const audioTime = el.currentTime;
    if (!Number.isFinite(videoTime) || !Number.isFinite(audioTime)) return;
    const magnitude = Math.abs(audioTime - videoTime);
    // Only a user scrub or a catastrophic (>5 s) desync seeks; normal jitter / catchup
    // convergence must NOT trigger a buffer-flushing seek.
    if (forceSeek || magnitude > SYNC_RESYNC_THRESHOLD) {
      el.currentTime = videoTime;
    }
  };

  // Drive all secondary elements' transport state from the visible video.
  // forceSeek=true on user-visible transport events; false on idle ticks.
  const alignSubAudio = (forceSeek: boolean): void => {
    graphsRef.current.forEach((graph) => {
      if (!graph.audioEl) return;
      if (videoEl.paused) {
        graph.audioEl.pause();
        return;
      }
      alignAudioElement(graph.audioEl, videoEl, forceSeek);
      void graph.audioEl.play().catch(() => undefined);
    });
  };

  // Wire video transport events so user actions on the visible <video> are
  // mirrored immediately by all secondary elements (no quarter-second wait
  // for the sync tick).
  useEffect(() => {
    // Transport-event sync is only meaningful when there is at least one
    // secondary <audio> element to nudge. For 1xC the graphsRef has only
    // track 0 (the visible video itself) so alignSubAudio would be a no-op,
    // but the listener registration is still wasted; skip it.
    if (trackCount <= 1) return undefined;
    // play → just resume the subs (no force-seek; liveCatchup brings them to the live
    // edge). seeked → user scrubbed the visible transport, so force-align the subs.
    const onPlay = () => alignSubAudio(false);
    const onPause = () => alignSubAudio(false);
    const onSeeked = () => alignSubAudio(true);
    videoEl.addEventListener('play', onPlay);
    videoEl.addEventListener('pause', onPause);
    videoEl.addEventListener('seeked', onSeeked);
    return () => {
      videoEl.removeEventListener('play', onPlay);
      videoEl.removeEventListener('pause', onPause);
      videoEl.removeEventListener('seeked', onSeeked);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [videoEl, trackCount]);

  const registerAudioEl = (trackIndex: number) => (el: HTMLAudioElement | null) => {
    if (el) audioElementsRef.current.set(trackIndex, el);
    else audioElementsRef.current.delete(trackIndex);
  };

  const updateChannel = (trackIndex: number, channelIndex: number, patch: Partial<ChannelSetting>): void => {
    setSettings((prev) => {
      const key = channelKey(trackIndex, channelIndex);
      const current = prev[key] ?? { enabled: false, gain: 1 };
      return { ...prev, [key]: { ...current, ...patch } };
    });
  };

  // Render guard: a single mono track (or an empty shape) has nothing to
  // show. The parent should not even mount us in that case (see
  // PlaybackPage's showMixer gate) — this is defence-in-depth.
  if (trackCount <= 1 && (channelCounts[0] ?? 1) <= 1) return null;

  return (
    <>
      <div hidden>
        {/* Hidden <audio> elements exist only for tracks 1..N-1; for a single
            track there are no secondary tracks, so this loop is empty. */}
        {Array.from({ length: Math.max(0, trackCount - 1) }, (_, i) => (
          <audio key={i + 1} ref={registerAudioEl(i + 1)} />
        ))}
      </div>
      <div className="audio-mixer">
        {channelCounts.map((trackChannels, t) => (
          <fieldset key={t}>
            <legend>Track {t + 1} ({trackChannels} ch)</legend>
            {Array.from({ length: trackChannels }, (_, c) => {
              const s = settings[channelKey(t, c)] ?? { enabled: false, gain: 1 };
              return (
                <div key={c} className="audio-mixer-channel">
                  <label>
                    <input
                      type="checkbox"
                      checked={s.enabled}
                      onChange={(e) => updateChannel(t, c, { enabled: e.target.checked })}
                    />
                    <span>Track {t + 1} ch.{c + 1}</span>
                  </label>
                  <label>
                    <input
                      type="range"
                      min={0}
                      max={2}
                      step={0.05}
                      value={s.gain}
                      onChange={(e) => updateChannel(t, c, { gain: Number(e.currentTarget.value) })}
                    />
                    <span>{s.gain.toFixed(2)}</span>
                  </label>
                </div>
              );
            })}
          </fieldset>
        ))}
      </div>
    </>
  );
}
