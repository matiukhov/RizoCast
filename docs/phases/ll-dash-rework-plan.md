# LL-DASH rework — Detailed Plan

> Authoritative how-to for the **LL-DASH rework follow-on workstream**. Status and progress — in this phase log (closed phases — `CHANGELOG.md`) §"Follow-on workstream ledger — LL-DASH rework".
> Execute via `rizocast-phase-implementation` (on top of superpowers:subagent-driven-development / executing-plans).
> Created: 2026-06-18. Design doc: [2026-06-18-ll-dash-rework-design.md](../superpowers/specs/2026-06-18-ll-dash-rework-design.md).
>
> **Diagnose-first.** Only **Wave 1** (diagnostics) is fully spelled out below. Waves 2+ (fixes) are intentionally NOT fully spelled out — after the Wave 1 evidence bundle, the operator + agent **re-plan** them via `rizocast-phase-planning` (see §Re-plan checkpoint). This is an operator decision 2026-06-18, not a plan gap.

## Engineering charter

> Each block is executed as a Superpowers AI Engineer. Applicable rules are copied into the block header.
- **Resource efficiency.** Telemetry must not allocate on the hot path: a fixed-capacity ring buffer, no `new` per `timeupdate`/sample-tick. Server-trace — no buffer copies on the `SegmentBuffer` push path (counters/timestamps only). No superfluous `Gst.*` wrappers.
- **Streaming correctness.** Diagnostics do not change media-plane semantics: PTS/DTS/keyframe-gating are untouched in Wave 1. The A/B chunk-mode is switched only via the `cmafmux` config prop (as before), without changing the lifecycle. A/V alignment stays first-class — telemetry MEASURES it, does not fix it.
- **React performance.** The overlay updates via `requestAnimationFrame`/throttled-interval, not on every `timeupdate` event; `useRef` for the accumulator (no per-tick `setState` storms); the collector does NOT depend on the React render and does not re-mount the player/sub-players (the same discipline as in `AudioMixer` — the graph is not re-mounted on toggle).
- **Commentary contract.** WHY comments referencing ADR-0025/0029/0030/0033 / this plan / the `dash-video-stall-chunkmode-enum` memory on every non-trivial threshold (segPos .75 tail-loss signature, long-poll timeout, chunk-mode enum {0,1,2}).

## Assumptions / closed open questions

- **OQ1 — the main goal of browser LL-DASH?** → **Diagnose-first** (operator 2026-06-18): measure first, set the goal from the data. We do not fix chunk-mode=1-vs-2 in advance. (design-doc §Guiding principle.)
- **OQ2 — scope?** → All 4 defects IN: (1) browser jerky / tail-chunk loss [core], (2) AV1 audio-leads-video drift, (3) multi-audio N>1 verify, (4) MPD classic-live regression vs ADR-0025/0029. (design-doc §Problem statement.)
- **OQ3 — form of the diagnostics?** → **Both**: in-app telemetry overlay (WebClient) + extended server serve-trace, auto-merged by segNo/time. (design-doc §Wave 1.)
- **OQ4 — degree of autonomy of Wave 1?** → Auto-collect everything machine-measurable with minimal involvement; manual input only for perceptual data (lip-sync desync, per-channel audio lag), woven into the bundle as annotations. (operator 2026-06-18.)
- **No unit tests** (operator directive — memory `no-unit-tests-source-feature-work`). Verification = build 0/0 + IT regression + host-smoke + operator perceptual gate.
- **No ADR is required in Wave 1** — instrumentation does not change the packaging invariant. The A/B chunk-mode prop already existed as a hardcoded `2`; moving it into config is config-level, ADR-0010 trust-operator. A new ADR — at re-plan, if an invariant changes.

## File structure

