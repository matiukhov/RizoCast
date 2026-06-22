// dashjs v5 ships ESM with named exports + `export as namespace dashjs` — no
// default export. `import * as dashjs` works for both the call form
// (`dashjs.MediaPlayer()`) and the namespace form
// (`dashjs.MediaPlayer.events.ERROR`) because index.d.ts merges a function with
// an `export namespace MediaPlayer`.
import * as dashjs from 'dashjs';
import {type MediaInfo, type MediaPlayerClass, type MediaPlayerSettingClass} from 'dashjs';
import { useCallback, useEffect, useRef, useState } from 'react';
import { Link } from 'react-router';
import { useReceiverRuntimeStatus } from '../../hooks/useReceiverRuntimeStatus';
import { useLiveSnapshot, useSourceDevices, useStopRuntime } from '../../api/queries';
import { getReceiverConfig } from '../../api/client';
import { AudioMixer } from './AudioMixer';
import { TelemetryOverlay } from './TelemetryOverlay';
import { DashTelemetryCollector } from './dashTelemetry';
import { PlaybackDeviceBar } from './PlaybackDeviceBar';
import { RuntimeControls, handleStopError } from '../../components/RuntimeControls';
import type { ReceiverBranchStateValue, ReceiverRuntimeStateValue } from '../../api/contracts';

/**
 * Live playback page — LL-DASH via dash.js v5, fed by the Receiver's
 * <c>/api/live</c> bootstrap snapshot.
 *
 * <para>
 * <b>Wired after the canonical dash.js LL-DASH reference player</b>
 * (<c>samples/low-latency/testplayer/main.js</c> in
 * <see href="https://github.com/Dash-Industry-Forum/dash.js"/>). Critical
 * pattern: <c>player.initialize(video, url, /*autoPlay*\/ true)</c> is called
 * inside an explicit <b>Play</b> button click handler — that puts dash.js's
 * subsequent internal <c>play()</c> invocation inside the user-gesture task
 * context, so Chrome's autoplay policy permits unmuted playback immediately.
 * No <c>muted</c> juggling, no separate "Enable sound" race against dash.js's
 * in-flight autoplay Promise (the 2026-05-19 session-10:22 failure mode).
 * </para>
 *
 * <para>
 * <b>Live-edge delay is pinned client-side</b> — <see cref="buildDashSettings"/> sets
 * <c>streaming.delay.liveDelay</c> = <c>DashConfig.LiveDelayMs</c> (the "Live latency target"
 * setting) and <c>useSuggestedPresentationDelay=false</c>. Our MPD is classic-live (no
 * <c>availabilityTimeOffset</c>, <see href="../../docs/adr/0062-chunk-mode-1-default-and-classic-live-mpd.md">ADR-0062</see>),
 * so dash.js never enters low-latency mode and ignores the MPD's <c>ServiceDescription/Latency</c>
 * + <c>suggestedPresentationDelay</c> (DASH-IF low-latency docs; dash.js #3649 applies
 * ServiceDescription too late; an explicit <c>liveDelay</c> wins by spec). The MPD therefore no
 * longer emits those inert latency hints — the operator knob drives the player directly.
 * <c>liveCatchup</c> keeps the player converged on that delay.
 * </para>
 *
 * <para>
 * <b>Lifecycle.</b> Player instance lives in React state (not a ref) so that
 * <see cref="AudioMixer"/> re-mounts when the primary player is created /
 * destroyed. Stop = <c>player.reset()</c> + clear state. Source preset switch
 * (AV1↔H.264) re-loads the manifest by toggling stop+play; the
 * <c>useLiveSnapshot</c> query key fires on <c>runtime.dash.lastSegmentAt</c>
 * change so the operator sees a fresh "Play" button immediately after the
 * Receiver restart.
 * </para>
 */
// Decode the channel count of one dash.js audio MediaInfo (= one MPD audio
// AdaptationSet). The Receiver's MpdWriter emits
// <AudioChannelConfiguration schemeIdUri="urn:mpeg:dash:23003:3:audio_channel_configuration:2011">
// whose @value is an ISO/IEC 23003-3 Table 68 channelConfigurationIndex — NOT a literal
// channel count: indices 1..6 equal their channel counts, index 7 means 8 channels (7.1).
// This is the exact inverse of MpdWriter.ChannelCountToTable68Index. A missing or
// unparsable descriptor falls back to 2 (stereo): the most common real shape, and a safe
// splitter size — a mono stream routed into a 2-way splitter just leaves ch.2 silent,
// whereas under-sizing would drop audible channels. Audio shape is a MEDIA-PLANE fact
// derived from the MPD only (ADR-0057 (i), ADR-0043) — never from Source config
// (CLAUDE.md §Control vs media plane); this function is the single decode point.
function channelCountFromAudioTrack(track: MediaInfo): number {
  const raw = track.audioChannelConfiguration?.[0]?.value;
  const idx = typeof raw === 'string' ? Number.parseInt(raw, 10) : Number.NaN;
  if (idx >= 1 && idx <= 6) return idx;
  if (idx === 7) return 8;
  return 2;
}

