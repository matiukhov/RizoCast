# 0030. LL-DASH per-session folders + sharded segment storage

- Date: 2026-05-23
- Status: Accepted
- Related: [ADR-0025](0025-cmafmux-with-managed-mpd-writer.md) (LL-DASH packaging design — this ADR changes only on-disk layout, not muxer/MPD shape), [ADR-0029](0029-ll-dash-setpoint-tuning.md) (segment-duration drop to 1 s — required this layout change to keep NTFS healthy), CLAUDE.md §"Key architectural choices".

## Context

Pre-change layout was flat under the dash root, with a single MPD at the root and per-rep subfolders containing all init + media segments for the current runtime session:

```
wwwroot/dash/
  manifest.mpd
  v0/
    init.mp4
    1.m4s
    2.m4s
    ...
  a0/
    init.mp4
    1.m4s
    ...
```

Two operational problems with that layout once Phase 2 tuning landed:

1. **Cleanup-at-start was load-bearing.** Each `runtime/start` had to wipe leftover artefacts (`CleanStaleDashArtifacts` in `DashBranch.cs`) because the dash root outlived the runtime lifecycle. Without it, dash.js could fetch a stale segment 5 from a prior crashed session, decode it as live, and loop on stall/rewind/re-fetch — the rav1enc-starvation incident documented in master-tracker blockers log Bug A (2026-05-20). Prior LL-DASH recordings were lost on every start by construction.

2. **File-count explosion at 1 s segments.** ADR-0029 lowered `SegmentDurationMs` from 2000 to 1000. Combined with the operator-set `timeShiftBufferDepthSeconds=86400` (24 h) that produces **86 400 segments per Representation per session**. At a 2×4 multi-track layout (1 video + 8 audio reps) the per-folder count climbs past 770 k. NTFS directory b-trees degrade noticeably past ~100 k entries — every readdir / file-open in the steady-state hot path becomes a linear scan.

## Decision

Two layered changes encapsulated in a new `DashStorageLayout` pure helper:

### 1. Per-session subfolders

Each `runtime/start` creates a fresh subfolder under the dash root:

```
wwwroot/dash/<sessionId>/
```

where `<sessionId> = "runtime-{DateTimeOffset.UtcNow:yyyy-MM-dd-HH-mm-ss}"` (mirrors recording-branch naming convention per CLAUDE.md §API surface, `runtimeArtifactId rx-* → runtime-*`). Second-precision timestamps risk collision on rapid restart; `DashStorageLayout.AppendCollisionSuffix` handles 1..999 retries via `-NNN` suffix.

Prior sessions stay on disk — operators can replay any session via a direct URL (`/dash/runtime-2026-05-23-18-47-00/manifest.mpd`). No cleanup-at-start, no migration. `CleanStaleDashArtifacts` deleted entirely.

### 2. Sharded media segments

Inside each session, media segments are bucketed by `floor(segmentNumber / 1000)`, formatted `D4`:

```
wwwroot/dash/<sessionId>/
  manifest.mpd
  v0/
    init.mp4                            ← init NOT sharded (one file per rep per session)
  a0/
    init.mp4
  0000/                                  ← bucket 0 (segments 0..999)
    v0/
      1.m4s
      2.m4s
      ...
    a0/
      1.m4s
      ...
  0001/                                  ← bucket 1 (segments 1000..1999), crossed every ~16 min at 1 s
    v0/...
    a0/...
```

`SegmentsPerBucket = 1000` is the constant — NTFS-comfortable + ~16 min bucket-boundary cadence at 1 s segments → mkdir cost amortises over thousands of writes. Hot path skips `Directory.CreateDirectory` until the writer crosses a bucket boundary (`DashRepStream.LastBucketCreated` cache).

Init segments are not sharded: there's exactly one per rep per session, putting them in a `0000/` folder would add a level for no benefit and would force the URL template to include `$Bucket$` (which DASH doesn't support).

### Browser-facing URLs

Three routes on `DashStreamEndpoints`:

- `GET /dash/{session}/manifest.mpd`
- `GET /dash/{session}/{rep}/init.mp4`
- `GET /dash/{session}/{rep}/{N}.m4s` — handler computes bucket internally; browser does not see bucket

The MPD's `SegmentTemplate.media = "$RepresentationID$/$Number$.m4s"` is unchanged. Browser resolves segment URLs relative to the MPD URL, producing `/dash/{session}/{rep}/{N}.m4s` automatically; the server-side `DashStorageLayout.GetSegmentPath` maps `{N}` → bucket-folder on disk lookup. Bucket is a server-side storage detail invisible to the wire format.

### Live-vs-historical session matching

`DashStreamEndpoints.HandleSegment` compares the request's `{session}` against `IDashSegmentRegistry.CurrentSessionId`:

- **Match (current session)** → live fast path (`TryGetLive` + long-poll on miss).
- **Mismatch (historical session)** → straight to disk, no long-poll (no live writer can ever produce that segment).

## Consequences

### Wins
- Prior LL-DASH sessions survive across runtime cycles — operators can rewatch / replay arbitrary historical sessions.
- Cross-session URL bleed-through (the rav1enc-starvation incident) becomes structurally impossible — every session's URLs include a unique `{session}` segment that doesn't match any other session's URLs.
- 1 s segments + 86 400 s retention fit comfortably in 1 000-file folders (NTFS-fast).
- `CleanStaleDashArtifacts` (~100 lines + two log events) deleted.
- Retention-driven cleanup, when eventually implemented, gets cheap: one `Directory.Delete(sessionRoot, recursive: true)` per pruned session.

### Costs / risks
- **Unbounded disk growth across sessions.** Recording is already not auto-cleaned per CLAUDE.md §Open issues; DASH inherits the same operator-managed-housekeeping posture. Deferred follow-up: background service that prunes session folders by age or total size cap.
- **Coupling to the `wwwroot/dash/` literal in `DashStreamEndpoints.GetWwwrootDashRoot`** for the historical-session fallback path. If `cfg.Dash.Root` ever changes from `"dash"`, the fallback breaks (live path still works via registry). Acceptable for now; would need DI into the endpoint to fully address.
- **Migration:** old non-session segments under `wwwroot/dash/<rep>/...` (pre-upgrade artefacts) become invisible to the new endpoint. Operator can delete manually; the new code does not consume them.

### Open issues
- AV1 preset still requires operator to manually adjust `SegmentDurationMs` (carried over from ADR-0029).
- Browser-side replay UI (listing historical session folders + offering playback) — out of scope for this PR; disk content is already URL-accessible.
- `D4` bucket format caps at 9999 buckets = ~115 days at 1 s segments; widen to `D6` if retention windows ever grow that far.
