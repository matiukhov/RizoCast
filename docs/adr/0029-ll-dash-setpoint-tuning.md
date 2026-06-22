# 0029. LL-DASH setpoint tuning: target 2.0 s glass-to-glass, segment 1.6 s

- Date: 2026-05-23 (initial); revised 2026-05-26 (segment duration 1.0 s → 1.6 s for A/V sample-grid alignment)
- Status: Accepted
- Related: [ADR-0025](0025-cmafmux-with-managed-mpd-writer.md) (LL-DASH packaging architecture — this ADR tunes the values, not the design), [ADR-0030](0030-dash-per-session-sharded-storage.md) (per-session sharded layout — required follow-on to make sub-2 s segments operationally sound), CLAUDE.md §"Key architectural choices" (LL-DASH target latency phrasing).

## Context

Phase 2's gate range is **2–4 s glass-to-glass**. Pre-tuning measurements (2026-05-23 17:42) showed steady-state lag of **~5.2 s** — above the upper bound — with the entire LL-DASH stack synchronised to a 3.5 s setpoint:

- `dash.js streaming.delay.liveDelay = 3.5`
- `MPD@suggestedPresentationDelay = PT3.5S`
- `MPD ServiceDescription/Latency target="3500" min="2000" max="10000"`
- `MPD ServiceDescription/PlaybackRate min="0.96" max="1.04"` (±4% catchup window)
- `streaming.liveCatchup.maxDrift = 0` (seek-to-live disabled)
- `DashConfig.SegmentDurationMs = 2000` (segments) + encoder GOP = 2 s

Audit found no architectural defect — `cmafmux` chunk-duration=200 ms, MPD ATO formula `segMs - chunkMs`, `rtspsrc.latency=200`, encoder `tune=zerolatency`/`bframes=0`, and `DashStreamEndpoints` true HTTP chunked-transfer-encoding with long-poll were all already correctly configured. The single bottleneck was the setpoint itself — the entire stack was deliberately positioned at the upper bound of the gate window. Catchup constraints (`maxDrift=0`, ±4% rate) also prevented recovery to setpoint after the inevitable startup overshoot from cmafmux's first-fragment fill.

Three approaches considered:

1. **Conservative** — lower only setpoint + relax catchup. Expected ~2.7 s steady-state.
2. **Aggressive** — also halve segment-duration + H.264 GOP from 2 s to 1 s. Expected ~2.0 s.
3. **Diagnose-first** — instrument latency telemetry, decide on data.

Operator chose Aggressive. Wave 1 measurement (Conservative subset applied first) hit 2.7 s, validating the model.

## Decision

Coordinated tuning across all three layers, pushing glass-to-glass into the lower half of the 2–4 s gate window:

| Knob | Old | New | File |
| --- | --- | --- | --- |
| dash.js `streaming.delay.liveDelay` | 3.5 | **2.0** | `PlaybackPage.tsx` |
| dash.js `streaming.liveCatchup.maxDrift` | 0 | **0.5** | `PlaybackPage.tsx` |
| dash.js `streaming.liveCatchup.playbackRate` | ±4% | **±8%** | `PlaybackPage.tsx` |
| MPD `@suggestedPresentationDelay` | PT3.5S | **PT2.0S** | `MpdWriter.cs` |
| MPD `ServiceDescription/Latency` | 3500/2000/10000 | **2000/1500/3000** | `MpdWriter.cs` |
| MPD `ServiceDescription/PlaybackRate` | 0.96/1.04 | **0.92/1.08** | `MpdWriter.cs` |
| `DashConfig.SegmentDurationMs` default | 2000 → 1000 (2026-05-23) | **1600** (2026-05-26) | `ReceiverConfigDefaults.cs` |
| `EncoderLaunchBuilder` H.264 family GOP | 2 s → 1 s (2026-05-23) | **1.6 s** (2026-05-26) | `EncoderLaunchBuilder.cs` |
| `EncoderLaunchBuilder` AV1 family GOP | 2 s | **1.6 s** (2026-05-26) | `EncoderLaunchBuilder.cs` |

### Per-codec GOP carve-out (superseded by 2026-05-26 unification)

Original 2026-05-23 decision kept AV1 at 2 s GOP to spare `rav1enc` extra keyframes. 2026-05-26 revision unifies **both** families at **1.6 s GOP / 1.6 s segment** because cross-family A/V sample-grid alignment (see next section) overrides the keyframe-cost optimisation:
- The keyframe-rate delta from 2.0 s → 1.6 s is +25% — well inside the headroom of even sub-realtime `rav1enc` on consumer CPUs (encode-time cost of a P-frame vs I-frame is ~3-5×, so per-second cost grows ~5-10%, not 25%).
- Operators on hardware AV1 (`nvav1enc`/`qsvav1enc`) see no measurable cost.
- Unifying the two presets at the same segment cadence eliminates the AV1-only operator-action item ("bump `SegmentDurationMs` to 2000 when switching presets") — both presets now drop into the same `1600` default with zero manual coupling.

