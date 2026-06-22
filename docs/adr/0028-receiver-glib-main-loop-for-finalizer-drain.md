# 0028. Receiver host runs a dedicated GLib `MainLoop` thread for finalizer drain

- Date: 2026-05-22
- Status: Accepted
- Related: [ADR-0022](0022-gstreamer-sharp-in-repo-fork.md) (in-repo gstreamer-sharp fork — exposes the leak class), [ADR-0011](0011-shared-source-capture-refcount.md) (Source-side capture lifecycle — already has a MainLoop via `RtspServerHost`), CLAUDE.md §"Architectural invariants" (extended in this PR), memory entry `glib-opaque-leak-without-main-loop`.

## Context

Operator captured `publish/Receiver.Host.exe_260522_194951.dmp` (583 MB) after observing growing memory usage during a 6 minute LL-DASH session. Managed-heap analysis via `dotnet-dump analyze` showed only ~19 MB of CLR-tracked objects but revealed 25,416 instances of each of:

- `GLib.Timeout+TimeoutProxy`
- `GLib.Timeout+TimeoutHandlerInternal`
- `GLib.TimeoutHandler`
- `GLib.Opaque+FinalizerInfo`

All four sets matched 1:1 and all were in finalizer-pending state with zero GC roots. The dump's elapsed wall time (~370 s) → leak rate ≈ 68/s, which lines up with `DashBranch.OnNewSample` firing on cmafmux's sub-buffer cadence (chunk-duration=200 ms × multiple sub-boxes × 2 representations).

### Mechanism

Decompiling `glib-sharp.dll` (the in-repo fork per [ADR-0022](0022-gstreamer-sharp-in-repo-fork.md)) shows `GLib.Opaque.~Opaque()` — the finalizer that runs for every gstreamer-sharp wrapper (`Gst.Buffer`, `Gst.Sample`, `Gst.Caps`, `Gst.MapInfo`, `Gst.Pad`, `Gst.Pipeline`, ...) — schedules the actual native `g_object_unref` via:

```csharp
Timeout.Add(50u, finalizerInfo.Handler);
```

This is deliberate: GObject ref/unref is not thread-safe on .NET's finalizer thread, so the binding defers the unref onto a GLib-owned thread. `GLib.Timeout.Add` wraps the handler in a managed `TimeoutProxy`, pins it via `GCHandle.Alloc`, and registers a GSource on the **default `GMainContext`** through `g_timeout_add_full(0, …)`.

If nobody is iterating that context (via `g_main_loop_run` or `g_main_context_iteration`), the GSource never dispatches:

- The `TimeoutProxy` stays pinned forever (managed leak — visible in the heap as the 25k×4 explosion above).
- The native `unref` is never invoked (native leak — the dominant mass; each leaked `GstBuffer` retains its underlying memory block, each leaked `GstSample` retains its caps, etc.).

### Why Source did not exhibit this

Source.Host's `RtspServerHost.ExecuteAsync` already spins up a `GLib.MainLoop` on a dedicated thread because `gst-rtsp-server`'s signal dispatch and bus watches require one ([RtspServerHost.cs:140-146]). That loop iterates the default `GMainContext`, so the finalizer-scheduled timeouts drain there as a side effect. Source thus never needed an explicit "finalizer drain" service.

Receiver.Host has no RTSP server. The bus drain inside `RtspIngestPipeline` uses `Bus.TimedPopFiltered` (synchronous polling) directly, which bypasses the main context entirely. There was no other consumer of the default `GMainContext`, so every finalized wrapper added one stuck `Timeout` to the queue.

### Alternatives considered

1. **Replace `Bus.TimedPopFiltered` polling with `Bus.AddSignalWatch` + `MainLoop`.** Rejected for this PR: a larger structural change to ingest pipeline, touches the existing fault-classification path, and not necessary — a dedicated MainLoop thread covers the leak without restructuring the bus loop.

2. **Switch all `Gst.*` wrappers to manual `Dispose` + `GC.SuppressFinalize` (avoid the finalizer path entirely).** Rejected: the finalizer is the last-line defence for any wrapper our code didn't `using`-bind. The leak is the symptom of an absent main loop, not of `Dispose` discipline; chasing every transient wrapper across the media plane scales worse than running one cheap loop thread.

3. **Run the loop inside an existing hosted service (e.g. extend `ReceiverStartupHostedService`).** Rejected: violates single-responsibility for the startup service (which owns config + Gst init + runtime-state seeding). A standalone `IHostedService` makes the lifecycle visible in logs and DI inspection, and matches the future shape if a receiver-side RTSP server (or other GLib-driven component) ever wants to share the loop.

4. **Use `GLib.MainContext.Default().Iteration(may_block=false)` from a periodic `Timer` callback instead of `MainLoop.Run` on a dedicated thread.** Rejected: a timer would consume managed-thread-pool slots, race with itself on overlapping invocations, and depend on timer cadence < finalizer-rate to avoid backlog. A dedicated thread blocked in `Run` is the canonical GLib pattern and identical to what Source already does.

5. **Reuse Source's loop by hosting Receiver and Source in one process.** Rejected: violates CLAUDE.md §"two-process media system" — Source and Receiver are deliberately separate processes for control/media-plane isolation.

