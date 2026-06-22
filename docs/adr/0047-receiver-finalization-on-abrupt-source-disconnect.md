# 0047. Receiver: clean stop on abrupt Source disconnect (finalization + fast teardown + Failed-state)

- Date: 2026-06-01
- Status: Accepted

## Context

The operator reported: when closing **Source.Host during an active recording on the Receiver**, "the receiver does not finalize and does not stop." In the logs — `rtsp-ingest-bus-error · Could not receive message. (System error)`, then `SendEvent(EOS) returned false` on all muxer sink pads, `recording-eos-timeout`/`dash-eos-timeout` (`drain-timeout`, 5 s budget) and `GStreamer-CRITICAL gst_mini_object_unref REFCOUNT>0`.

The investigation (3 diagnostic runs, 2026-06-01, event-monitor probes on `identity.sink` / `mux.sink` / leaf sinks + `ffprobe` + GST_DEBUG log) established:

1. **The files are in fact finalized.** On a fatal rtspsrc error (`gst_rtspsrc_loop`, `ret <= GST_FLOW_EOS`) it **pushes EOS downstream itself**. This natural EOS reaches all muxer sink pads and the leaf sinks (`filesink.sink`, `appsink.sink`) — leaf monitors recorded `event=Eos` **before** `recording-stop-begin`; GST_DEBUG shows both `cmafmux` "Draining at EOS"; `ffprobe` of the recorded MKV → `format duration=28.866666`, h264+aac, content up to the last packet 28.83 s (matroskamux `streamable=false` finalized). "Does not finalize" is a false alarm from a false `drain-timeout`.

2. **The graceful vs abrupt difference is ORDER.** The tested (gate) path is stopping the **Receiver while Source is alive**: EOS is injected with a live pipeline, flows end-to-end, the muxer finalizes. The bug is the reverse order: Source dies first, and finalization must happen against a dead `rtspsrc`.

From this — five defects on the abrupt-disconnect path:

- **D1. False 5-second `drain-timeout`.** `RecordingBranch.StopAsync`/`DashBranch.StopAsync` placed a drain-probe on the leaf sink *at the moment of stop* — already **after** the natural EOS had passed. The probe waits for an event that will never come again → always a 5 s timeout + a scary false warning.
- **D2. `gst_mini_object_unref REFCOUNT>0` CRITICAL.** Initial hypothesis: a redundant injection of `SendEvent(GstEvent.NewEos())` into already-EOS pads → a double-unref of the event. **Hypothesis DISPROVEN by the gate run `logs-2026-06-01-09-51-25`:** the injection was skipped (`skipping injection`), and the CRITICAL **still** occurs (`12:52:11.803`, between `branch-teardown` `11.800` and `RTSP teardown completed` `11.806` — i.e. inside `pipeline.SetState(Null)`/`GetState`/`Dispose`, NOT on the EOS path). This is a **pre-existing deferred defect** (master-tracker, deferred from the Phase 2 gate 2026-05-28: "crash-path teardown … non-fatal … same ref-handling class as ADR-0022/0028") — a double-unref of some `GstMiniObject` during NULL/dispose of the rtspsrc-pipeline (probably a race with a still-live rtspsrc streaming thread flailing on a dead socket). **Out of ADR-0047 scope** — remains deferred to Phase 3 (non-fatal: host stable, files valid).
- **D3. ~15-second hang on the NULL transition.** GST_DEBUG: the last line `gst_rtspsrc_pause ... Could not send message. (Received end-of-file)`, then silence ~19 s until the process is killed. Mechanism: after the false 5 s drain `pipeline.SetState(Null)` forces rtspsrc to PAUSE/TEARDOWN a dead server; waiting for the TEARDOWN response blocks on `tcp-timeout` = `15_000_000 µs = 15 s` (set in `ConfigureRtspsrc` for slow encoder cold-start), and `pipeline.GetState(…, StopTimeout=15s)` waits it out.
- **D4 (dominant, user-facing) = "UI hangs in Play, no reaction."** After fixing D1+D2+D3 (pipeline stops in ~87 ms, files valid, gate run `logs-2026-06-01-09-34-03`) the operator reported that **the UI still did not react**. The cause is separate, in the runtime-state machine, not the pipeline: on a **mid-runtime** fault (Source dies in the `Running` state) the only reactor — `MediaPlaneBridgeHostedService.OnIngestFaulted`/`OnBranchFaulted` — called only `ReceiverRuntimeState.PublishFault` (writes a breadcrumb, **does not** change `State`) + auto-disconnect. No one called `MarkFailed`: the orchestrator owns only operator-initiated transitions and does not participate in a mid-runtime fault. Result — `State` was forever stuck in `Running`. The WebClient is entirely driven by `runtime.state` through the status-WebSocket (`RuntimeControls.tsx`: `running` → "■ Stop" button, no error banner), so a stuck `Running` = the UI keeps showing "playing" with no reaction. (Log evidence: after `fault published` there is **no** `Receiver runtime: Running -> Failed` line, unlike the startup-fail path.)