**Backend (Receiver, C#):**
- `src/RizoCast.Contracts/Receiver/ReceiverConfig.cs` — Modify: add `DashConfig.ChunkMode` (int, default 2) for A/B chunk-mode switching without a rebuild.
- `src/RizoCast.MediaCore.Receiver/Dash/DashBranch.cs` — Modify: `mux.Prop("chunk-mode", _config.ChunkMode)` instead of the literal `2`.
- `src/RizoCast.MediaCore.Receiver/Dash/SegmentBuffer.cs` — Modify: public `ChunkCount` + `ClosedAtUtc` + `FirstChunkAtUtc` for serve-trace (counters, no byte copies).
- `src/RizoCast.Receiver/Api/DashStreamEndpoints.cs` — Modify: extend `LogServe` with a structured per-segment line (segNo, rep, outcome, chunksPushed, bytes, open/close/advance timestamps) into a separate trace logger.

**Frontend (WebClient, React/TS):**
- `clients/WebClient/src/pages/Playback/dashTelemetry.ts` — Create: a pure-TS collector (no React) — subscribes to the dash.js player + `<video>`/`<audio>`, samples `getCurrentBufferLevel`/`getCurrentLiveLatency`/`getHttpRequests` + a raw `video.buffered` gap-detector + event counters, a fixed-capacity ring buffer, `exportJson()`.
- `clients/WebClient/src/pages/Playback/TelemetryOverlay.tsx` — Create: a toggleable dev panel (live values + export button + `window.__rizocastDashDiag` hook for the harness).
- `clients/WebClient/src/pages/Playback/PlaybackPage.tsx` — Modify: create a collector for the primary player, mount the overlay (toggle), pass a collector factory into `AudioMixer`.
- `clients/WebClient/src/pages/Playback/AudioMixer.tsx` — Modify: attach a collector to each sub-player, register it in the overlay/`window` hook.

**Tooling + docs:**
- `tools/dash-diag/` — Create: a standalone Playwright (Node) harness — drives the browser, runs the A/B chunk-mode (via `PUT /api/config`), collects client telemetry (`window.__rizocastDashDiag.exportJson()`) + server-trace, merges by segNo/time → an evidence bundle; a final perceptual prompt.
- A local (gitignored) evidence bundle directory — Create: a directory for the evidence bundle (JSON + summary.md).
- `docs/contracts.md` — Modify: a `dash.chunkMode` row.

## Wave 1: Diagnostics & instrumentation

**Acceptance (separate from any future gate):** a standalone run of `tools/dash-diag` against a real session (camera/device) produces an evidence bundle in which, for EACH of the 4 defects, there is a machine-measured mechanism — (1) tail-chunk loss: segPos of the holes + which chunks arrive vs are dropped under A/B chunk-mode 1↔2 (client buffered-gaps correlated with server `chunksPushed`/`ClosedAtUtc` by segNo); (2) AV1 vs H.264 startup `tfdt`/PTS-offset from the trace; (3) multi-audio: per-sub-player buffer/gap; (4) MPD profile: the effect of classic-live on dash.js — plus the operator's perceptual annotations (desync yes/no, per-channel lag). `dotnet build` + `npm run build` 0/0; IT default suite green (Source regression); host-smoke with no faults.

**Blocks:** A1 ∥ A2 (backend, independent files) ∥ A3 (frontend collector). Then A4 (after A3 — it imports the collector). Then A5 (after A1–A4 — needs the toggle + telemetry + trace). A6 ∥ A5 (the docs/evidence scaffold is independent).

---

### Block A1: `DashConfig.ChunkMode` — config-switchable cmafmux chunk-mode (A/B)

- **Files:** Modify `src/RizoCast.Contracts/Receiver/ReceiverConfig.cs` (record `DashConfig`, after `LowLatencyPlayback` ~:190); Modify `src/RizoCast.MediaCore.Receiver/Dash/DashBranch.cs:411`; Modify `docs/contracts.md` (DashConfig table).
- **Inputs:** none (starting block).
- **Engineering constraints:** Commentary contract (WHY referencing the `dash-video-stall-chunkmode-enum` memory + ADR-0025 enum {0=none,1=duration,2=keyframe}); No backward-compat (a new field with a default, no alias). Streaming correctness — switching only the `cmafmux` prop, the lifecycle is untouched.
- **Reference:**
  - The existing `DashBranch.cs:344–412` code (project source) — the enum is already documented in the comment block above `mux.Prop("chunk-mode", 2)`:
    ```csharp
    // chunk-mode (enum) — GstFMP4MuxChunkMode {0=none, 1=duration, 2=keyframe}
    // (verified via gst-inspect on bundled isobmff 0.16.0-alpha).
    mux.Prop("chunk-mode", 2);   // ← replace the literal with _config.ChunkMode
    ```
    Change the hardcoded `2` to `_config.ChunkMode`, keeping the default 2 in config.
- **Implementation steps:**
  1. In `ReceiverConfig.cs`, in record `DashConfig` after `LowLatencyPlayback` add:
     ```csharp
     /// <summary>
     /// Diagnostic A/B knob (LL-DASH rework Wave 1) for the <c>cmafmux</c> chunk-mode
     /// (<c>GstFMP4MuxChunkMode</c> enum, verified via <c>gst-inspect</c> on bundled
     /// isobmff 0.16.0-alpha): <c>0</c>=none, <c>1</c>=duration (~8 sub-fragment chunks
     /// per 1.6 s segment = true-LL, but dash.js loses live tail chunks — see memory
     /// dash-video-stall-chunkmode-enum), <c>2</c>=keyframe (one monolithic video moof
     /// per segment = smooth but high buffer/latency). Default <c>2</c> preserves the
     /// pre-rework shipped behaviour; the diagnostics harness flips this 1↔2 to measure
     /// the tail-chunk-loss mechanism. ADR-0010 trust-the-operator; ADR-0025 packaging.
     /// </summary>
     public int ChunkMode { get; init; } = 2;
     ```
  2. In `DashBranch.cs:411` replace `mux.Prop("chunk-mode", 2);` with:
     ```csharp
     // chunk-mode now config-driven for the LL-DASH-rework A/B (DashConfig.ChunkMode,
     // default 2). 1=duration (true-LL, tail-loss under diagnosis), 2=keyframe
     // (monolithic, smooth). Property still set BEFORE state transition; lifecycle
     // unchanged. On builds lacking the property GLib logs a CRITICAL (Prop won't throw).
     mux.Prop("chunk-mode", _config.ChunkMode);
     ```
  3. In `docs/contracts.md` add a row to the `DashConfig` table: `chunkMode | int | cmafmux chunk-mode A/B (0/1/2), default 2 — diagnostic, ADR-0025`.
  4. Verify that `ReceiverConfigDefaults` (if it sets `DashConfig` explicitly via `new`) does not break — `ChunkMode` has a default, we do not add required. If the seeder uses an object-initializer without all fields — it compiles (the default covers it).
- **Verification:**
  1. `dotnet build` (solution) → 0/0.
  2. `pwsh tests/run-source-tests.ps1 -Suite default` → green (Source IT untouched — regression).
  3. host-smoke: `PUT /api/config` with `dash.chunkMode=1`, `runtime/start`, check the logs for `cmafmux` with no CRITICAL; `python -c "print(open('<seg>.m4s','rb').read().count(b'moof'))"` on a video segment → >1 (≈8) at mode=1, =1 at mode=2.
- **Acceptance:** the `dash.chunkMode` config prop switches the number of `moof`/video segment (1 at 2, ~8 at 1) without a rebuild; build 0/0.
- **Risk:** the seeder/IT pin the full `DashConfig` shape and fail on the new field → mitigation: the field is optional with a default, not `required`; the IT depend only on Contracts deserialization (a new optional field is compatible).

---

### Block A2: Server serve-trace — per-segment structured delivery log

- **Files:** Modify `src/RizoCast.MediaCore.Receiver/Dash/SegmentBuffer.cs` (`Append`/`Close`, ~:69–115); Modify `src/RizoCast.Receiver/Api/DashStreamEndpoints.cs` (`HandleSegment`/`LogServe`, ~:86–341).
- **Inputs:** none (in parallel with A1).
- **Engineering constraints:** Resource efficiency (only counters/timestamps on the push path, no byte copies; `Interlocked` for counters on the streaming thread); Commentary contract (WHY: serve-outcome semantics + tail-chunk correlation).
- **Reference:**
  - The existing `DashStreamEndpoints.cs:86–104` + `302–335` (project source) — the outcomes are already enumerated (`disk-closed`/`live-inflight`/`longpoll-hit`/`longpoll-timeout`/`future-reject`), the live path streams chunked. `SegmentBuffer.Append` (`:69–94`) fans out the chunks. We extend: a chunk counter + open/close timestamps + the moment of the client's N+1 request.
  - dash.js HTTP request history (context7 `/dash-industry-forum/dash.js`, fetched 2026-06-18) — to cross-check the server trace against the client side:
    ```javascript
    const dashMetrics = player.getDashMetrics();
    dashMetrics.getHttpRequests('video'); // [{ url, trequest, tresponse, _bytes, ... }]
    ```
    The server per-segment trace + the client `getHttpRequests` give both sides of the handoff of one segNo.
- **Implementation steps:**
  1. In `SegmentBuffer.cs` add fields + public getters (filled in `Append`/`Close`, on the streaming thread):
     ```csharp
     // Diagnostic counters (LL-DASH rework Wave 1) — populated on the cmafmux appsink
     // streaming thread. Cheap: int increment + timestamp, NO buffer copy. Read by the
     // serve-trace when the segment is requested, to correlate server-side tail-chunk
     // push against client-side buffered-gaps by segment number.
     private int _chunkCount;
     public int ChunkCount => Volatile.Read(ref _chunkCount);
     public DateTimeOffset? FirstChunkAtUtc { get; private set; }
     public DateTimeOffset? ClosedAtUtc { get; private set; }
     ```
     In `Append` (inside `lock (_gate)` after `_chunks.Add`): `_chunkCount++; FirstChunkAtUtc ??= DateTimeOffset.UtcNow;`. In `Close` (inside `lock`): `ClosedAtUtc = DateTimeOffset.UtcNow;`.
  2. In `DashStreamEndpoints.cs` introduce a named trace logger (a separate category `RizoCast.Receiver.Dash.ServeTrace`) and a structured record in `HandleSegment` on EVERY exit (after `outcome` is determined):
     ```csharp
     // Serve-trace (LL-DASH rework Wave 1): one structured line per segment request,
     // keyed by segNo+rep+outcome, carrying the live-buffer's chunk count + open/close
     // timestamps. The harness joins this against the client overlay's buffered-gap log
     // by (rep, segNo) to locate WHERE a live tail chunk is lost in the handoff.
     _traceLog.LogInformation(
         "dash-serve {Rep} {SegNo} {Outcome} chunks={Chunks} bytes={Bytes} firstChunkUtc={First} closedUtc={Closed} servedUtc={Served}",
         rep, segNo, outcome, liveBuffer?.ChunkCount ?? -1, bytesServed,
         liveBuffer?.FirstChunkAtUtc, liveBuffer?.ClosedAtUtc, DateTimeOffset.UtcNow);
     ```
  3. Ensure the trace is written to the JSON-Lines file channel (via the existing `RizoCast.Hosting` JSON-Lines provider) — the `…ServeTrace` category will already land in `logs/logs-*.log`; there is NO need to add the category to the terminal whitelist (the file is enough).
  4. Accumulate `bytesServed` in the live branch (`await res.Body.WriteAsync` loop) and in the disk branch (`ServeFromDisk`).
- **Verification:**
  1. `dotnet build` → 0/0.
  2. host-smoke: `runtime/start`, open `/dash/<session>/manifest.mpd` in the browser; in `logs/logs-*.log` grep `dash-serve` → lines with an increasing `SegNo`, `chunks>1` at mode=1, correct `firstChunkUtc<closedUtc<servedUtc`.
- **Acceptance:** every segment GET emits one `dash-serve` JSON-Lines line with (rep, segNo, outcome, chunks, bytes, 3 timestamps); the `SegmentBuffer.Append` push path does not copy bytes (review).
- **Risk:** `liveBuffer` is null on the disk-closed path → mitigation: `?.`-guard + `-1` sentinel (in step 2).

---

### Block A3: `dashTelemetry.ts` — pure-TS player telemetry collector

- **Files:** Create `clients/WebClient/src/pages/Playback/dashTelemetry.ts`.
- **Inputs:** none (in parallel with A1/A2).
- **Engineering constraints:** React performance (the collector does NOT depend on React — a plain class; throttled sampling via `setInterval`, not per-`timeupdate`; a fixed-capacity ring buffer — no unbounded growth); Commentary contract (WHY: segPos .75 tail-loss signature, buffered-gap definition).
- **Reference:**
  - dash.js metrics + events (context7 `/dash-industry-forum/dash.js`, fetched 2026-06-18):
    ```javascript
    const m = player.getDashMetrics();
    m.getCurrentBufferLevel('video');     // seconds
    player.getCurrentLiveLatency();       // seconds
    m.getHttpRequests('video');           // request history (url/trequest/tresponse/_bytes)
    player.on(dashjs.MediaPlayer.events.PLAYBACK_WAITING, e => {/* buffering */});
    player.on(dashjs.MediaPlayer.events.PLAYBACK_STALLED, e => {/* stalled */});
    player.on(dashjs.MediaPlayer.events.BUFFER_EMPTY, e => {/* e.mediaType */});
    ```
    These APIs + raw `video.buffered` (TimeRanges) give the buffer level, live latency, event counters and the precise geometry of the holes.
- **Implementation steps:**
  1. Create `dashTelemetry.ts` with a `DashTelemetryCollector` class:
     ```typescript
     // LL-DASH rework Wave 1 — pure-TS diagnostic collector for ONE dash.js player +
     // its media element. No React dependency: a PlaybackPage/AudioMixer owner constructs
     // one per player, calls start()/stop(), and reads exportJson(). Sampling is throttled
     // (SAMPLE_MS) — NOT per 'timeupdate' — so the hot path stays allocation-light; samples
     // land in a fixed-capacity ring buffer (RING_CAP) that overwrites oldest.
     import type { MediaPlayerClass } from 'dashjs';

     const SAMPLE_MS = 250;        // 4 Hz — fine enough for ~0.42 s gap onset, cheap.
     const RING_CAP = 4096;        // ~17 min at 4 Hz; overwrites oldest, bounded memory.
     // A buffered "gap" = a hole between two TimeRanges ahead of currentTime. The known
     // tail-chunk-loss signature (memory dash-video-stall-chunkmode-enum) is a gap whose
     // onset sits at segPos ≈ .75 (chunk 6-of-8 boundary) of a 1.6 s segment.
     const GAP_EPS = 0.02;         // ranges <20 ms apart are contiguous (rounding noise).

     export interface TelemetrySample {
       t: number;                  // performance.now() ms
       label: string;             // 'primary' | 'audio-1' | ...
       currentTime: number;
       readyState: number;        // HTMLMediaElement.readyState 0..4
       bufferLevelVideo: number;  // dashMetrics.getCurrentBufferLevel('video')
       bufferLevelAudio: number;
       liveLatency: number;       // player.getCurrentLiveLatency()
       gaps: Array<{ start: number; end: number }>; // holes ahead of currentTime
       paused: boolean;
     }
     export interface TelemetryEvent { t: number; label: string; kind: string; detail?: string; }

     export class DashTelemetryCollector {
       private readonly samples: TelemetrySample[] = [];
       private readonly events: TelemetryEvent[] = [];
       private timer: number | null = null;
       private sampleHead = 0;
       constructor(
         private readonly player: MediaPlayerClass,
         private readonly media: HTMLMediaElement,
         private readonly label: string,
         private readonly dashjs: typeof import('dashjs'),
       ) {}

       start(): void {
         const ev = this.dashjs.MediaPlayer.events;
         const push = (kind: string) => (e: unknown) => this.pushEvent(kind, e);
         this.player.on(ev.PLAYBACK_WAITING, push('waiting'));
         this.player.on(ev.PLAYBACK_PLAYING, push('playing'));
         this.player.on(ev.PLAYBACK_STALLED, push('stalled'));
         this.player.on(ev.BUFFER_EMPTY, push('buffer-empty'));
         this.player.on(ev.BUFFER_LOADED, push('buffer-loaded'));
         this.timer = window.setInterval(() => this.sample(), SAMPLE_MS);
       }
       stop(): void { if (this.timer !== null) { window.clearInterval(this.timer); this.timer = null; } }

       private pushEvent(kind: string, e: unknown): void {
         const detail = (e as { mediaType?: string } | undefined)?.mediaType;
         this.events.push({ t: performance.now(), label: this.label, kind, detail });
       }
       private computeGaps(): Array<{ start: number; end: number }> {
         const b = this.media.buffered, ct = this.media.currentTime, gaps: Array<{start:number;end:number}> = [];
         for (let i = 0; i < b.length - 1; i += 1) {
           const gapStart = b.end(i), gapEnd = b.start(i + 1);
           // Only holes AHEAD of the playhead matter for stall analysis.
           if (gapEnd - gapStart > GAP_EPS && gapEnd > ct) gaps.push({ start: gapStart, end: gapEnd });
         }
         return gaps;
       }
       private sample(): void {
         const m = this.player.getDashMetrics();
         const s: TelemetrySample = {
           t: performance.now(), label: this.label,
           currentTime: this.media.currentTime, readyState: this.media.readyState,
           bufferLevelVideo: safe(() => m?.getCurrentBufferLevel('video')),
           bufferLevelAudio: safe(() => m?.getCurrentBufferLevel('audio')),
           liveLatency: safe(() => this.player.getCurrentLiveLatency()),
           gaps: this.computeGaps(), paused: this.media.paused,
         };
         // Ring buffer: overwrite oldest past RING_CAP — bounded memory on long soaks.
         if (this.samples.length < RING_CAP) this.samples.push(s);
         else { this.samples[this.sampleHead] = s; this.sampleHead = (this.sampleHead + 1) % RING_CAP; }
       }
       exportJson(): string {
         return JSON.stringify({ label: this.label, samples: this.samples, events: this.events });
       }
     }
     function safe(fn: () => number | undefined): number {
       try { const v = fn(); return typeof v === 'number' && Number.isFinite(v) ? v : -1; } catch { return -1; }
     }
     ```
  2. Export the types (`TelemetrySample`, `TelemetryEvent`) for the overlay.
- **Verification:**
  1. `npm run build` (in `clients/WebClient`) → 0/0 (tsc + vite).
- **Acceptance:** the module compiles; `DashTelemetryCollector` samples buffered-gaps + events without a React dependency; the ring buffer is bounded by `RING_CAP`.
- **Risk:** `getDashMetrics()`/`getCurrentLiveLatency` throw before `STREAM_INITIALIZED` → mitigation: the `safe()` wrapper returns -1.

---

### Block A4: `TelemetryOverlay.tsx` + PlaybackPage/AudioMixer wiring

- **Files:** Create `clients/WebClient/src/pages/Playback/TelemetryOverlay.tsx`; Modify `clients/WebClient/src/pages/Playback/PlaybackPage.tsx` (player init ~:426–459, render); Modify `clients/WebClient/src/pages/Playback/AudioMixer.tsx` (sub-player loop ~:359–407).
- **Inputs:** A3 (imports `DashTelemetryCollector`).
- **Engineering constraints:** React performance (the collector in `useRef`, NOT in state; the overlay reads via a throttled interval, not subscribed to every sample; toggling the overlay does NOT re-mount the player/sub-players — replicate the `AudioMixer` discipline of a graph rebuild keyed off serialized shape); Commentary contract.
- **Reference:**
  - The existing `PlaybackPage.tsx:426–459` (project source) — `next = dashjs.MediaPlayer().create(); … next.initialize(video, mpdUrl, true); setPlayer(next);`. We attach the collector right after `create()`, before `initialize`. AudioMixer `:359–407` — a sub-player is created in the graph-build effect; a collector per each.
- **Implementation steps:**
  1. In `PlaybackPage.tsx`, after `const next = dashjs.MediaPlayer().create();`:
     ```typescript
     // LL-DASH rework Wave 1 — attach a diagnostic collector to the primary player.
     // Held in a ref (NOT state) so sampling never triggers a React render; the overlay
     // reads exportJson()/live values on its own throttled interval.
     const collector = new DashTelemetryCollector(next, video, 'primary', dashjs);
     primaryCollectorRef.current = collector;
     collector.start();
     ```
     On `player.reset()`/unmount — `collector.stop()`. Register it in the `window.__rizocastDashDiag` hook (see step 4).
  2. In the `AudioMixer.tsx` sub-player loop, after `subPlayer.initialize(audioEl, mpdUrl, true);`:
     ```typescript
     // Per-sub-player diagnostic collector (LL-DASH rework Wave 1). Label by track index
     // so the harness can attribute a buffered-gap to a specific audio AdaptationSet
     // (multi-audio N>1 verify, design-doc defect #3).
     const subCollector = new DashTelemetryCollector(subPlayer, audioEl, `audio-${t}`, dashjs);
     subCollectorsRef.current.set(t, subCollector);
     subCollector.start();
     ```
     In graph-teardown — `.stop()` + `.delete()` from the map.
  3. Create `TelemetryOverlay.tsx` — a toggleable panel (hidden by default, toggled e.g. by a "Diag" button or `?diag=1` query): for each collector renders the latest live values (readyState, bufferLevel, liveLatency, active gaps, waiting/stalled counters) on a throttled `setInterval(…, 500)` via a `useRef` snapshot; an "Export" button gathers `exportJson()` from all collectors into a single Blob download.
     ```typescript
     // Overlay reads collectors via a 500 ms interval snapshot (NOT a per-sample
     // subscription) so it adds no per-tick React churn. WHY 500 ms: human-readable
     // refresh; the underlying 250 ms samples are the source of truth for the bundle.
     ```
  4. In `PlaybackPage.tsx` declare a shared hook for the harness:
     ```typescript
     // Autonomous harness (tools/dash-diag) reads telemetry headlessly via this hook —
     // no UI interaction needed (operator autonomy requirement 2026-06-18).
     (window as unknown as { __rizocastDashDiag?: unknown }).__rizocastDashDiag = {
       exportAll: () => ({ primary: primaryCollectorRef.current?.exportJson(),
                           audio: [...subCollectorsRef.current.entries()].map(([t, c]) => [t, c.exportJson()]) }),
     };
     ```
     (subCollectorsRef is passed up from AudioMixer via a callback/ref-prop, or AudioMixer itself writes into the shared `window` hook — pick the less invasive one: AudioMixer registers its collectors via a `registerCollector(label, collector)` callback passed from PlaybackPage.)
  5. Mount `<TelemetryOverlay>` in the PlaybackPage render (behind the toggle).
- **Verification:**
  1. `npm run build` → 0/0.
  2. browser (Playwright MCP `browser_navigate` + `browser_evaluate`): open PlaybackPage, Play, `window.__rizocastDashDiag.exportAll()` → an object with `primary` + `audio[]`; the overlay toggle shows live values; flipping the toggle does NOT re-mount the video (currentTime is not reset).
- **Acceptance:** `window.__rizocastDashDiag.exportAll()` is headlessly accessible and returns telemetry for the primary + all sub-players; the overlay updates live; the toggle does not re-mount the players.
- **Risk:** the sub-collectors are lost on a graph-rebuild (manifest refresh) → mitigation: register/unregister in the same effect that creates/tears down the sub-player (keyed off the serialized channelCounts shape, like the existing graph).

---

### Block A5: Autonomous Playwright harness + client↔server merge

- **Files:** Create `tools/dash-diag/package.json`, `tools/dash-diag/run-diag.mjs`, `tools/dash-diag/merge.mjs`, `tools/dash-diag/README.md`.
- **Inputs:** A1 (chunkMode toggle), A2 (serve-trace), A4 (`window.__rizocastDashDiag`).
- **Engineering constraints:** Resource efficiency (the harness — a short-lived Node process, closes the browser in `finally`); Commentary contract (WHY: the A/B protocol, merge-key segNo).
- **Reference:**
  - Playwright Node API (playwright.dev, fetched 2026-06-18) — headless drive + in-page eval:
    ```javascript
    import { chromium } from 'playwright';
    const browser = await chromium.launch({ headless: true });
    const page = await browser.newPage();
    await page.goto(`${base}/playback`);
    await page.click('text=Play');
    await page.waitForTimeout(durationMs);
    const telemetry = await page.evaluate(() => window.__rizocastDashDiag.exportAll());
    await browser.close();
    ```
    `page.evaluate` runs `window.__rizocastDashDiag.exportAll()` (from A4) in the page context — headless, with no operator clicks.
- **Implementation steps:**
  1. `package.json` with dep `playwright` + script `"diag": "node run-diag.mjs"`.
  2. `run-diag.mjs` — parameters: `--base http://localhost:5080`, `--duration 120`, `--ab` (run both chunk-modes). The protocol per A/B branch:
     - `PUT /api/config` (read the current one, mutate `dash.chunkMode`, write it back); `POST /api/runtime/start` with `deviceName`.
     - launch chromium, goto `/playback`, click Play, `waitForTimeout(duration)`, `page.evaluate(exportAll)` → client JSON.
     - `POST /api/runtime/stop`.
     - Copy/read the server-trace from `logs/logs-*.log` (grep `dash-serve` for the run window).
     - Write it into the evidence bundle directory under `<runId>/<chunkMode>/{client.json,server-trace.jsonl}`.
  3. `merge.mjs` — merge: parse the client buffered-gaps (by time) and the server `dash-serve` lines (by segNo); for each client hole, find the segNo (by live-latency + currentTime → presentation time → segNo, or by the nearest `getHttpRequests` url) and glue on the server `chunks`/`closedUtc`/`servedUtc`. Emit `summary.md`: a "hole @segPos → server chunksPushed → lost or not the last N" table. AV1-vs-H.264: from the server-trace, the first `firstChunkUtc` of the video vs audio rep → startup offset.
  4. A final perceptual prompt (CLI `readline`): "Is there visible lip desync? (y/n)", "Audio lag by channel/track? (note)" → append to `summary.md` as `## Operator perceptual verdict`.
  5. `README.md` — how to run (requires a live Source session with a real source; the deviceName parameter), what is in the bundle, how the re-plan reads it.
- **Verification:**
  1. `node tools/dash-diag/run-diag.mjs --base <url> --duration 30 --ab` against a live host-smoke session → a `<runId>/` directory in the evidence bundle directory with client.json + server-trace.jsonl for mode 1 and 2 + a merged summary.md with perceptual annotations.
  2. `npm install` in `tools/dash-diag` installs playwright without errors.
- **Acceptance:** a single `run-diag.mjs --ab` run autonomously (with no operator clicks except the final perceptual prompt) produces a full evidence bundle for both chunk-modes, with a client↔server merge by segNo.
- **Risk:** segNo correlation is inaccurate (presentation-time→segNo math) → mitigation: the primary key — the client `getHttpRequests('video')` url (contains `<N>.m4s`), the server-trace by the same `<N>`; presentation-time only as a fallback.

---

### Block A6: Evidence-bundle scaffold + run-procedure docs

- **Files:** Create a `README.md` in the evidence bundle directory (gitignored; + `.gitignore` for large JSON if needed); Modify `docs/master-tracker.md` (ledger — mark Wave 1 in progress after approval, done at Step 9).
- **Inputs:** none (in parallel with A5 — the scaffold is independent of its code).
- **Engineering constraints:** Commentary contract (a document is a contract; explain what is in the bundle and how the re-plan consumes it).
- **Reference:** none found (an internal process artifact; the format is set by A5 merge.mjs).
- **Implementation steps:**
  1. The evidence bundle `README.md` — the bundle structure (`<runId>/<chunkMode>/client.json|server-trace.jsonl` + `<runId>/summary.md`), a run matrix for coverage of the 4 defects: (a) H.264 chunk-mode 1↔2; (b) AV1 chunk-mode 1↔2 (drift); (c) multi-audio N>1 (any codec); (d) classic-live MPD (current) as a baseline. For each — what we measure.
  2. Fix the decision criteria for the re-plan: "if tail-loss is confirmed on the server side as delivered-but-not-read → W2 = delivery-timing fix; if not delivered → W2 = serving fix", etc. (an input artifact for the `rizocast-phase-planning` re-plan).
- **Verification:**
  1. The Markdown renders; the links to the design-doc + plan are valid (relative paths).
- **Acceptance:** the evidence bundle `README.md` describes the bundle format + the run matrix of the 4 defects + the re-plan decision criteria.
- **Risk:** none.

---

## Re-plan checkpoint (gate between Wave 1 and Waves 2+)

**After Wave 1 — STOP, do not code the fixes.** The operator + agent study the bundle's `<runId>/summary.md` and **re-plan** via `rizocast-phase-planning` (re-plan). Candidate waves (the approach is chosen BY THE DATA, not fixed here):

- **W2 — tail-chunk delivery.** Candidates from the server-trace results: tune ATO/liveDelay (dash.js drains all 8 chunks before advance) | change the Close-vs-ATO timing | drain the tail before completing the long-poll | a different serving. The decision — from the `dash-serve` correlation.
- **W3 — MPD profile + dash.js settings.** Restore the LL-DASH ATO profile (return `availabilityTimeOffset`/`availabilityTimeComplete` to `MpdWriter`, deliberately fill `buildDashSettings()`) OR legitimize classic-live with a new ADR (amends 0025/0029). **A new ADR is mandatory if the MPD-profile invariant changes.**
- **W4 — AV1 drift.** An OBU content-based keyframe detector (`obu_type=OBU_FRAME` + `frame_type=KEY_FRAME`) in the `BranchManager` startup-gate — codec-agnostic (a long-standing TODO ADR-0033). **A new ADR (amends 0033), since the keyframe-gating invariant changes.**
- **W5 — multi-audio.** A fix from the results of run (a)/(c), if the defect is confirmed.

Each of W2–W5 will receive a full block set at re-plan (Files/Reference/Steps/Verification/Acceptance) under the discipline of this same plan.

## Self-review (writing-plans §8)

1. **Spec coverage:** design-doc defects #1 (tail-loss) → A1+A2+A5 merge; #2 (AV1 drift) → A2 trace + A5/A6 matrix (b), fix in W4; #3 (multi-audio) → A4 sub-collectors + A6 matrix (c), fix in W5; #4 (MPD classic-live) → A6 baseline (d), decision in W3. All 4 are covered by diagnostics in Wave 1; the fixes — data-gated at re-plan (explicitly, not a gap). ✓
2. **Placeholder scan:** no TBD/"handle errors" — error-handling is concrete (`safe()` -1 sentinel, `?.`-guard, `finally` browser.close). ✓
3. **Type consistency:** `DashTelemetryCollector`/`TelemetrySample`/`exportJson`/`window.__rizocastDashDiag.exportAll`/`dash-serve` trace format/`ChunkMode` — the names are consistent between A3↔A4↔A5. ✓
4. **Charter coverage:** A2/A3 (hot path) → resource-efficiency; A3/A4 (React) → React-performance; all → commentary. ✓
