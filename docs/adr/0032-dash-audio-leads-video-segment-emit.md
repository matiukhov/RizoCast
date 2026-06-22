# 0032. LL-DASH: audio-leads-video segment-emit phase offset as healthy baseline

- Date: 2026-05-26
- Status: Accepted
- Related: [ADR-0025](0025-cmafmux-with-managed-mpd-writer.md) (`cmafmux` per Representation + managed `MpdWriter` — the behaviour this ADR describes is intrinsic to the chosen architecture), [ADR-0029](0029-ll-dash-setpoint-tuning.md) (segment duration 1.6 s + sample-grid alignment — establishes the grid on which this offset is measurable), [ADR-0007](0007-recording-and-dash-independent-enable-synchronous-lifecycle.md) (recording + DASH — independent branches).

## Context

A 3-hour soak session on 2026-05-26 09:29–12:29 UTC confirmed that `MpdWriter` logs steadily emit a `7510 dash-rep-drift` warning with `driftSegs=2` (audio rep `a0` leads video rep `v0` by 2 segments at the moment of sampling). Over the run there were 2835 such warnings, averaging one every ~3.8 s. The `7624` heartbeats for the same segment counter:

```
10:44:00.750 — rep=a0 segs=2779 sinceStartSec=4446
10:44:02.347 — rep=v0 segs=2779 sinceStartSec=4446
```

The same segment №2779 is committed on video ~1.6 s later than on audio — exactly one segment duration. This is a **phase offset**, not **drift** (sustained, not growing: across the whole run driftSegs never exceeded 2, except short 2→3→2 transitions around transients).

`DriftWarnThresholdSegments = 2` (`MpdWriter.cs:71`) was set during the initial instrumentation (plan zippy-watching-hartmanis.md, 2026-05-25) before long soak measurements. In practice steady-state is exactly equal to this threshold — warnings are emitted continuously, losing their signal value.

### Initial (mistaken) hypothesis

Initially the rep-skew was explained by "video traverses a heavier chain, audio a much lighter one". A code audit (`Branching/BranchManager.cs:318-372`, `Dash/DashBranch.cs:328-466`, `Ingest/RtspIngestPipeline.cs:501-525`) showed that **the chains are topologically identical**:

```
rtspsrc → demux/srcpad → depay → parse → identity → tee → q_dash → capsfilter → cmafmux → appsink
                                                          → q_rec  → matroskamux (shared, downstream of the recording branch)
```

Audio and video differ only in the specific factory IDs (`rtph264depay`/`h264parse` vs `rtpaacdepay`/`aacparse` etc.), not in the count or shape of elements. The "chain heaviness" hypothesis is refuted.

### The real mechanism

The phase offset is produced by the **intrinsic behaviour of `cmafmux` + CMAF spec requirements**, not by upstream chains:

1. **`cmafmux` fragment-close semantics.** To form `moof`/`tfdt` correctly, the muxer needs to know the duration of the last sample of the current fragment — which means waiting for the *first sample of the next fragment*. The wall-clock latency of this "wait one sample" equals the pad's inter-frame interval:
   - Audio AAC LC @ 48k: 1024 samples / frame = **21.33 ms**
   - Video H.264 @ 15 fps: **66.67 ms** (at 30 fps it would be 33.33 ms, at 60 — 16.67 ms; the difference shrinks as fps grows)

2. **Video keyframe-alignment requirement.** A CMAF video fragment **must** start with an IDR. `cmafmux` closes the current video fragment only after seeing the keyframe of the next GOP (h264parse / av1parse sets `!BufferFlags.DeltaUnit`). Audio has no equivalent — every AAC frame is self-contained and any may be the first in a fragment. This gives video an additional "wait for IDR" beyond "wait one frame".

3. **Sample-grid quantization (ADR-0029).** At 1.6 s segments + 15 fps + 48 kHz AAC both grids divide 1.6 s without remainder (24 video frames exactly, 75 AAC frames exactly). Therefore the phase offset is **constant** (≈ one segment duration) rather than accumulating — which is exactly what the logs show.