// Primary-player dash.js settings. The live-edge delay is pinned EXPLICITLY client-side
// (streaming.delay.liveDelay), NOT followed from the MPD: our MPD is classic-live (no
// availabilityTimeOffset, ADR-0062), so dash.js never enters low-latency mode and ignores the
// MPD's ServiceDescription/Latency + suggestedPresentationDelay (DASH-IF low-latency docs +
// dash.js #3649 — ServiceDescription is applied too late in startup; an explicit liveDelay also
// takes precedence by spec). liveDelaySeconds comes from DashConfig.liveDelayMs (the "Live latency
// target" setting) so the one operator knob actually drives the player. liveCatchup keeps the
// player converged on that delay.
function buildDashSettings(liveDelaySeconds: number) : MediaPlayerSettingClass {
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

export function PlaybackPage(): React.JSX.Element {
  const videoRef = useRef<HTMLVideoElement>(null);
  // Player instance in state (not a ref) so AudioMixer re-mounts when the
  // primary player is created/destroyed — AudioMixer needs the MediaPlayerClass
  // reference at mount time to subscribe to STREAM_INITIALIZED.
  const [player, setPlayer] = useState<MediaPlayerClass | null>(null);
  const [playerError, setPlayerError] = useState<string | null>(null);
  // Live glass-to-glass latency for the viewport readout. Polled from dash.js
  // (getCurrentLiveLatency) once a second while a player is mounted — null when
  // stopped or before the value is available. Display-only instrument readout.
  const [liveLatency, setLiveLatency] = useState<number | null>(null);
  // Target live-edge delay (seconds), sourced from server config (DashConfig.liveDelayMs).
  // Passed to AudioMixer so each audio SUB-player holds the SAME latency behind the live edge
  // as the primary — without this the audio-only sub-players' LOLP liveCatchup chases to the
  // very edge and long-polls not-yet-written segments (stutter on heavier tracks, e.g.
  // multichannel Opus). Default 3.2 s (= ReceiverConfig.LiveDelayMs default) on fetch failure.
  const [liveDelaySeconds, setLiveDelaySeconds] = useState(3.2);
  // Per-audio-track channel counts in MPD AdaptationSet order, derived from dash.js
  // (media plane, ADR-0057 (i)). null until the current player reports
  // STREAM_INITIALIZED — the mixer stays unmounted until then. The setter below keeps
  // the ARRAY IDENTITY stable when a MANIFEST_LOADED refresh re-derives an identical
  // shape, so AudioMixer's Web Audio graph is rebuilt only on a real shape change.
  const [audioChannelCounts, setAudioChannelCounts] = useState<number[] | null>(null);

  // LL-DASH rework Wave 1 — diagnostic telemetry collectors. Held in refs (NOT
  // state) so their 250 ms sampling never triggers a React render and toggling the
  // overlay never re-mounts the dash.js player. primaryCollectorRef tracks the
  // primary player; subCollectorsGetterRef holds AudioMixer's stable getter for
  // the per-track sub-player collectors (registered via the registerCollectors prop).
  const primaryCollectorRef = useRef<DashTelemetryCollector | null>(null);
  const subCollectorsGetterRef = useRef<(() => Map<number, DashTelemetryCollector>) | null>(null);

  // Ephemeral virtual-device selection (NOT persisted). Feeds the device bar + gates Start;
  // the chosen name is sent on POST /api/runtime/start where the mount resolves from Source.
  const [selectedDeviceName, setSelectedDeviceName] = useState<string | null>(null);
  const devicesQuery = useSourceDevices();

  // AudioContext + MediaElementAudioSourceNode cache live on the page (not
  // inside AudioMixer) because <c>createMediaElementSource</c> can only be
  // called ONCE per HTMLMediaElement per AudioContext — and the same
  // <c>&lt;video&gt;</c> element survives Play→Stop→Play cycles. Caching the
  // nodes here lets AudioMixer re-build its splitter/gain/limiter graph on
  // each Play without illegally re-binding sources. The context itself is
  // created on the first Play under the user gesture (Chrome autoplay
  // policy compliance) and closed only on page unmount.
  const [audioContext, setAudioContext] = useState<AudioContext | null>(null);
  const audioSourceCacheRef = useRef<Map<HTMLMediaElement, MediaElementAudioSourceNode>>(new Map());

  // Stable identity for AudioMixer's getOrCreateSource prop — wrapping with
  // useRef instead of useCallback keeps the function reference frozen for
  // AudioMixer's effect dep list even as audioContext state changes (we read
  // the latest context inside the closure).
  const getOrCreateSourceRef = useRef<(el: HTMLMediaElement) => MediaElementAudioSourceNode>(
    () => { throw new Error('AudioContext not initialized'); },
  );
  getOrCreateSourceRef.current = (el: HTMLMediaElement): MediaElementAudioSourceNode => {
    if (audioContext === null) {
      throw new Error('AudioContext not initialized');
    }
    const cached = audioSourceCacheRef.current.get(el);
    if (cached) return cached;
    const fresh = audioContext.createMediaElementSource(el);
    audioSourceCacheRef.current.set(el, fresh);
    return fresh;
  };

  // FROZEN-identity wrapper actually handed to AudioMixer. useCallback([]) pins the
  // reference for the component's lifetime; it forwards to the latest getOrCreateSourceRef
  // closure inside. CRITICAL: AudioMixer's graph-build effect lists getOrCreateSource in its
  // dependency array, so passing a fresh inline arrow here (the previous bug) re-ran that
  // effect on EVERY PlaybackPage render — and the live-latency poll re-renders once a second
  // — tearing down and rebuilding the audio sub-players ~1×/s. That manifested as dash.js
  // re-initialising the sub every second ("MediaPlayer has been initialized" + Seektime
  // advancing ~1 s each cycle in the debug log) → the audio restarted continuously → the
  // "stutter" we chased through buffer/latency/catchup. A stable reference fixes it at the root.
  const getOrCreateSourceStable = useCallback(
    (el: HTMLMediaElement): MediaElementAudioSourceNode => getOrCreateSourceRef.current(el),
    [],
  );

  const { status: runtime, connection } = useReceiverRuntimeStatus();
  const { data: live } = useLiveSnapshot(
    runtime?.state,
    runtime?.dash.state,
    runtime?.dash.lastSegmentAt,
  );
  // Drives the Stop button — a FULL runtime stop (RTSP ingest + recording + DASH
  // teardown), not just local DASH playback. Shares the mutation + error handler
  // with RuntimeControls so both Stop surfaces behave identically.
  const stopMut = useStopRuntime();

  const mpdUrl = live?.dash.mpd ?? null;
  const dashAvailable = live?.dash.available ?? false;

  // Clean up the MediaPlayer when the page unmounts or the mpdUrl disappears
  // (Source preset switch in flight, runtime stop, etc.). reset() is the
  // canonical dash.js teardown — destroys MSE buffers + releases the video
  // element. Catch block guards against double-reset on rapid stop+unmount.
  useEffect(() => {
    // Capture the collector that belongs to THIS player at effect-setup time.
    // handlePlay writes the new collector into the ref BEFORE setPlayer(next),
    // so by the time the PREVIOUS player's cleanup runs the ref may already hold
    // the NEXT session's collector — nulling it unconditionally killed primary
    // telemetry on every Play→Play cycle (review A4 #1). Bind to the captured
    // instance and only clear the ref if it still points at it.
    const collectorForThisPlayer = primaryCollectorRef.current;
    return () => {
      if (player !== null) {
        try {
          player.reset();
        } catch {
          // ignore — player may already be in a torn-down state
        }
      }
      // Stop the diagnostic collector that observed THIS player (Wave 1). Only
      // null the ref when it has not already been replaced by a newer collector.
      collectorForThisPlayer?.stop();
      if (primaryCollectorRef.current === collectorForThisPlayer) {
        primaryCollectorRef.current = null;
      }
    };
  }, [player]);

  // Close the shared AudioContext only on page unmount — keep it alive across
  // Play→Stop→Play cycles so the cached MediaElementAudioSourceNodes (which
  // are bound to this single context per element, lifetime) stay valid.
  useEffect(() => {
    return () => {
      if (audioContext !== null) {
        void audioContext.close().catch(() => undefined);
      }
      audioSourceCacheRef.current.clear();
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // Tear down the player the moment the runtime-status WS drops (host closed /
  // crashed). Without this the dash.js player keeps its last "playing" state —
  // the video freezes on the last frame and the segment fetcher retries the now-
  // dead Receiver forever, while `runtime` still reads the stale "running"
  // snapshot (the hook retains it on close). The global DisconnectedBanner
  // explains why; resetting here stops the zombie playback. On reconnect the WS
  // pushes a fresh snapshot and the Play button returns.
  useEffect(() => {
    if (connection === 'closed' && player !== null) {
      try {
        player.reset();
      } catch {
        // ignore — player may already be torn down
      }
      primaryCollectorRef.current?.stop();
      primaryCollectorRef.current = null;
      setPlayer(null);
      setPlayerError(null);
    }
  }, [connection, player]);

  // Auto-stop when the manifest URL disappears (e.g. runtime/stop on the
  // server invalidated the LiveSnapshot cache → mpd becomes null). Keeps the
  // page state honest with the runtime state.
  useEffect(() => {
    if (player !== null && (mpdUrl === null || !dashAvailable)) {
      try {
        player.reset();
      } catch {
        // ignore
      }
      primaryCollectorRef.current?.stop();
      primaryCollectorRef.current = null;
      setPlayer(null);
      setPlayerError(null);
    }
  }, [mpdUrl, dashAvailable, player]);

  // Derive the audio track/channel shape from the DASH MPD via dash.js — subscribed
  // ONCE per player instance (no polling). STREAM_INITIALIZED is the first moment
  // getTracksFor('audio') is populated; MANIFEST_LOADED re-fires on every live MPD
  // refresh and re-derives so a manifest-shape change (new session shape) is picked up.
  // The serialized compare inside the setter makes refreshes with an unchanged shape
  // free: the previous array identity is kept and no re-render cascades into AudioMixer.
  useEffect(() => {
    // A (re)created player starts with no derived shape — the mixer unmounts (tearing
    // down sub-players/graph cleanly) until the NEW stream's tracks are known.
    setAudioChannelCounts(null);
    if (player === null) return undefined;
    // One-shot per player: pin the PRIMARY's audio to the FIRST AdaptationSet (a0).
    // dash.js's default audio selection prefers the highest channel count, so with a
    // mono a0 + a 4-ch a1 it auto-picks a1 — the SAME track the AudioMixer sub-player is
    // on → collision (a0 never plays, a1 played twice, mixer channel model wrong; seen in
    // the debug log as the video-bearing player fetching a1/*.m4s). setCustomInitialTrack-
    // SelectionFunction proved unreliable for the video-bearing primary (the settings-based
    // filter still won), so we force it deterministically here once tracks are known.
    let audioPinned = false;
    const deriveShape = () => {
      let tracks: MediaInfo[];
      try {
        tracks = player.getTracksFor('audio');
      } catch {
        // MANIFEST_LOADED can fire before the stream controller exists — ignore;
        // STREAM_INITIALIZED follows and derives the shape.
        return;
      }
      // Length 0 covers both "not initialized yet" and a genuinely audio-less MPD;
      // in either case there is nothing to mix, keep the current state.
      if (tracks.length === 0) return;
      if (!audioPinned && tracks.length > 1) {
        audioPinned = true;
        // setCurrentTrack(tracks[0]) forces the primary onto a0; the sub-player keeps a1.
        try { player.setCurrentTrack(tracks[0] as never); } catch { /* ignore — track API race */ }
      }
      const counts = tracks.map(channelCountFromAudioTrack);
      setAudioChannelCounts((prev) =>
        prev !== null && prev.length === counts.length && prev.every((c, i) => c === counts[i])
          ? prev
          : counts,
      );
    };
    player.on(dashjs.MediaPlayer.events.STREAM_INITIALIZED, deriveShape);
    player.on(dashjs.MediaPlayer.events.MANIFEST_LOADED, deriveShape);
    return () => {
      player.off(dashjs.MediaPlayer.events.STREAM_INITIALIZED, deriveShape);
      player.off(dashjs.MediaPlayer.events.MANIFEST_LOADED, deriveShape);
    };
  }, [player]);

  // Poll dash.js for the live latency readout shown in the viewport status row.
  // getCurrentLiveLatency() can return undefined/NaN before the first segment
  // plays — coerce anything non-finite to null so the readout simply hides.
  useEffect(() => {
    if (player === null) {
      setLiveLatency(null);
      return undefined;
    }
    const id = window.setInterval(() => {
      try {
        const l = player.getCurrentLiveLatency();
        setLiveLatency(typeof l === 'number' && Number.isFinite(l) ? l : null);
      } catch {
        setLiveLatency(null);
      }
    }, 1000);
    return () => window.clearInterval(id);
  }, [player]);

  // Source the live-edge delay from server config once on mount (DashConfig.liveDelayMs).
  // A one-time fetch is sufficient — the operator changes it in Settings, then re-opens /
  // refreshes Playback to pick it up.
  useEffect(() => {
    let cancelled = false;
    void getReceiverConfig()
      .then((cfg) => {
        if (cancelled) return;
        // ms → s; guard against a missing/0 value so the sub-players never target 0 (= edge).
        const ms = cfg.dash.liveDelayMs ?? 0;
        if (ms > 0) setLiveDelaySeconds(ms / 1000);
      })
      .catch(() => { /* keep the default liveDelaySeconds on fetch failure */ });
    return () => {
      cancelled = true;
    };
  }, []);

  // Re-apply the live-delay target to the running primary player whenever it settles (the
  // config fetch above can resolve AFTER the player was created). updateSettings is a runtime
  // deep-merge, so this takes effect live with no MediaPlayer re-create. Skips when no player.
  useEffect(() => {
    if (player === null) return;
    player.updateSettings(buildDashSettings(liveDelaySeconds));
  }, [liveDelaySeconds, player]);

  // LL-DASH rework Wave 1 — install a headless export hook on window so the
  // autonomous harness (tools/dash-diag) can read telemetry with NO UI
  // interaction (operator autonomy requirement 2026-06-18). Reads the collectors
  // through the refs, so it always sees the live primary + sub-player set without
  // re-installing on every Play. Removed on unmount.
  useEffect(() => {
    const w = window as unknown as { __rizocastDashDiag?: unknown };
    w.__rizocastDashDiag = {
      exportAll: () => ({
        primary: primaryCollectorRef.current?.exportJson() ?? null,
        audio: [...(subCollectorsGetterRef.current?.() ?? new Map()).entries()]
          .map(([t, c]) => [t, c.exportJson()]),
      }),
    };
    return () => {
      delete w.__rizocastDashDiag;
    };
  }, []);

  const handlePlay = () => {
    const video = videoRef.current;
    if (video === null || mpdUrl === null || !dashAvailable) return;

    setPlayerError(null);

    // If a player is already mounted (e.g. operator clicks Play twice or
    // Play after a soft error), reset before re-creating — dash.js does NOT
    // tolerate calling initialize() twice on the same instance.
    if (player !== null) {
      try {
        player.reset();
      } catch {
        // ignore
      }
    }

    // Lazy-init the shared AudioContext on first Play. The click handler
    // itself is a user gesture, so Chrome allows AudioContext.start() without
    // an explicit `resume()`. We still call resume() inside AudioMixer to
    // cover the second-Play case where the context was created earlier and
    // may have auto-suspended after a long idle.
    if (audioContext === null) {
      setAudioContext(new AudioContext());
    }

    const next = dashjs.MediaPlayer().create();
    // LL-DASH rework Wave 1 — diagnostic collector on the primary player. Held in a ref
    // (NOT state) so its sampling never triggers a React render. Stop any prior collector
    // first (Play-twice / Play-after-error reuses this path before the old one is torn down).
    primaryCollectorRef.current?.stop();
    const collector = new DashTelemetryCollector(next, video, 'primary');
    primaryCollectorRef.current = collector;
    collector.start();
    // Apply dash.js settings at init with the current live-delay target; the effect below
    // re-applies if the config-sourced value settles after the player is created.
    next.updateSettings(buildDashSettings(liveDelaySeconds));
    // Pin the PRIMARY player to the FIRST audio AdaptationSet (a0). dash.js's default
    // audio selection prefers the highest channel count, so with a mono a0 + a 4-ch a1
    // it auto-picks a1 — the SAME track the AudioMixer's sub-player (track index 1) is
    // pinned to. That collision left a0 played by nobody and a1 played twice (primary at
    // the live edge → choppy, sub held back → smooth), confirmed by the dash-serve log
    // (a1 both live-inflight AND disk-closed, zero a0 requests). Forcing the primary onto
    // audioTracks[0] makes track 0 = a0 (primary) and track 1 = a1 (sub) — each track
    // played once by the player the mixer's model expects. Mirrors the sub-player's
    // setCustomInitialTrackSelectionFunction in AudioMixer.tsx (which picks index t).
    (next.setCustomInitialTrackSelectionFunction as (fn: (tracks: unknown[]) => unknown[]) => void)(
      (tracks) => {
        const arr = tracks as Array<{ type?: string }>;
        if (arr[0]?.type === 'audio') return [arr[0]];
        return arr;
      },
    );
    next.on(dashjs.MediaPlayer.events.ERROR, (e: unknown) => {
      const evt = e as { error?: { code?: string | number; message?: string } };
      const code = evt.error?.code ?? 'ERROR';
      const message = evt.error?.message ?? 'unknown';
      setPlayerError(`${String(code)}: ${message}`);
    });
    // initialize(view, source, autoPlay=true) — dash.js will call play() on
    // the video element internally. We are INSIDE the click handler so the
    // user-gesture context covers that internal play() call, satisfying
    // Chrome's autoplay policy for unmuted streams. This is the canonical
    // reference-player pattern (samples/low-latency/testplayer/main.js).
    next.initialize(video, mpdUrl, true);
    setPlayer(next);
  };

  // Full stop: tear down the entire Receiver runtime (RTSP ingest, recording,
  // LL-DASH), not just local playback. We reset the dash.js player first so the
  // video halts the instant Stop is clicked, then POST /api/runtime/stop; the
  // orchestrator walks running → stopping → idle (disconnecting RTSP + finalizing
  // the recording), the WS pushes the new state, and PlaybackPage swaps to the
  // RuntimeNotRunning placeholder. `stopMut.isPending` masks the brief click→WS
  // gap so the controls show "Stopping…" rather than flashing "▶ Play".
  const handleStop = () => {
    setPlayerError(null);
    if (player !== null) {
      try {
        player.reset();
      } catch {
        // ignore — player may already be in a torn-down state
      }
      primaryCollectorRef.current?.stop();
      primaryCollectorRef.current = null;
      setPlayer(null);
    }
    stopMut.mutate(undefined, { onError: handleStopError });
  };

  const state: ReceiverRuntimeStateValue = runtime?.state ?? 'idle';

  // Start-gate reason (null = enabled). devicesQuery.data presence distinguishes "loaded, empty"
  // from "still loading". The if-ladder mirrors the spec gating order top-to-bottom.
  const devices = devicesQuery.data?.devices ?? [];
  const selectedEntry = devices.find((d) => d.device.name === selectedDeviceName);
  const startDisabledReason: string | null = ((): string | null => {
    if (devicesQuery.data && devices.length === 0) return 'No devices on Source';
    if (selectedDeviceName === null) return 'Select a device';
    // Selected name no longer in the (refreshed) list — e.g. the device was renamed/removed on
    // Source between list load and now. Gate Start instead of letting it fire a server-side 404;
    // PlaybackDeviceBar's effect re-resolves to another device on the same cycle.
    if (selectedEntry === undefined) return 'Device no longer available';
    if (!selectedEntry.runnable) return 'Selected device is not runnable';
    return null;
  })();

  // Body computed first, then rendered UNDER the always-visible device bar. The early-return
  // ladder is preserved verbatim inside the IIFE — only the surrounding shape changed so the
  // bar sits above every state (disconnected / not-running / dash-waiting / player).
  const content = (() => {
    // Authoritative disconnect gate — but ONLY after the player has been torn down
    // (player === null). Ordering is critical and was the cause of a runaway memory
    // leak: if we unmount the <video> the instant connection drops, the disconnect
    // effect's player.reset() then runs against a player whose media element is
    // already gone from the DOM. dash.js reset() can throw in that state (swallowed
    // by the catch), leaving its internal segment-fetch + buffer-controller loops
    // ALIVE — they keep hammering the now-dead Receiver, allocating without bound
    // (~tens of MB/s, GBs within minutes). By gating on player===null we keep the
    // <video> mounted for the one render between "connection closed" and the effect
    // nulling the player, so reset() detaches cleanly while the element still
    // exists; only then does this branch unmount everything. The stale-snapshot
    // branches below (state/dashAvailable) are skipped because state still reads
    // its last 'running' during that single transitional render.
    if (connection === 'closed' && player === null) {
      return <ReceiverDisconnected />;
    }

    if (state !== 'running') {
      return (
        <RuntimeNotRunning
          state={state}
          deviceName={selectedDeviceName}
          startDisabledReason={startDisabledReason}
        />
      );
    }
    if (!dashAvailable) {
      // Two distinct flavors of "no manifest yet":
      //   1. LL-DASH branch is disabled in config — terminal state, operator
      //      must enable in Settings; no progress indicator.
      //   2. LL-DASH branch is enabled and the runtime is up, but the muxer
      //      hasn't emitted the first segment yet (typical for the first ~1–2 s
      //      after `runtime/start` while `cmafmux` fills the initial fragment).
      //      Show a spinner so the operator sees the page is actively waiting.
      // `runtime.dash.state === 'failed'` is a third flavor surfaced inline.
      return (
        <DashNotAvailable
          enabled={runtime?.dash.enabled ?? false}
          branchState={runtime?.dash.state ?? 'idle'}
        />
      );
    }

    // Show the mixer whenever the MPD-derived shape has more than one cell to control:
    // either >1 audio tracks (sub-players via hidden <audio> elements) OR >1 channels on
    // the single track (stereo split, multichannel mic, ...). null = shape not derived
    // yet (player not initialized) — no mixer chrome; a single mono track likewise needs
    // none. Shape source is the MPD via dash.js (ADR-0057 (i)), see the derive effect.
    const showMixer =
      audioChannelCounts !== null
      && (audioChannelCounts.length > 1 || (audioChannelCounts[0] ?? 1) > 1);

    const dashState = runtime?.dash.state ?? 'idle';
    const recordingState = runtime?.recording.state ?? 'idle';

    return (
      <section className="playback">
        {/* Instrument viewport: framed video + monospaced status readout strip,
            mirroring the Source admin capture status bar (design 2026-06-06). */}
        <div className="player-viewport">
          <video ref={videoRef} playsInline controls crossOrigin="anonymous" />
          <div className={`player-status player-status--${state}`}>
            <span className="player-status__item">
              <span className="player-status__led" aria-hidden="true" />
              <strong>{state}</strong>
            </span>
            <span className="player-status__item">dash <strong>{dashState}</strong></span>
            <span className="player-status__item">rec <strong>{recordingState}</strong></span>
            {player !== null && liveLatency !== null && (
              <span className="player-status__latency">latency {liveLatency.toFixed(1)}s</span>
            )}
          </div>
        </div>
        <div className="playback-controls">
          {stopMut.isPending ? (
            // Full stop in flight — mask Play/Stop so the operator can't re-init
            // dash.js against a runtime that's tearing down.
            <button type="button" disabled>
              Stopping…
            </button>
          ) : (
            <>
              {/* Play starts LOCAL watching of the already-running stream (the
                  video's own controls handle pause). Hidden once a player exists. */}
              {player === null && (
                <button
                  type="button"
                  onClick={handlePlay}
                  // Block Play while the status WS is down — the snapshot driving
                  // mpdUrl/dashAvailable is stale, so a click would init dash.js
                  // against a dead Receiver and spin retries. The DisconnectedBanner
                  // tells the operator why; the button re-enables on reconnect.
                  disabled={mpdUrl === null || connection !== 'open'}
                >
                  ▶ Play
                </button>
              )}
              {/* Stop is a FULL runtime stop (RTSP + recording + DASH), always
                  reachable while running — not just while a player is mounted. */}
              <button
                type="button"
                className="playback-controls__stop"
                onClick={handleStop}
                title="Stop the Receiver runtime — disconnects RTSP, finalizes the recording, stops LL-DASH"
              >
                ■ Stop
              </button>
            </>
          )}
        </div>
        {playerError !== null && <div className="error-toast">{playerError}</div>}
        {showMixer && audioChannelCounts !== null && player !== null && mpdUrl !== null
          && audioContext !== null && videoRef.current !== null && (
          <AudioMixer
            audioContext={audioContext}
            getOrCreateSource={getOrCreateSourceStable}
            videoEl={videoRef.current}
            primaryPlayer={player}
            mpdUrl={mpdUrl}
            channelCounts={audioChannelCounts}
            liveDelaySeconds={liveDelaySeconds}
            registerCollectors={(getter) => {
              subCollectorsGetterRef.current = getter;
            }}
          />
        )}
        {/* Diagnostic overlay (Wave 1) — hidden behind ?diag=1; reads collectors via
            its own 500 ms snapshot, so toggling it never touches the player. */}
        <TelemetryOverlay
          primaryCollectorRef={primaryCollectorRef}
          subCollectorsGetterRef={subCollectorsGetterRef}
        />
      </section>
    );
  })();

  return (
    <>
      <PlaybackDeviceBar selectedName={selectedDeviceName} onSelect={setSelectedDeviceName} />
      {content}
    </>
  );
}

/**
 * Playback-area placeholder shown while the runtime-status WebSocket is down
 * (host stopped/crashed). The global <c>DisconnectedBanner</c> in App.tsx carries
 * the top-of-page bar; this replaces the player + controls so the operator never
 * sees a live-looking "■ Stop" over frozen video. Collapses automatically once
 * the WS reconnects and PlaybackPage re-renders with a fresh snapshot.
 */
function ReceiverDisconnected(): React.JSX.Element {
  return (
    <div className="page-section">
      <div className="banner banner--error banner--with-spinner">
        <span className="spinner spinner--sm" aria-hidden="true" />
        <span>Lost connection to the Receiver. Playback stopped — reconnecting…</span>
      </div>
      <p className="dim">
        Live video resumes automatically once the Receiver is reachable again.
      </p>
    </div>
  );
}

/**
 * Placeholder shown until <c>runtime.state === 'running'</c>. Surfaces the
 * <see cref="RuntimeControls"/> inline so the operator can start the Receiver
 * from the landing page — this is the single Start/Stop surface in the app (the
 * header is navigation-only). Once Start succeeds, the WS feed pushes
 * <c>state=running</c>, PlaybackPage re-renders with the dash.js Play button,
 * and the operator is one click from glass-to-glass video.
 */
function RuntimeNotRunning({
  state,
  deviceName,
  startDisabledReason,
}: {
  state: ReceiverRuntimeStateValue;
  deviceName: string | null;
  startDisabledReason: string | null;
}): React.JSX.Element {
  const bannerKind = state === 'failed' ? 'banner--error' : 'banner--info';
  return (
    <div className="page-section">
      <div className={`banner ${bannerKind}`}>
        Receiver runtime is <strong>{state}</strong>.
      </div>
      <p>
        Start the Receiver runtime to begin playback. Configuration is on the{' '}
        <Link to="/settings">Settings</Link> tab.
      </p>
      <RuntimeControls deviceName={deviceName} startDisabledReason={startDisabledReason} />
    </div>
  );
}

/**
 * Placeholder rendered while LL-DASH is not yet streamable. Distinguishes
 * three sub-states so the operator knows whether to wait or to act:
 *
 * <list type="bullet">
 *   <item><c>enabled=false</c> → terminal "disabled" message + Settings link.
 *   No spinner — nothing is in flight and nothing will change without
 *   operator action.</item>
 *   <item><c>enabled=true, branchState='failed'</c> → error banner. WS push
 *   on a successful retry collapses this view automatically.</item>
 *   <item><c>enabled=true, branchState!='failed'</c> → live "waiting" with
 *   spinner. Typical at ~1–2 s after <c>runtime/start</c> while <c>cmafmux</c>
 *   fills its first fragment; the WS feed flips this to the player as soon
 *   as <c>runtime.dash.lastSegmentAt</c> ticks for the first time.</item>
 * </list>
 */
function DashNotAvailable({
  enabled,
  branchState,
}: {
  enabled: boolean;
  branchState: ReceiverBranchStateValue;
}): React.JSX.Element {
  if (!enabled) {
    return (
      <div className="page-section">
        <div className="banner banner--info">LL-DASH branch is disabled.</div>
        <p>
          Enable LL-DASH in <Link to="/settings">Settings</Link> → LL-DASH and restart
          the runtime to play live video on this tab.
        </p>
      </div>
    );
  }
  if (branchState === 'failed') {
    return (
      <div className="page-section">
        <div className="banner banner--error">LL-DASH branch failed to start.</div>
        <p>
          The runtime status feed will refresh this page when the branch recovers.
          See the Logs tab for the failure reason.
        </p>
      </div>
    );
  }
  return (
    <div className="page-section">
      <div className="banner banner--info banner--with-spinner">
        <span className="spinner spinner--sm" aria-hidden="true" />
        <span>Waiting for LL-DASH stream… (muxer is filling its first fragment)</span>
      </div>
      <p className="dim">
        This usually takes 1–2 seconds after <code>runtime/start</code>. The page
        switches to the player automatically when the first segment is available.
      </p>
    </div>
  );
}