## Decision

Add an `IHostedService` (`RizoCast.MediaCore.Receiver.Lifecycle.GLibMainLoopHostedService`) that owns a `GLib.MainLoop` on a dedicated background thread for the entire receiver host lifetime. Register it in `ReceiverServicesExtensions.AddRizoCastReceiver` between `ReceiverStartupHostedService` (which runs `GstRuntime.EnsureInitialized` → `Gst.Application.Init` → boots GLib's runtime so `g_main_loop_new` is safe) and `MediaPlaneBridgeHostedService` (the first service that could plausibly touch media-plane state):

```csharp
builder.Services.AddHostedService<ReceiverStartupHostedService>();   // Gst init
builder.Services.AddHostedService<GLibMainLoopHostedService>();      // NEW — finalizer drain
builder.Services.AddHostedService<MediaPlaneBridgeHostedService>();  // ingest event bridge
```

Hosted services start in DI registration order, so the loop is iterating before any pipeline work begins.

### Start-up race avoidance

`g_main_loop_quit` sets `is_running=FALSE` and wakes the context, but `g_main_loop_run` later sets `is_running=TRUE` when it actually starts iterating. A naïve `_loopThread.Start()` followed immediately by `StopAsync` calling `Quit` can lose the race: `Quit` lands first, sets the (uninitialised) flag false; then `Run` starts, sets it true, and iterates forever. To close this window:

1. The loop thread queues a one-shot `GLib.Idle.Add(SignalStarted)` BEFORE calling `Run()`.
2. `SignalStarted` runs inside the loop's first iteration, signals a `ManualResetEventSlim`, returns `false` (removes the source, IdleProxy self-disposes).
3. `StartAsync` blocks on the event (5 s timeout — generous, normally signals within microseconds) before returning.

So by the time `StartAsync` returns, the loop is definitely inside `g_main_loop_run` with `is_running=TRUE`; any subsequent `Quit` lands deterministically and `Run` unblocks on its next iteration.

### Shutdown

`StopAsync` calls `_loop.Quit()` (sets `is_running=FALSE`, wakes the context via eventfd/pipe) and joins the thread with a 2 s budget. Mirrors `RtspServerHost.StopAsync`'s timeout. On overrun we log + continue — the process is shutting down anyway and a leaked background thread does not block process termination.

### What the loop does NOT do

The Receiver host loop is **only** a finalizer-drain pump. It does not own any signal handlers, watch sources, or per-frame work of its own. Future services (e.g. a receiver-side RTSP-server, a GStreamer DBus bridge) are free to use the default context — their sources will be dispatched by the same loop.

## Consequences

### Positive

- Eliminates the `GLib.Timeout+TimeoutProxy` / `Opaque+FinalizerInfo` accumulation observed in `publish/Receiver.Host.exe_260522_194951.dmp` (25k+ stuck timeouts → 0 after fix). Native heap stops growing at the rate the media plane finalizes wrappers.
- One canonical lifecycle for GLib infrastructure on the receiver side. Future receiver-side GLib consumers (recording sink callbacks, future receiver RTSP server) get a working loop without reimplementing the bootstrap.
- Symmetric with Source — both host processes now have an explicit, named GLib loop thread (`rzc-rtsp-main-loop` on Source, `rzc-receiver-glib-loop` on Receiver) visible in dumps / debuggers.

### Negative

- One additional always-on background thread per receiver process. Negligible — GLib's main context blocks in `epoll`/`WaitForMultipleObjects` between sources; CPU cost is effectively zero when idle.
- A new invariant for future contributors: any new gstreamer-sharp-using host process MUST run a GLib MainLoop. Documented in CLAUDE.md §"Architectural invariants" and in memory entry `glib-opaque-leak-without-main-loop`.

### Verification

Manual: re-run the receiver under the same operator load that produced the 583 MB dump, capture a dump after ~6 min, confirm `dotnet-dump analyze ... -c "dumpheap -stat"` shows `GLib.Timeout+TimeoutProxy` count ≤ tens (transient in-flight finalizer queue) rather than tens of thousands.

Phase 1a memory entry [`feedback_no_automated_tests`](../../../../.claude-personal/...) applies — no automated regression test for this fix.

## Implementation references

- [`src/RizoCast.MediaCore.Receiver/Lifecycle/GLibMainLoopHostedService.cs`](../../src/RizoCast.MediaCore.Receiver/Lifecycle/GLibMainLoopHostedService.cs) — the hosted service.
- [`src/RizoCast.Receiver/ReceiverServicesExtensions.cs`](../../src/RizoCast.Receiver/ReceiverServicesExtensions.cs) — registration site between `ReceiverStartupHostedService` and `MediaPlaneBridgeHostedService`.
- [`src/RizoCast.MediaCore.Source/Rtsp/RtspServerHost.cs:140-146`](../../src/RizoCast.MediaCore.Source/Rtsp/RtspServerHost.cs) — Source-side analogue (loop owned by RtspServerHost instead of a standalone service).
- Memory entry: `glib-opaque-leak-without-main-loop` — captures the dump analysis that drove this ADR.
