# 0059. Shared clock + shared base-time across per-source producers (eliminating A/V skew)

- Date: 2026-06-12
- Status: Accepted (Phase 10 rework; operator host-smoke 2026-06-13 — VLC: A/V in sync, overall latency ~3 s → ~1 s). Complements [ADR-0042](0042-multi-source-capture-pool.md) (producer-per-source) and [ADR-0043](0043-inprocess-raw-fanout-composition.md) (fan-out; PTS is rebased per-consumer starting with [ADR-0060](0060-per-device-timeline-rebase.md)).

## Context

After the Phase 10 rework each pool source is a **separate `Gst.Pipeline`** (`producer_<sourceId>`, ADR-0042). Producers open **sequentially** (`OpenProducerAsync` blocks acquire until PLAYING + first-buffer), and a device on mount pulls several sources (2 cameras + microphone).

GStreamer assigns each pipeline **its own** `base_time` at the moment of its own PAUSED→PLAYING transition. The cameras (`mfvideosrc`) reach PLAYING seconds later than the microphone, so the producers' running-time origins diverge by exactly this startup stagger.

`RawFanout` (ADR-0043 §Decision 1) carries buffer PTS **verbatim** into the device composition (`do-timestamp=false` on every cell/mic `appsrc` in `DeviceLaunchBuilder`). This means video buffers carry PTS in the video producer's running-time domain, audio in the audio producer's domain. The `compositor` and the audio encoder inside the device pipeline forward these PTS as-is to the RTP payloaders, and the RTSP client ends up with a **constant A/V offset**.

**Reproduced 2026-06-12** (operator: 2 cameras + stereo mic, VLC directly): video lags audio by ~2 s, with no artifacts. The log `logs-2026-06-12-16-29-03.log` shows the baseline timings:

```
16:30:12.363  producer-open vs-34ec (camera 1) → PLAYING ~12.36
16:30:12.863  producer-open vs-b739 (camera 2) → PLAYING ~12.86
16:30:13.473  producer-open as-c669 (mic)      → PLAYING ~13.47
```

`base_mic − base_cam1 ≈ 1.1 s`. For one real moment `W`: `PTS_audio = W − base_mic`, `PTS_video = W − base_cam1 = PTS_audio + 1.1 s`. The audio PTS is **smaller** → presented earlier → **video lags**. The sign and order of magnitude match what is observed (on a real run with slower hardware startup the stagger reaches ~2 s). The two cameras are also out of sync with each other (Δ≈0.5 s), but this is less noticeable than the A/V skew.

The prior assumption "A/V alignment now happens at the device compositor" (an ADR-0042-era comment in `CapturePipelineHost`) is **wrong**: the `compositor` aligns the tracks by PTS, but the sources' PTS domains were different.

### Alternatives considered

- **`do-timestamp=true` on the device appsrc.** Re-stamps buffers with the device clock at arrival time — both paths land in one domain, but the offset becomes equal to the difference in capture latencies (camera vs audio), and the real capture time is lost. Hides the problem, does not solve it. Rejected.
- **Symmetric delay of one path by the measured delta.** The delta is not constant between runs (depends on hardware initialization speed) — it would require runtime measurement and adjustment. A band-aid. Rejected.
- **A single shared producer for all sources (revert ADR-0042).** Returns a single base_time, but breaks per-source refcount/reuse and source-failure isolation — the foundation of Phase 10. Rejected.

## Decision

1. **All producer pipelines are forced onto ONE shared clock and ONE shared base-time.** `CapturePipelineHost` holds `_sharedClock = SystemClock.Obtain()` and `_sharedBaseTime`. They are applied in `ApplySharedClock(pipeline)`, called from `DriveToPlayingAsync` **before** `SetState(Playing)` (a common point for both single-kind producers).

2. **Three steps, the order is critical:**
   1. `pipeline.UseClock(_sharedClock)` — forces the shared clock and **disables** clock auto-selection (otherwise each pipeline could pick its own provider clock, and the base-times would remain incomparable).
   2. `pipeline.StartTime = Constants.CLOCK_TIME_NONE` — forbids the pipeline from **recomputing** `base_time` on the PAUSED→PLAYING transition (the very default behavior that produced the skew). With start-time = NONE the bin leaves base-time exactly at what we set.
   3. `pipeline.BaseTime = _sharedBaseTime` — stamps the shared origin.

3. **The anchor is captured once, lazily.** `_sharedBaseTime = _sharedClock.Time` is fixed when the **first** producer opens (under `_clockGate`) and reused for the whole lifetime of the host. A producer opened later (grace-reopen, late device mount) gets a base-time "in the past", and its live source immediately stamps a positive running-time — consistent with the already-running producers. The anchor is **not** reset on a full teardown of the pool: running-time monotonicity matters more, there is no overflow (nanoseconds in a ulong → hundreds of years).

4. **The device pipeline (RTSP media) is NOT touched.** Inside one device pipeline both paths already carry mutually-consistent producer-domain PTS; the device's own base-time adds the **same** latency to both paths, not a relative offset. The skew is removed at the source — a minimal-area fix, within the capture-producer scope.

