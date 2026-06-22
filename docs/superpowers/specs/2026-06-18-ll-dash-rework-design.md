# LL-DASH rework — design (diagnose-first, data-gated)

> Brainstorming output for the **LL-DASH rework follow-on workstream** (registered in master-tracker 2026-06-18). Status/progress live in [master-tracker.md](../../master-tracker.md) §"Follow-on workstream ledger — LL-DASH rework". This doc is the approved design; the detailed wave plan is produced next via `rizocast-phase-planning` → `docs/phases/`.
> Created: 2026-06-18.

## Problem statement

LL-DASH works end-to-end, server content validates clean (ffprobe `probe_score=100`, VLC plays the same live MPD smoothly), but **dash.js in the browser does not play smoothly**. The defect has resisted 7+ blind config levers across prior sessions. Four A/B-confirmed / known defects are in scope (operator decision 2026-06-18 — all four):

1. **Browser jerky / live tail-chunk loss (core).** With `cmafmux chunk-mode=1` (duration, ~8 chunks/segment, true-LL), dash.js loses the last ~2 of 8 chunks of ~every other segment → ~0.42 s MSE buffer gaps every ~3.2 s (gap onset at segPos .75), `readyState` stuck at 1, constant `playing↔waiting` oscillation → jerky video + audio drops. The tail chunks **exist on the server** (content complete); they are lost in the live long-poll/chunked-transfer ↔ dash.js handoff. `chunk-mode=2` (keyframe/monolithic) plays smooth but dash.js can't progressively prefetch → buffers ~19 s ahead → defeats the 2–4 s LL goal. The real fix is **live tail-chunk delivery**, not the enum.
2. **AV1+DASH audio-leads-video drift.** `av1parse` marks the sequence-header-only TU as a non-delta-unit, so the startup keyframe gate opens before the true encoder keyframe → audio Representation's CMAF timeline starts before video's → permanent A/V drift in playback. H.264 unaffected. Pending the codec-agnostic OBU content-based keyframe detector (long-standing TODO in ADR-0033).
3. **Multi-audio (N>1 tracks) browser verify.** AudioMixer multi-track validation carried over from the Receiver device-mount ingest workstream (W3 open item).
4. **MPD profile regression vs ADR.** Current `MpdWriter` emits **classic-live** (`SegmentTemplate@duration`, no `availabilityTimeOffset` / `availabilityTimeComplete`), and `buildDashSettings()` returns `{}` (dash.js on defaults) — both diverge from the LL-DASH profile that ADR-0025/0029 specify. Decide: restore the LL profile or ratify classic-live with a new ADR.

## Out of scope

Source capture/encode plane, RTSP contract, recording path (recording is independently ffprobe-clean). **No unit tests** (operator directive — verification ladder instead). New ADR only if a packaging invariant actually changes (amends/supersedes 0025/0029/0030/0033), decided at the re-plan checkpoint.

## Guiding principle — diagnose first

The core defect has defeated repeated blind tuning. Therefore **Wave 1 builds the measurement instrumentation and collects data; the fixes are chosen from that data**, not pre-committed. Only Wave 1 is fully concrete. Waves 2+ are framed with candidate approaches + decision criteria and are **re-planned through `rizocast-phase-planning` after the Wave 1 evidence is in** (operator-approved structure, 2026-06-18).

## Current state (baseline — verified against code 2026-06-18)

| Layer | File | Current behaviour |
|---|---|---|
| Muxer | `src/RizoCast.MediaCore.Receiver/Dash/DashBranch.cs` | `cmafmux chunk-mode=2` (keyframe/monolithic), `chunk-duration=200ms` (inert under mode 2), `start-time-selection=1`, `fragment-duration = SegmentDurationMs (1.6 s)` |
| Manifest | `src/RizoCast.MediaCore.Receiver/Dash/MpdWriter.cs` | **classic-live** `SegmentTemplate@duration`, `startNumber=1`, NO ATO / `availabilityTimeComplete`; `ServiceDescription/Latency` (target=liveDelay, min=max(500,ld-500), max=ld+1000) + `PlaybackRate 0.98/1.02` retained |
| Live delivery | `src/RizoCast.Receiver/Api/DashStreamEndpoints.cs` + `src/RizoCast.MediaCore.Receiver/Dash/SegmentBuffer.cs` | chunked-transfer (`Transfer-Encoding: chunked`, per-chunk `FlushAsync`) + 2 s `LongPollTimeout`; `SegmentBuffer` unbounded-channel fan-out, late-joiner-safe; serve-outcome logging already enumerates `disk-closed`/`live-inflight`/`longpoll-hit`/`longpoll-timeout`/`future-reject` |
| Storage | `src/RizoCast.MediaCore.Receiver/Dash/DashStorageLayout.cs` | per-session `<dashRoot>/<session>/`, sharded `<bucket:D4>/<rep>/<N>.m4s`, `SegmentsPerBucket=1000` |
| Startup gate | `src/RizoCast.MediaCore.Receiver/Branching/BranchManager.cs` | parser.src buffer-flag gate (`!DeltaUnit`) on video, captures `_rebaseOffsetNs`; audio gated until `_rebaseOffsetNs>=0`; AV1 uses same buffer-flag check as placeholder (the drift bug) |
| Player | `clients/WebClient/src/pages/Playback/PlaybackPage.tsx` | `buildDashSettings()` → `{}` (defaults); `lowLatency=false` default (Smooth, liveCatchup OFF); `liveDelaySeconds` + `lowLatency` sourced from `DashConfig`; primary pinned to a0 |
| Mixer | `clients/WebClient/src/pages/Playback/AudioMixer.tsx` | one hidden `<audio>` + dash.js sub-player per track 1..N-1; per-channel `ChannelSplitter`→`Gain`→destination; no drift-seek (only user-scrub / >5 s); sub-players share primary's `liveDelay` + mode |