### Sample-grid alignment rationale (added 2026-05-26)

The previous 1.0 s segment duration produced a slow, monotonic accounting drift between the audio and video Representations: an 8 h overnight soak (2026-05-25 → 2026-05-26) produced 28805 video `m4s` segments vs 28729 audio `m4s` segments — Δ = 76 segments at session end. The recording (single MKV) showed audio and video end-PTS within 21 ms of each other across the same 8 h window, so the divergence was **not** real A/V drift, only a fragment-count mismatch.

Root cause: AAC LC emits one frame per **1024 samples**. At 48 kHz this is exactly `1024/48000 = 0.0213̄ s` per frame, and `cmafmux` closes a fragment on the first frame boundary ≥ `fragment-duration`. With `fragment-duration = 1000 ms`, audio fragments contain `⌈48000/1024⌉ = 47` frames → real fragment duration `47 × 1024 / 48000 = 1.00267 s`. Video at 15 fps + 1 s GOP produces fragments of exactly 1.000 s. The audio Representation publishes ~0.27% fewer fragments per real-time second than video; over 8 h that's 28800 × 0.00267 ≈ 77 fragments — matches measured drift.

To eliminate the drift, segment duration must be chosen so that `segDur × sampleRate / 1024` AND `segDur × fps` are both integer. With AAC LC the constraint is `samplesPerSeg = segDur × sampleRate ≡ 0 (mod 1024)` — equivalent to `sampleRate ≡ 0 (mod 1024/gcd(segDur_in_ms, 1000)·1000/segDur_in_ms)`. With `segDur = 1.6 s` this simplifies to **sampleRate ∈ {16000, 32000, 48000, 96000} Hz** (any multiple of 640 Hz). Video alignment: `1.6 × fps` integer ⇒ **fps multiple of 5** (or rational with denominator dividing 5: 12.5/6.25/2.5). Integer rates 5/10/15/20/25/30/50/60 all align; NTSC-fractional (23.976/29.97/59.94) and 24 fps do **not**.

Industry references for non-integer-second segments:
- Unified Streaming ("So long, audio") recommends 1.92 s for 48 kHz AAC + 25 fps (90 audio frames, 48 video frames).
- Zattoo ("The definitive guide for picking a fragment length") deploys **1.6 s** in production, deliberately chosen to align AAC + E-AC-3 audio with both 25 fps (PAL) and 30 fps (NTSC integer) video grids.

The choice of **1.6 s** for RizoCast picks the lowest segment duration that:
1. Aligns AAC at 48 kHz (75 frames/seg) — RizoCast's first-run default sample rate.
2. Aligns the operator's typical fps options (15/30 fps → 24/48 video frames/seg).
3. Adds < 700 ms of cmafmux fill latency vs the prior 1.0 s, keeping steady-state inside the 2–4 s Phase 2 gate.

### Validation matrix for operator-configured (sampleRate, fps) pairs at segDur=1.6 s

| sampleRate | aligned at 1.6 s? | fps options that ALSO align |
|---|---|---|
| 8000 Hz | ✗ (12.5 frames/seg) | — |
| **16000 Hz** | ✓ (25 frames/seg) | 5, 10, 12.5, 15, 20, 25, 30, 50, 60 |
| 24000 Hz | ✗ (37.5 frames/seg) | — |
| **32000 Hz** | ✓ (50 frames/seg) | 5, 10, 12.5, 15, 20, 25, 30, 50, 60 |
| **48000 Hz** | ✓ (75 frames/seg) | 5, 10, 12.5, 15, 20, 25, 30, 50, 60 |

Combinations outside this matrix do **not** cause runtime failure — `cmafmux` rounds the AAC fragment up to the next 1024-sample boundary as before, and `MpdWriter`'s drift detector logs the resulting accounting Δ as a warning. The SourceAdminClient Settings page surfaces a non-blocking attention badge on the **Audio sample rate** and **Video profile** controls when the operator selects a non-aligned value, with a tooltip explaining the consequence. Per ADR-0010 the config is saved either way.

### Coupling invariant (revised 2026-05-26)

