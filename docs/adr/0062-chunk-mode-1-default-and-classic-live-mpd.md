# 0062. LL-DASH default chunk-mode = 1 (true-LL) + ratify classic-live MPD

- Date: 2026-06-18
- Status: Accepted
- Amends: [ADR-0025](0025-cmafmux-with-managed-mpd-writer.md) (LL-DASH packaging — this changes the chunk-mode default + ratifies the classic-live MPD profile the implementation drifted to), [ADR-0029](0029-ll-dash-setpoint-tuning.md) (setpoint tuning — the LL-DASH `availabilityTimeOffset` profile it described is intentionally NOT restored).
- Related: LL-DASH rework follow-on workstream ([docs/phases/ll-dash-rework-plan.md](../phases/ll-dash-rework-plan.md)); `DashConfig.ChunkMode` (added as the A/B diagnostic knob in the rework's Wave 1).

> **Amendment 2026-06-21 — MPD drops latency hints; client pins liveDelay.** A direct consequence of the classic-live profile ratified here: because the MPD has no `availabilityTimeOffset`, dash.js never enters low-latency mode and therefore **ignores** `suggestedPresentationDelay` and `ServiceDescription/Latency` (DASH-IF low-latency docs require ATO to honour them; dash.js issue #3649 applies ServiceDescription too late in startup; and an explicit client `streaming.delay.liveDelay` takes precedence by spec). Operator-confirmed the player did not hold the MPD `Latency target`. So `MpdWriter` **no longer emits** `suggestedPresentationDelay` / `ServiceDescription` (Latency + PlaybackRate), and `DashConfig.LiveDelayMs` is now consumed **client-side only** — the WebClient (`PlaybackPage`/`AudioMixer` `buildDashSettings`) reads it via `GET /api/config` and pins `liveDelay` + the `liveCatchup` playbackRate window directly. One operator knob, wired straight to the player.

## Context

The LL-DASH rework workstream ran a diagnose-first investigation (Wave 1: an autonomous Playwright telemetry harness + server serve-trace, `tools/dash-diag`) to characterise the long-standing "dash.js plays jerky in the browser" reports before building any fix. Four runs on 2026-06-18 (operator, headed) covered: main-1 H.264 (single- and multi-audio), hardware AV1, and chunk-mode A/B (`DashConfig.ChunkMode` 1 vs 2).

Two facts emerged:

1. **The shipped default `cmafmux chunk-mode=2` (keyframe / monolithic) starves the dash.js buffer at every segment boundary.** It serves whole segments only after the muxer finalizes them (`disk-closed`), so the player drains to near-empty each ~1.6 s segment. On **H.264 — the first-run default codec (`SourceConfigDefaults.FirstRun = H264Aac`)** — this is a *visible per-segment video freeze out-of-box* (operator, head-to-head on the same source: mode=2 "video freezes every 1.5 seconds", mode=1 "smooth, no stutters or freezes"; audio unaffected in both). Hardware AV1 masked the defect (both modes looked smooth). The machine trace flagged it consistently (~74 buffer-empty events / 120 s in mode=2 vs ~6 in mode=1).

2. **`chunk-mode=1` (duration / true-LL) streams sub-fragment chunks live** (`live-inflight`), keeps the buffer healthy, plays smooth, and runs at lower latency (~2.7 s vs ~4 s). The historical concern that mode=1 loses live "tail chunks" → ~0.42 s gaps (the basis for the prior `chunk-mode=2` choice) **did not reproduce on any tested local-encode source** — zero buffered-gaps in every arm. It was likely resolved by the intervening `SegmentBuffer` long-poll/chunked-transfer delivery rework and the move to a classic-live MPD.

Separately, the investigation confirmed the live `MpdWriter` had already drifted from the ADR-0025/0029 **LL-DASH profile** (`availabilityTimeOffset` + `availabilityTimeComplete=false` + the low-latency `ServiceDescription`) to a **classic-live** profile (`SegmentTemplate@duration`, no ATO). Under that classic-live profile, with `chunk-mode=1`, playback is smooth at ~2–4 s glass-to-glass on every tested source. There is no evidence that restoring the ATO profile is required for correctness.

## Decision

1. **Flip the `DashConfig.ChunkMode` default from `2` to `1`** (single point: the `init` default on the `ChunkMode` property in `RizoCast.Contracts/Receiver/ReceiverConfig.cs`; the seeder `ReceiverConfigDefaults` does not set it explicitly and inherits the field default). This fixes the out-of-box H.264 per-segment video freeze. Existing field-less configs inherit the new default and are fixed too. `chunk-mode` remains operator-configurable (no validation, ADR-0010).

2. **Ratify the classic-live MPD profile** as the LL-DASH manifest shape. The ADR-0025/0029 `availabilityTimeOffset` / `availabilityTimeComplete` / low-latency `ServiceDescription` profile is **not** restored — classic-live + `chunk-mode=1` is adequate (smooth, 2–4 s) and is what ships.

## Consequences

### Positive
- Out-of-box browser playback (the shipped `H264Aac` default) is smooth — the per-segment freeze is gone.
- Lower glass-to-glass latency (~2.7 s vs ~4 s).
- `ChunkMode` stays a per-Receiver escape hatch for any deployment that regresses.

### Costs / risks
- **Passthrough IP-camera was not retested** in this investigation (source unavailable). The historical mode=1 tail-chunk loss was last observed on a passthrough source; if a passthrough Receiver regresses to jerky playback, set `dash.chunkMode = 2` for it. This is the one unverified case.
- **Software AV1 (`rav1enc`) AV1+DASH audio-leads-video drift (ADR-0033 known limitation) is unchanged** — out of scope here; it is masked on hardware AV1 (the supported AV1 path) and software AV1 is sub-realtime, not a production path.

### Neutral
- No code-path/lifecycle change — only a default value flips. `cmafmux`, `MpdWriter`, `SegmentBuffer`, and the startup gate are untouched.

## See also
- `tools/dash-diag/` — the diagnostic harness (reusable; `--ab` / `--mode` / `--headed`).