The baseline is a hybrid: **monolithic chunk-mode=2 + classic-live MPD + empty dash.js settings + Smooth default** — consistent with "many levers tried, settled on smooth-ish at the cost of LL latency."

## Wave 1 — Diagnostics & instrumentation (fully concrete)

**Goal:** reproduce and **quantify** the precise mechanism of each of the 4 defects, with maximally autonomous collection.

**Autonomy requirement (operator, 2026-06-18):** Wave 1 collects everything machine-measurable **autonomously** with minimal user involvement. The only manual input is the **perceptual verdict** that cannot be auto-collected: presence/absence of lip-sync desync, and per-channel/per-track audio lag. The harness records those as structured annotations folded into the same evidence bundle (one short manual step at the end of a run).

Components:

- **Browser telemetry overlay** — a toggleable dev panel on `PlaybackPage` (UI-toggle ethos): samples `video.buffered` ranges, `readyState`, `waiting`/`playing`/`stalled` events, a gap detector (records gaps + their segPos — .75 = tail-loss signature), live-edge lag; for multi-audio, the same per AudioMixer sub-player. Writes to a ring-buffer + JSON export. Stays in the codebase as a permanent diagnostic.
- **Server serve-trace** — extend the existing `LogServe` serve-outcomes with, per segment: chunks pushed, byte count, `Close()` timestamp vs the client's advance to N+1, segNo. Enables correlating a client-side gap with the server-side tail-chunk push by segNo/time.
- **Autonomous harness** — Playwright-driven (Playwright MCP available): opens PlaybackPage, clicks Play, runs the A/B (`chunk-mode` 1↔2 via config/dev flag), samples the overlay telemetry, pulls the server serve-trace, and **auto-merges** client+server records by segNo/time into one evidence bundle (JSON + a human-readable summary). AV1-vs-H.264 `tfdt`/PTS-offset is derived automatically from the trace.
- **Perception capture** — at the end of an autonomous run the harness prompts the operator for the perceptual verdicts (desync yes/no, per-channel audio lag note) and embeds them in the bundle.

**Wave 1 acceptance:** for each of the 4 defects, the evidence bundle contains the machine-measured mechanism (tail-chunk loss segPos + which chunks arrive vs drop under A/B; AV1 vs H.264 startup tfdt offset; multi-audio per-track buffer/gap behaviour; MPD-profile effect) collected autonomously, plus the operator's perceptual annotations. This evidence is the input to the re-plan.

## Re-plan checkpoint (gate between Wave 1 and Waves 2+)

After Wave 1, operator + agent review the evidence and **re-plan the concrete fixes through `rizocast-phase-planning`**. Expected candidate waves (approach chosen from data, NOT pre-committed here):

- **W2 — tail-chunk delivery.** Candidates: tune ATO/liveDelay so dash.js drains all 8 chunks before advancing; change Close-vs-ATO timing; or alter serving so the tail is delivered before long-poll completes. Chosen from serve-trace data.
- **W3 — MPD profile + dash.js settings.** Restore the LL-DASH ATO profile **or** ratify classic-live with a new ADR (amends 0025/0029); restore `buildDashSettings()` deliberately.
- **W4 — AV1 drift.** OBU content-based keyframe detector (`obu_type=OBU_FRAME` + `frame_type=KEY_FRAME`) in the startup gate — codec-agnostic, the standing ADR-0033 TODO.
- **W5 — multi-audio.** Fix per the run findings (if any defect surfaces).

## ADR implications

A new ADR is created at the re-plan checkpoint **only if** a packaging invariant actually changes — live chunk-delivery semantics, MPD profile (classic-live vs LL), or keyframe-gating — amending/superseding ADR-0025/0029/0030/0033. Wave 1 (instrumentation only) does not change an invariant and needs no ADR.

## Verification (no unit tests — operator directive)

Per block: `dotnet build` 0/0 (Receiver) and/or `npm run build` 0/0 (WebClient); IT default suite green where Source behaviour is touched (Wave 1 touches Receiver + WebClient, not Source — IT regression only); host-smoke for any media-plane change; operator perceptual gate for desync/audio-lag.