Alternatives for D1/D2: (a) increase the drain budget — doesn't help, EOS already passed; (b) fix flushing — rejected, diagnostics showed there is no flushing, the pads are `already-EOS`. For D3: (a) throw the pipeline into Dispose with a short `GetState` budget — risky (Dispose of a non-NULL pipeline with a blocked rtspsrc task thread); (b) globally lower `tcp-timeout` — breaks startup of slow encoders. For D4: (a) give the orchestrator a hook on mid-runtime faults — more coupling, duplicates the already-existing reactor (bridge); (b) the bridge calls `MarkFailed` directly — chosen (the bridge already reacts to a fault: breadcrumb + auto-disconnect).

## Decision

**A. Build-time EOS drain-latch + skip the injection if already drained.**
Instead of placing a drain-probe in `StopAsync`, at build/attach time a one-shot (`PadProbeReturn.Remove`) EOS probe is placed on the **leaf sink** (`filesink.sink` for recording; `appsink.sink` per-rep for DASH), completing a `TaskCompletionSource` (`RecordingBranch._drainTcs`; `DashRepStream.DrainTcs`). `StopAsync`:
- if the latch is already complete → the muxer was finalized by the natural upstream EOS (abrupt) → **immediate exit, no injection, no wait**;
- otherwise (graceful, Source alive) → inject EOS into the muxer sink pads, then await the latch with the `EosDrainTimeout` budget (5 s).

This eliminates **D1** (no false timeout — the latch is already complete or actually fires) and removes a potential source of the double-unref (injection into already-EOS pads). It does **NOT** eliminate D2 — the CRITICAL occurs even without injection (see D2): its dominant source is NULL/dispose, a separate pre-existing deferred defect.

**B. Bounded teardown of rtspsrc on a dead source.**
In `RtspIngestPipeline.TeardownAsync`, before `pipeline.SetState(Null)`, the rtspsrc `tcp-timeout` is lowered to `TeardownTcpTimeoutUs = 1_000_000 µs (1 s)` (best-effort, in try/catch). A live-localhost TEARDOWN round-trip is sub-millisecond, so the 1 s on the graceful path costs nothing; on a dead source, waiting for the TEARDOWN response falls off in ~1 s instead of 15 s. The startup `tcp-timeout` (15 s) is not touched.

This eliminates **D3** → pipeline teardown in ~1–2 s (actually ~10 ms on the gate run).

**C. A mid-runtime fault moves the state machine to `Failed`.**
`MediaPlaneBridgeHostedService.OnIngestFaulted` and `OnBranchFaulted`, after `PublishFault` (breadcrumb + invalidate media facts), additionally call `ReceiverRuntimeState.MarkFailed(code, message, step)`. `MarkFailed` atomically sets `State = Failed` + breadcrumb, bypasses the transition table (from `Running` it is allowed anyway) and is a no-op if already `Failed` (the root cause sticks). The guard `if (State != Running) return;` in both handlers is preserved — it leaves transitions from `Starting`/`Stopping` to the orchestrator and suppresses secondary faults after the first. `StateChanged` → status-WebSocket → WebClient: the "■ Stop" button → "▶ Start", an error banner `lastError.code: message` appears.