Of the three components the dominant one is **(2) keyframe-alignment** (~1 GOP = 1.6 s = exactly matches the observed offset); (1) adds a ~45 ms second-order effect; (3) prevents accumulation, it does not create the offset.

## Decision

1. **Document the phase offset as a healthy baseline.** `driftSegs=1` (instantaneous) and **`driftSegs=2`** (instantaneous, sampled at the moment of the audio-side commit of segment N+1, when video has not yet committed N+1) are **expected steady-state**, not a bug. This is intrinsic to `cmafmux` + CMAF + the per-rep architecture (ADR-0025). Player-side it is fully transparent: dash.js sees each rep's `presentationTimeOffset` and aligns them by media-time independently of server-side publish-time skew.

2. **Raise the warn threshold `DriftWarnThresholdSegments` from 2 → 3.** With sustained `driftSegs=2` the warnings lose signal value (2835 events over a 3 h soak). A threshold of 3 catches real regressions — transients like the 10:45:31 UTC glitch (where drift briefly jumped 2→3 → 2 synchronously with `7623 dash-fragment-gap`) are correctly classified as Warning, and steady-state becomes quiet. `DriftErrorThresholdSegments=10` is unchanged.

3. **Do not change the architecture, do not introduce compensation.** Any attempt to "align" the audio/video segment-emit timing (e.g. holding audio back until the video commit) would break one of the ADR-0025 invariants (per-rep independence, fragment delivery as soon as ready) and downgrade the LL-DASH-style chunked-transfer-encoding semantics — chunks must be emitted without delay.

4. **Regression signal — sustained `driftSegs ≥ 3` OR growing drift.** In the runbook (TBD `docs/ops/`): if 7510 warnings are emitted continuously with `driftSegs ≥ 3` for longer than ~10 s, or driftSegs grows monotonically — this indicates video-side back-pressure (encoder stall, parser hang, queue overflow downstream of the cmafmux video appsink). A single transient 2→3→2 within 1-2 seconds is normal, in particular when synchronous with any `7623 dash-fragment-gap`.

## Consequences

- **What it gives.** A stable telemetry baseline: 7510 warnings again become actionable instead of background noise. Documenting the mechanism removes the recurring "where does this lag come from?" in future sessions. A clean closure of the "video chain heavier" hypothesis — the next ADR/troubleshooting won't go looking for optimizations in depay/parse/queue.
- **What it costs.** One extra warning-level boundary (driftSegs=2 is now Information-level — but `7510` remains a Warning-only event; at `driftSegs < 3` it is not emitted at all, not downgraded to Info). If in the future fps / segment duration / sample rate change and the phase offset grows to 3+ segments, the baseline must be revisited in a new ADR (the sample-grid algebra in [ADR-0029](0029-ll-dash-setpoint-tuning.md) remains the reference for computing the expected offset).
- **Invariant.** In steady-state on supported `(sampleRate, fps)` pairs (ADR-0029) `driftSegs ∈ {0, 1, 2}` continuously, with a median of 2. Sustained `driftSegs ≥ 3` is a regression.
- **Code change.** `MpdWriter.cs:71` — `DriftWarnThresholdSegments` 2 → 3. One-line change.
- **Evidence.** The 3 h soak run is the authoritative baseline. Video packet timing confirms the offset does not accumulate (162021 video frames over 10802 s = 15.000 fps exact, with no long-term drift).

## References

- `src/RizoCast.MediaCore.Receiver/Dash/MpdWriter.cs:60-78` — diagnostic event constants
- `src/RizoCast.MediaCore.Receiver/Dash/DashBranch.cs:328-466` — per-rep cmafmux chain
- `src/RizoCast.MediaCore.Receiver/Branching/BranchManager.cs:318-372` — tee fan-out (recording + dash queues)
- `src/RizoCast.MediaCore.Receiver/Ingest/RtspIngestPipeline.cs:501-525` — depay/parse factory mapping (per-codec, structurally uniform across audio/video)
- DASH-IF IOP Low-Latency-Live spec §3.2.4 (presentationTimeOffset + chunked delivery)
- CMAF spec ISO/IEC 23000-19 §7.3.2 (moof sample-duration determination — requires next-sample knowledge)