`cmafmux` requires the encoder's GOP duration to be ≤ the muxer's `fragment-duration` (`DashConfig.SegmentDurationMs / 1000`) — otherwise cmafmux buffers input waiting for the next keyframe, producing uneven fragments that break dash.js's segment-duration timeline. With **both** H.264 and AV1 families now at 1.6 s GOP and `SegmentDurationMs=1600`, alignment is automatic across the supported preset set; no operator action is required when switching between AV1+Opus and H.264+AAC.

## Consequences

### Wins
- Wave 1 measurement (Conservative subset — setpoints only, segment/GOP still at 2 s) dropped steady-state from 5.2 s → 2.7 s.
- **Final steady-state (all waves landed) — 2.7 s, operator-ratified 2026-05-23.** Comfortably inside the Phase 2 gate (2–4 s); 48 % improvement vs the 5.2 s baseline. The pre-tuning estimate of 2.0–2.3 s was optimistic — actual floor is dominated by cmafmux's full-fragment-fill latency (~1 s observed) plus dash.js's per-chunk buffer floor (~200–300 ms above liveDelay setpoint). Pushing below 2.5 s would require sub-second chunks or a custom muxer that emits the first chunk before the fragment is full — out of scope for this PR.
- Catchup constraints widened (`maxDrift=0.5` + ±8% rate) enable recovery from transient tab-background pauses or network hiccups; previously the player would silently drift behind live edge and never recover.

### Costs / risks
- **Hard floor: liveDelay must NOT drop below ~1.5 s.** One dropped chunk closer than that and rebuffer is immediate. The Latency.min=1500 / liveDelay=2.0 pair leaves ~0.5 s slack — verified non-rebufferable at 2.7 s steady state in the 2026-05-23 session. With the 2026-05-26 move to 1.6 s segments, cmafmux fill latency grows by ~0.6 s; steady-state is expected ~3.3 s, still inside the 2–4 s gate. Operator must re-validate after the move.
- **No AV1 manual-coupling action.** 2026-05-26 unification of both preset families at 1.6 s GOP makes the previous "operator must bump `SegmentDurationMs=2000` when switching to AV1+Opus" action item obsolete.
- **Bitrate overhead for H.264** from frequent keyframes: at 1.6 s GOP the I-frame rate is `0.625 IDR/s` vs the 2026-05-23 baseline of `1.0 IDR/s` — net ~−10% overhead vs the 1 s baseline, ~+25% vs original 2 s baseline. Acceptable.
- **Operator-facing UI:** SourceAdminClient highlights non-aligning sampleRate (`{8000, 24000}` Hz from the supported list) and non-aligning fps (24/23.976/29.97/59.94) with an attention badge + tooltip. Save is not blocked (ADR-0010), but the operator is warned about timeline drift before they commit.
- **Player pitch artifacts** at ±8% catchup rate are slightly more audible than ±4%, but mild for both music and speech — the dash.js LOLP algorithm only engages catchup briefly on drift.

### Steady-state latency breakdown (measured 2026-05-23)

From Receiver log + HTTP timings on the ratified session:

| Component | Observed | Source |
| --- | --- | --- |
| Encoder GOP / first-keyframe wait | ~1.10 s | `rebase-offset-captured H264 offset=1101 ms` post `dash-build` |
| cmafmux first-fragment fill | ~0.99 s | `dash-init-written +991 ms` post gate-opened |
| HTTP long-poll on live video segment | ~0.99 s typical | `GET /dash/.../v0/51.m4s → 990 ms` request lifetime |
| dash.js liveDelay setpoint | 2.00 s | PlaybackPage.tsx + MPD ServiceDescription |
| Chunk-buffer + decode jitter above setpoint | ~0.30 s | derived from observed lag − liveDelay |
| Startup overshoot (decays slowly under LOLP catchup) | ~0.40 s | not recovered by maxDrift=0.5 within visible window |
| **Glass-to-glass steady-state** | **~2.7 s** | operator-eye preview-vs-DASH clock diff (image #3 and #4) |

### Open issues
- ~~AV1 preset auto-coupling~~ — closed 2026-05-26 by unifying both presets at 1.6 s segment + 1.6 s GOP.
- Receiver-side runtime validation of GOP↔segmentDuration alignment (Source-side runtime status would surface mismatches at `runtime/start`).
- Smaller `chunk-duration` (200 → 100 ms) is plausible for further latency reduction; deferred until needed because more chunks increase HTTP request overhead on slower clients. With 1.6 s segments, 200 ms chunks = 8 chunks/seg — already at the lower end of LL-DASH chunk granularity guidance.
- `MpdWriter` drift detector (7510 event) compares fragment counts, not timeline coverage. With aligned segment/sampleRate the false-positive disappears, but the detector should still be migrated to timeline coverage for robustness against transient one-side stalls — deferred until a soak run shows real-world need.