This eliminates **D4** → the UI reacts instantly (state leaves `Running`).

The diagnostic event-monitor probes (`identity.sink`/`mux.sink`, `*-terminal-event`, `*-mux-state`) are removed; the leaf-latch remains as the working mechanism.

## Consequences

- On an abrupt Source crash the recording and LL-DASH are **already finalized** by the natural EOS (this did not change); now the stop is also **fast and quiet on the EOS path**: no false `drain-timeout`, no ~15 s hang (stop ~87 ms). **And, most importantly — runtime goes to `Failed`** (it used to be stuck in `Running`), `State` reaches the WebClient through WS, the UI reacts (Start button + error banner). From `Failed` the operator does Start (`Failed → Starting`) or Stop (`Failed → Idle`); `LastError` is sticky until the next start.
- **The `gst_mini_object_unref REFCOUNT>0` CRITICAL (D2) remains** during NULL/dispose — non-fatal, pre-existing, **deferred to Phase 3** (NOT closed by this ADR; see master-tracker deferred-ledger). ADR-0047 only removed one potential source of the double-unref (injection), but the dominant source is in the dispose path of the gstreamer-sharp fork (ADR-0022/0028 class), requiring a separate root-cause (higher GST_DEBUG mini-object ref-trace / native debug).
- **The bridge now drives the state machine (`MarkFailed`), not just mirrors it (`PublishFault`).** This is sanctioned: `MarkFailed` is public and designed for "fault from any state", and the bridge is the natural owner of the mid-runtime fault reaction (it also does auto-disconnect). The orchestrator still owns operator-initiated transitions; the `State != Running` guard separates the zones of responsibility.
- **Invariant (clarification, not a change):** muxer finalization on stop is **drain-driven**, not an unconditional EOS injection. The injection remains only for the graceful case (Source alive, no natural EOS). The source of truth for "is it drained" is EOS on the leaf sink (`filesink`/`appsink`), not the return of `SendEvent`.
- `tcp-timeout` now has two modes: 15 s at startup (encoder cold-start, `ConfigureRtspsrc`), 1 s at teardown (`TeardownTcpTimeoutUs`). The change is per-session, runtime-settable, does not affect an already-running session.
- Edge case: if the D3 block turns out not to be in waiting for the TEARDOWN response (e.g. joining the task thread), fix B won't close it; then a bounded `GetState` budget is added to NULL. Per the evidence (15 s == `tcp-timeout` exactly, rtspsrc in the PAUSE/TEARDOWN phase) this is not required.
- No tests (operator directive, see CLAUDE.md §Phase 4/5); verification — `dotnet build` 0/0 (obtained). **D1, D3, D4 — gate-verified by the operator** (runs `logs-2026-06-01-09-34-03` + `09-51-25`): stop ~87 ms, `recording-drain-skip`/`dash-drain-skip`, **0** `eos-timeout`, `RTSP teardown completed` ~6 ms after `branch-teardown`, `Runtime failed from Running` (the UI left Play for Failed + error banner — the operator confirmed "the UI stopped and showed an error"), `ffprobe` of the recording valid. **D2 (CRITICAL) — NOT closed** (still in the console output of the 09:51 run), remains deferred to Phase 3.
- Affects the Phase 2 (closed/frozen) Receiver media-plane stop path — a sanctioned change through this ADR (like ADR-0035/0036 for the capture plane). `phase-2.closed.md` is not edited (frozen); the fix record is in `master-tracker.md` (fixes log).
- Numbering: 0037–0046 are reserved (provisional) for Phase 7–11; this post-Phase-2 bugfix takes the next free on-disk number 0047 so as not to renumber ~6 phase docs.