### §parallel-open (latency-mitigation, 2026-06-12)

The shared frozen anchor (Decision 3) exposed a latency regression: the device pipeline (inside gst-rtsp-server) gets ITS OWN base-time at connect time, while producer buffers carry PTS = `clock − sharedBase`; the RTP sink synchronizes to the clock and holds "future" buffers for `device_play − sharedBase` ≈ the **producer open span** (producers open one after another, the cameras are slow). The full solution is a per-device rebase of the producer timeline into the consumer timeline (a separate pass, amends ADR-0043). Implemented in [ADR-0060](0060-per-device-timeline-rebase.md). As a **partial** measure here the span itself is shortened:

5. **Producer-open is moved out from under the lifecycle gate (`CaptureLifecycle`).** `AcquireAsync` is split into three phases: (1) under `_gate` — a fast refcount reservation + dispatch of `OpenProducerAsync` via `Task.Run` (the synchronous PLAYING/GetState/first-buffer wait moves to the thread pool, does not hold the gate), the task is published into `_openInFlightBySource`; (2) **outside** the gate — await the open task (opens of DIFFERENT sources run in parallel); (3) under `_gate` — finalization (open-bookkeeping + branch-open + snapshot). A concurrent acquire of THE SAME source finds the in-flight task and waits on it, without opening a second producer. `DeviceMediaBinding.WireAndAcquire` starts the acquires of all sources at once (`WhenAll`) instead of a sequential loop. The open span of N sources drops from ~`sum(open)` to ~`max(open)` (per the 2026-06-12 log: ~1.68 s → ~0.66 s). The ForceClose/CloseAsync-vs-open race (close sweeps the refcount table + `host._producers` while an open is in flight off-gate → the producer is added as an orphan) is handled **defensively** in Phase 3: the opener detects the wiped reservation (`_consumersBySource` no longer contains the sourceId) and closes the just-opened orphan via `CloseProducerAsync`, throwing `OperationCanceledException`; in-flight removal is identity-protected (`ReferenceEquals`) against an ABA from a new acquire. This is a **mitigation**, not an elimination: latency still grows with producer uptime until the full per-device rebase.

6. **The producer's build phase is serialized (`_buildLock` in `CapturePipelineHost`).** The gstreamer-sharp binding is **not** thread-safe for concurrent pipeline construction: simultaneous registration of GSignals (`appsink.NewSample +=` in `RawFanout`) / creation of `GLib.Object` wrappers from two thread-pool threads corrupts the closure table and surfaces as an unstable `GLib.SignalClosure.MarshalCallback` NRE when `new-sample` fires (repro 2026-06-12: default IT ~1 in 6, clean baseline 4/4). Therefore the fast build phase (element create + link + signal-subscribe) is held under `_buildLock`, while the **slow** drive (`SetState(PLAYING)` + GetState + first-buffer wait) runs without it — drives of DIFFERENT sources still overlap (the gain is kept), there is no concurrent construction. After the fix, 12/12 clean runs. Additionally a double-remove of the first-buffer probe was removed (the one-shot probe self-removes + a repeated `RemoveProbe` in finally) — extra churn that aggravated the same race; now `RemoveProbe` runs only if the probe has not yet fired (`firstBufferTcs` not completed).

## Consequences

- **What it gives.** Cross-source PTS become mutually comparable → A/V skew is eliminated at the RTSP client (and the video-video desync between cameras too). Does not grow end-to-end latency (no symmetric delays). A fix at the source — recording and LL-DASH on the Receiver inherit it for free.
- **What it costs.** The host holds a process-shared clock for its whole lifetime. A producer opened much later than the first one starts with a large positive running-time — fine for live, but downstream logic that asserts "running-time starts near 0" must account for it (the device startup-gates of ADR-0033 rebase by the first keyframe, so they are unaffected).
- **Invariant (new).** All per-source producer pipelines MUST share `_sharedClock` + `_sharedBaseTime` via `ApplySharedClock` before PLAYING. Any future producer path (a new `SourceType`, a separate pipeline for passthrough) must observe this, otherwise the verbatim-PTS fan-out (ADR-0043) will diverge again. ADR-0042 §"producer per source" and ADR-0043 §Decision 1 are read together with this ADR.
- **Relation to ADR-0056.** ADR-0056 removed a ~150 ms A/V skew from `audiomixer` latency (within one producer). This ADR removes a separate, larger (~1–2 s) skew from the **inter-producer** base-time divergence that appeared with the split into per-source pipelines. Both are needed.
- **Tests.** No unit tests (project policy). Validation is host-smoke: VLC directly to the device mount, hands-in-frame clap, measure the A/V delta (not burst-vs-overlay — see memory `burst-injector-audiomixer-200ms-av-lag`). Target: a delta within the capture latency (~tens of ms), without a constant 1–2 s offset.
- **Docs sync (same PR).** CLAUDE.md §Architectural invariants (the line about the producers' shared clock/base-time + a link here); `docs/adr/README.md` (line 0059). Config-contract/API do not change → `docs/contracts.md`/`docs/api.md` without edits.
