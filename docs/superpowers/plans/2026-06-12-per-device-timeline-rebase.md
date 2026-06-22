# Per-Device Timeline Rebase Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Eliminate the RTSP/preview startup latency that grows with producer uptime by rebasing each device pipeline's incoming producer-domain PTS to its own timeline using ONE shared offset across all of that device's lanes — preserving A/V and video-video sync while making the composed timeline start near zero.

**Architecture:** Producers stay on the shared clock + shared base-time (ADR-0059) so cross-source PTS are mutually comparable. A new per-device-pipeline `DeviceRebaseState` captures the first buffer's PTS seen on ANY of that device's lanes and subtracts it from every buffer pushed into that device's `appsrc`s. The subtraction happens inside `RawFanout`'s per-consumer push (the buffers are already cloned per consumer for the zero-copy broadcast), so no launch-string change and no new GStreamer elements. A single shared offset per device means relative timing (A/V, video-video) is preserved exactly; only the absolute origin shifts to ~0, so the device pipeline's sink no longer holds "future-stamped" buffers for the producer-uptime span.

**Tech Stack:** .NET 10, gstreamer-sharp (in-repo fork), GStreamer 1.29, xUnit black-box integration tests (no unit tests — project policy, CLAUDE.md §Tests).

---

## Background / why this exists

ADR-0059 fixed A/V skew by putting all producers on one clock + one frozen base-time. Side effect: producer running-time = `clock − sharedBase` GROWS with uptime. A device pipeline (RTSP media inside gst-rtsp-server, or the preview pipeline) gets its OWN base-time at connect; its sink synchronises to the clock and HOLDS buffers whose PTS are in the "future" relative to its running-time. Because `RawFanout` carries producer PTS verbatim (`do-timestamp=false` on every cell/mic appsrc), the hold time = `device_play − sharedBase` ≈ producer uptime at connect. Observed ~3 s; grows further on reconnect to long-lived producers. The §parallel-open mitigation (already shipped) only cut the open-span component (~1 s). This plan removes the rest.

This is the "full fix" ADR-0059 §parallel-open defers to. It mirrors the Receiver-side rebase pattern (`_rebaseOffsetNs`, ADR-0033) but applied at the Source device-pipeline ingress.

**Key invariant to preserve:** ONE offset per device, shared across ALL its lanes (video cells + audio tracks). Different lanes MUST NOT compute independent offsets (that would reintroduce A/V skew). Different DEVICES on the same source get DIFFERENT offsets (independent pipelines) — which is why the offset cannot live in the shared `RawFanout` and must be per-consumer-registration.

---

## File Structure

- **Create** `src/RizoCast.MediaCore.Source/Pipeline/DeviceRebaseState.cs` — the per-device-pipeline shared offset holder + `Apply(Gst.Buffer)` PTS/DTS rewrite. One instance per `DeviceMediaBinding` (and therefore per device RTSP media / per preview pipeline).
- **Modify** `src/RizoCast.MediaCore.Source/Pipeline/RawFanout.cs` — consumer registry becomes `(AppSrc, DeviceRebaseState?)` pairs; push loop clones per consumer (already does for N>1) and applies that consumer's rebase to the clone before `PushBuffer`.
- **Modify** `src/RizoCast.MediaCore.Source/Pipeline/DeviceMediaBinding.cs` — own a `DeviceRebaseState`, pass it to every `RegisterConsumer` call.
- **Modify docs** — new ADR-0060 (rebase) + ADR-0043/0059 cross-refs + CLAUDE.md invariant.

No changes to `DeviceLaunchBuilder` (no launch-string/element changes) and no changes to `DevicePreviewHost` (it reuses `DeviceMediaBinding.WireAndAcquire`, so it inherits the rebase for free).

---

## Task 1: `DeviceRebaseState` — per-device shared offset + buffer PTS rewrite

**Files:**
- Create: `src/RizoCast.MediaCore.Source/Pipeline/DeviceRebaseState.cs`

- [ ] **Step 1: Create the file**

```csharp
using System.Threading;
using GstBuffer = Gst.Buffer;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// Per-device-pipeline timeline rebase (ADR-0060). ONE instance is created by each
/// <see cref="DeviceMediaBinding"/> (one per device RTSP media / preview pipeline) and shared across ALL
/// that device's lanes — every cell <c>appsrc</c> and every mic <c>appsrc</c> is registered on its
/// source's <see cref="RawFanout"/> WITH this same instance. The FIRST buffer pushed to ANY lane latches
/// the offset; every buffer (all lanes) then has <c>offset</c> subtracted from its PTS/DTS.
///
/// <para>
/// <b>Why one shared offset across lanes (load-bearing).</b> Producers run on a shared clock + frozen
/// base-time (ADR-0059), so their running-time PTS grow with uptime. A device pipeline gets its own
/// base-time at connect and its sink holds buffers stamped in the "future" relative to its running-time —
/// the latency-grows-with-uptime bug. Subtracting a SINGLE per-device offset shifts the whole device
/// timeline to start near 0 (sink stops holding) while leaving the RELATIVE spacing between lanes
/// untouched: video-vs-audio and cell-vs-cell stay sample-accurate because every lane subtracts the same
/// number. A per-LANE offset would reintroduce A/V skew — DO NOT split this per appsrc.
/// </para>
///
/// <para>
/// <b>Why per device, not per source.</b> One source can feed several devices (source reuse, ADR-0043
/// §Decision 1). Each device pipeline starts at a different wall time and needs its OWN offset, so the
/// offset cannot live on the shared <see cref="RawFanout"/> — it is attached at consumer-registration time
/// and applied per-consumer in the fan-out push.
/// </para>
///
/// <para>
/// <b>Mechanics.</b> Mirrors the Receiver ingress rebase (<c>_rebaseOffsetNs</c>, ADR-0033): subtract the
/// first PTS so the downstream timeline starts at 0. Negative results (a lane whose first buffer predates
/// the latching lane's) clamp to 0 — at most one buffer per lane, harmless. Untimed buffers
/// (<c>PTS == GST_CLOCK_TIME_NONE</c>) pass through untouched. The hot path is lock-free after the offset
/// latches (volatile read); the lock is contended only by the first buffer of each lane at startup.
/// </para>
/// </summary>
internal sealed class DeviceRebaseState
{
    /// <summary>Latched offset in ns; <see cref="Unset"/> until the first timed buffer on any lane latches it.</summary>
    private long _offsetNs = Unset;
    private readonly object _lock = new();

    private const long Unset = -1L;

    /// <summary>GStreamer's <c>GST_CLOCK_TIME_NONE</c> sentinel — an unset PTS/DTS; such buffers are passed through unmodified.</summary>
    private const ulong ClockTimeNone = ulong.MaxValue;

    /// <summary>
    /// Rebase <paramref name="buffer"/> in place: latch the offset from the first timed buffer (across all
    /// lanes), then subtract it from PTS and DTS. The caller owns <paramref name="buffer"/> (a per-consumer
    /// CopyRegion clone in <see cref="RawFanout"/>), so mutating its timestamp fields is safe — the clone is
    /// writable (refcount 1) and shares only the frame MEMORY, never the buffer struct (ADR-0043 zero-frame-copy).
    /// </summary>
    public void Apply(GstBuffer buffer)
    {
        var pts = buffer.Pts;
        if (pts == ClockTimeNone)
        {
            return; // Untimed buffer — nothing to rebase (raw capture buffers are timed, but be defensive).
        }

        // Lock-free fast path once latched; the lock fires only for the first buffer of each lane at startup.
        var offset = Volatile.Read(ref _offsetNs);
        if (offset == Unset)
        {
            lock (_lock)
            {
                if (_offsetNs == Unset)
                {
                    _offsetNs = (long)pts; // First timed buffer on ANY lane wins; all lanes share it.
                }
                offset = _offsetNs;
            }
        }

        var rebasedPts = (long)pts - offset;
        buffer.Pts = rebasedPts >= 0 ? (ulong)rebasedPts : 0UL; // clamp: at most one early buffer per lane

        var dts = buffer.Dts;
        if (dts != ClockTimeNone)
        {
            var rebasedDts = (long)dts - offset;
            buffer.Dts = rebasedDts >= 0 ? (ulong)rebasedDts : 0UL;
        }
    }
}
```

- [ ] **Step 2: Build**

Run: `dotnet build src/RizoCast.MediaCore.Source/RizoCast.MediaCore.Source.csproj -c Debug --nologo -v q`
Expected: `Build succeeded. 0 Warning(s) 0 Error(s)`

- [ ] **Step 3: Commit**

```bash
git add src/RizoCast.MediaCore.Source/Pipeline/DeviceRebaseState.cs
git commit -m "feat(phase-10): DeviceRebaseState — per-device timeline rebase holder (ADR-0060)"
```

---

## Task 2: `RawFanout` — apply per-consumer rebase in the broadcast push

**Files:**
- Modify: `src/RizoCast.MediaCore.Source/Pipeline/RawFanout.cs`

**Context for the implementer.** `RawFanout` terminates one producer's raw chain in an `appsink` and broadcasts each pulled `Gst.Buffer` to N registered consumer `appsrc`s (the device-composition cells/mics). Today consumers are stored as `volatile AppSrc[] _consumers` and the push loop pushes the original buffer to consumer 0 and `CopyRegion` clones to consumers 1..N-1. We change the registry to carry an optional `DeviceRebaseState` per consumer and clone for EVERY consumer (so each gets an independently-rebased, writable buffer — the original appsink buffer is not writable, so it cannot be rebased in place).

- [ ] **Step 1: Replace the consumer registry type**

Find (near the top of the class, the `_consumers` field + its XML doc):

```csharp
    private volatile AppSrc[] _consumers = System.Array.Empty<AppSrc>();
    private readonly object _consumersLock = new();
```

Replace with:

```csharp
    /// <summary>One registered consumer: the device-composition <see cref="AppSrc"/> plus the optional
    /// per-device <see cref="DeviceRebaseState"/> (ADR-0060) applied to its buffers before push. Null rebase
    /// = push verbatim (no current caller, but kept optional so a non-device consumer could register raw).</summary>
    private readonly record struct Consumer(AppSrc AppSrc, DeviceRebaseState? Rebase);

    private volatile Consumer[] _consumers = System.Array.Empty<Consumer>();
    private readonly object _consumersLock = new();
```

- [ ] **Step 2: Update `RegisterConsumer` to accept the rebase state**

Find the `RegisterConsumer` method signature and body. Replace the whole method with:

```csharp
    /// <summary>
    /// Register a per-device composition <see cref="AppSrc"/> as a consumer of this source's raw frames
    /// (W10.3), with the optional per-device <see cref="DeviceRebaseState"/> (ADR-0060) that rebases its
    /// buffers' PTS/DTS before push. Idempotent: the same appsrc is not added twice. If the fan-out has
    /// already faulted, the new consumer is immediately EOS'd so it observes the same cascade rather than
    /// hanging waiting for frames that will never come.
    /// </summary>
    public void RegisterConsumer(AppSrc appsrc, DeviceRebaseState? rebase = null)
    {
        ArgumentNullException.ThrowIfNull(appsrc);
        // Fault-check MUST be inside _consumersLock: SignalFault snapshots the consumer list under the
        // same lock, so checking _faulted here makes register-vs-fault mutually exclusive. Checking it
        // outside the lock is a TOCTOU race — SignalFault could snapshot (without this appsrc) between
        // an out-of-lock check and the Add, leaving a consumer that never receives frames NOR EOS.
        lock (_consumersLock)
        {
            if (Volatile.Read(ref _faulted) != 0)
            {
                // Already cascaded — a late joiner must see EOS, not block. Best-effort (teardown races).
                try { appsrc.EndOfStream(); } catch { /* consumer may already be tearing down */ }
                return;
            }
            if (IndexOfConsumer(_consumers, appsrc) < 0)
            {
                // Copy-on-write append: publish a fresh array so the lock-free reader in NewSample
                // never sees a partially-built list.
                var next = new Consumer[_consumers.Length + 1];
                System.Array.Copy(_consumers, next, _consumers.Length);
                next[^1] = new Consumer(appsrc, rebase);
                _consumers = next;
            }
        }
    }

    /// <summary>Index of the consumer whose <see cref="Consumer.AppSrc"/> is <paramref name="appsrc"/>, or -1.</summary>
    private static int IndexOfConsumer(Consumer[] consumers, AppSrc appsrc)
    {
        for (var i = 0; i < consumers.Length; i++)
        {
            if (ReferenceEquals(consumers[i].AppSrc, appsrc))
            {
                return i;
            }
        }
        return -1;
    }
```

- [ ] **Step 3: Update `UnregisterConsumer` to match by `AppSrc`**

Find the `UnregisterConsumer` method. Replace its body's `System.Array.IndexOf(_consumers, appsrc)` lookup and the copy-on-write remove with the `Consumer`-array form:

```csharp
    /// <summary>Unregister a previously-registered consumer (its device pipeline is recycling/closing). No-op if absent.</summary>
    public void UnregisterConsumer(AppSrc appsrc)
    {
        ArgumentNullException.ThrowIfNull(appsrc);
        lock (_consumersLock)
        {
            var idx = IndexOfConsumer(_consumers, appsrc);
            if (idx < 0)
            {
                return;
            }
            if (_consumers.Length == 1)
            {
                _consumers = System.Array.Empty<Consumer>();
                return;
            }
            // Copy-on-write remove: publish a fresh array minus the entry at idx.
            var next = new Consumer[_consumers.Length - 1];
            System.Array.Copy(_consumers, 0, next, 0, idx);
            System.Array.Copy(_consumers, idx + 1, next, idx, _consumers.Length - idx - 1);
            _consumers = next;
        }
    }
```

- [ ] **Step 4: Update the `NewSample` push loop — clone + rebase per consumer**

Find the broadcast section of `NewSample` (the block that builds `copies` and the `for (var i = 0; i < snapshot.Length; i++)` push loop). Replace from `var snapshot = _consumers;` through the end of the push loop (just before `return FlowReturn.Ok;`) with:

```csharp
            // Lock-free copy-on-write read: one volatile load, no per-frame allocation. The published
            // array is immutable (register/unregister swap a fresh array under the lock), so a slow
            // consumer's PushBuffer below never blocks a concurrent register/unregister (charter risk).
            var snapshot = _consumers;
            if (snapshot.Length == 0)
            {
                // No consumers — pull + dispose only (no accumulation, no leak); the dropping
                // appsink keeps the producer flowing. `using` disposes the wrapper on return.
                return FlowReturn.Ok;
            }

            // Broadcast. EVERY consumer gets its OWN CopyRegion clone — NOT the original `buf`: each clone
            // carries a per-DEVICE rebased PTS (ADR-0060), and the original appsink buffer is not writable
            // (held by the sample). CopyRegion(ALL) is SHALLOW — the clone shares the refcounted GstMemory,
            // so no frame bytes are copied (zero-frame-copy holds, ADR-0043 §Consequences); only the small
            // buffer struct (incl. the PTS field we rewrite) is cloned. ONE wrapper may be pushed into ONE
            // appsrc only (gst_app_src_push_buffer is transfer-full) — pushing the SAME wrapper into N
            // appsrcs underflows the refcount (W10.9 I3 host-smoke segfault), which is why each consumer
            // gets its own clone here.
            for (var i = 0; i < snapshot.Length; i++)
            {
                var consumer = snapshot[i];
                // CopyRegion(FLAGS|TIMESTAMPS|META|MEMORY, 0, -1) == gst_buffer_copy (GST_BUFFER_COPY_ALL).
                var clone = buf.CopyRegion(
                    BufferCopyFlags.Flags | BufferCopyFlags.Timestamps | BufferCopyFlags.Meta | BufferCopyFlags.Memory,
                    0, unchecked((ulong)-1L));
                // Rebase the clone's PTS/DTS to this consumer's device timeline (ADR-0060). Per-consumer
                // because one source can feed several devices, each with its own offset.
                consumer.Rebase?.Apply(clone);
                FlowReturn flow;
                try
                {
                    flow = consumer.AppSrc.PushBuffer(clone);
                }
                finally
                {
                    // Release the clone's wrapper promptly (deterministic, not finalizer-drain) — same
                    // lifecycle the original `buf` gets from its `using`. PushBuffer is transfer-full, so
                    // this disposes only the managed wrapper after native ownership transferred.
                    clone.Dispose();
                }
                // Flushing/Eos are normal while a single consumer's device pipeline tears down — they
                // must NOT abort the broadcast to the other consumers, so they are swallowed per-push.
                if (flow is not (FlowReturn.Ok or FlowReturn.Flushing or FlowReturn.Eos))
                {
                    _logger.LogDebug(
                        "compose-fanout consumer push returned {Flow} · source={Source} — consumer will fault on its own bus",
                        flow, _sourceId);
                }
            }

            return FlowReturn.Ok;
```

Note: this removes the prior `var copies = ...` pre-allocation and the `i == 0 ? buf : copies[i-1]` branch — `buf` is now only the clone SOURCE and is disposed by its existing `using var buf` at the end. Verify there is no remaining reference to `copies` after this edit.

- [ ] **Step 5: Update the `_consumers` reset in `Dispose` (type change)**

Find in `Dispose`:

```csharp
            _consumers = System.Array.Empty<AppSrc>();
```

Replace with:

```csharp
            _consumers = System.Array.Empty<Consumer>();
```

- [ ] **Step 6: Update `SignalFault` snapshot type (if it names `AppSrc[]`)**

Find in `SignalFault`:

```csharp
        AppSrc[] snapshot;
        lock (_consumersLock)
        {
            snapshot = _consumers;
        }
        foreach (var consumer in snapshot)
        {
            // Best-effort: a consumer may already be tearing down (its own EndOfStream/Null races us).
            try { consumer.EndOfStream(); } catch { /* dependent pipeline already closing */ }
        }
```

Replace with:

```csharp
        Consumer[] snapshot;
        lock (_consumersLock)
        {
            snapshot = _consumers;
        }
        foreach (var consumer in snapshot)
        {
            // Best-effort: a consumer may already be tearing down (its own EndOfStream/Null races us).
            try { consumer.AppSrc.EndOfStream(); } catch { /* dependent pipeline already closing */ }
        }
```

- [ ] **Step 7: Update the class XML-doc zero-copy paragraph**

Find the `<b>Zero-FRAME-copy broadcast ...</b>` paragraph in the class summary that says "the first consumer receives the pulled `Gst.Buffer` itself, every further consumer receives a `gst_buffer_copy` CLONE." Replace that sentence with:

```
/// <see cref="NewSample"/> pulls ONE sample; EVERY consumer receives its OWN shallow <c>gst_buffer_copy</c>
/// CLONE (no consumer gets the original — each clone carries a per-device rebased PTS, ADR-0060, and the
/// pulled appsink buffer is not writable). The clone is SHALLOW — it shares the same refcounted
/// <c>GstMemory</c>, so no frame bytes are ever copied; only a small buffer struct is cloned per consumer.
```

- [ ] **Step 8: Build**

Run: `dotnet build src/RizoCast.MediaCore.Source/RizoCast.MediaCore.Source.csproj -c Debug --nologo -v q`
Expected: `Build succeeded. 0 Warning(s) 0 Error(s)`

- [ ] **Step 9: Commit**

```bash
git add src/RizoCast.MediaCore.Source/Pipeline/RawFanout.cs
git commit -m "feat(phase-10): RawFanout applies per-consumer device rebase in broadcast push (ADR-0060)"
```

---

## Task 3: `DeviceMediaBinding` — own one rebase state, wire it to every appsrc

**Files:**
- Modify: `src/RizoCast.MediaCore.Source/Pipeline/DeviceMediaBinding.cs`

- [ ] **Step 1: Add the field**

Find the field region (after `_levelTap` / before `_released`, near line 99). Add:

```csharp
    /// <summary>The ONE per-device timeline rebase (ADR-0060) shared by ALL this device's cell/mic appsrcs —
    /// the first buffer on any lane latches the offset; every lane subtracts it so the device timeline starts
    /// near 0 (low latency) while relative A/V + video-video spacing is preserved. Created per binding, so the
    /// RTSP media and the preview pipeline (separate bindings) each get their own offset.</summary>
    private readonly DeviceRebaseState _rebaseState = new();
```

- [ ] **Step 2: Pass it to every `RegisterConsumer` call**

Find in `RegisterAppsrc`:

```csharp
        fanout.RegisterConsumer(appsrc);
```

Replace with:

```csharp
        // Register WITH this device's shared rebase state (ADR-0060): every cell/mic appsrc of the device
        // shares the SAME instance, so the whole device timeline rebases by one offset and stays in sync.
        fanout.RegisterConsumer(appsrc, _rebaseState);
```

- [ ] **Step 3: Build**

Run: `dotnet build src/Source.Host/Source.Host.csproj -c Debug --nologo -v q`
Expected: `Build succeeded. 0 Warning(s) 0 Error(s)`

- [ ] **Step 4: Run the default integration suite (regression — must stay green)**

Run: `powershell -File tests/run-source-tests.ps1 -Suite default`
Expected: `Total tests: 7  Passed: 7`. The RTSP-wire cases (`Smoke_*`, `Routing_*`, `BurstCapture_*`, `AudioOnly_*`) exercise the full fan-out → device composition path, so a broken rebase (e.g. negative PTS, dropped buffers, A/V skew in the FFT/burst checks) surfaces here. If `Routing_*` (FFT peaks) or `BurstCapture_*` fails, the rebase is corrupting the audio timeline — inspect `%TEMP%\rizocast-it\<runId>\<test>\host-stdout.log`.

- [ ] **Step 5: Commit**

```bash
git add src/RizoCast.MediaCore.Source/Pipeline/DeviceMediaBinding.cs
git commit -m "feat(phase-10): wire per-device rebase state into device appsrc registration (ADR-0060)"
```

---

## Task 4: Documentation — ADR-0060 + cross-references

**Files:**
- Create: `docs/adr/0060-per-device-timeline-rebase.md`
- Modify: `docs/adr/README.md`
- Modify: `docs/adr/0059-shared-clock-base-time-across-producers.md` (status note that the full fix landed)
- Modify: `CLAUDE.md` (capture-pipeline invariant)

- [ ] **Step 1: Write the ADR**

Create `docs/adr/0060-per-device-timeline-rebase.md`:

```markdown
# 0060. Per-device timeline rebase at fan-out ingress (low-latency consume)

- Date: 2026-06-12
- Status: Proposed (Phase 10 rework) — host-smoke pending operator validation. Amends [ADR-0043](0043-inprocess-raw-fanout-composition.md) (fan-out now rewrites PTS per-consumer) and [ADR-0059](0059-shared-clock-base-time-across-producers.md) (the full latency fix that §parallel-open referred to).

## Context

ADR-0059 put all producers on one clock + one frozen base-time → producer running-time `= clock − sharedBase` GROWS with uptime. A device pipeline (RTSP media in gst-rtsp-server / preview) gets its OWN base-time at connect; its sink synchronises to the clock and holds buffers stamped "in the future" by `device_play − sharedBase` ≈ producer uptime. `RawFanout` carries PTS verbatim (`do-timestamp=false`), so latency grows with producer uptime (observed ~3 s, more on reconnect to long-lived producers). §parallel-open (ADR-0059) removed only the open-span (~1 s).

## Decision

1. **Per-device-pipeline rebase at the fan-out ingress.** A new `DeviceRebaseState` (one per `DeviceMediaBinding` = one per device RTSP media / preview pipeline) latches the PTS of the first buffer seen on ANY of the device's lanes and subtracts it from the PTS/DTS of every buffer on all lanes. The device timeline starts near 0 → the sink stops holding → latency = processing-only, independent of uptime.

2. **One shared offset per device (load-bearing).** All cell/mic appsrcs of the device register on their `RawFanout`s with the SAME `DeviceRebaseState`. A single offset preserves RELATIVE timing (A/V, video-video) verbatim — every lane subtracts the same number; only the absolute origin shifts. A per-lane offset would reintroduce A/V skew — forbidden.

3. **Applied in the `RawFanout` push, per-consumer.** One source can feed several devices (reuse, ADR-0043 §Decision 1) with DIFFERENT offsets, so the offset cannot live on the shared fan-out — it is attached at consumer-registration. The push loop clones the buffer per-consumer (shallow `CopyRegion`, shared `GstMemory` → zero-frame-copy holds) and rewrites the clone's PTS/DTS before `PushBuffer`. EVERY consumer gets its own clone (the original appsink buffer is not writable).

4. **Mechanics — like the Receiver ingress rebase (ADR-0033).** Subtract the first PTS → the downstream timeline starts at 0. A negative result (a lane whose first buffer predates the latching lane's) clamps to 0 — at most one buffer per lane, harmless. Untimed buffers (`GST_CLOCK_TIME_NONE`) pass through unchanged. The hot path is lock-free after the latch (volatile read).

## Consequences

- **What it buys.** Latency at the RTSP client/preview = processing-only (constant, does not grow with uptime). A/V and video-video sync preserved (ADR-0059 inter-source alignment + the single offset). Recording/LL-DASH on the Receiver inherit it. Preview gets the rebase for free (uses the same `DeviceMediaBinding`).
- **What it costs.** Every consumer now gets a CopyRegion clone (previously the first consumer got the original) — +1 shallow clone per frame per source, frame bytes are not copied. The per-buffer PTS rewrite (2 fields) on the hot path is negligible.
- **Invariant (new).** ONE `DeviceRebaseState` per device, shared across all lanes; different devices — different offsets. Any new device lane (new appsrc) MUST register with the device-shared rebase, otherwise its lane drifts apart. ADR-0043 §Decision 1 (fan-out) is amended: the fan-out now rewrites the clone's PTS per-consumer (verbatim PTS is no longer absolute — relative-preserving rebase).
- **Burst/overlay/blur/voice-anon.** All live INSIDE the device pipeline AFTER the appsrc, operate on the already-rebased PTS; burst keys off the buffer PTS and timeoverlay (time-mode=buffer-time) does too — shifted equally, so the match is preserved.
- **Known minor.** The offset latches on the first buffer after registration (around device preroll), not exactly at PLAYING — the residual latency is bounded by preroll (~tens of ms) vs the seconds removed. Sufficient (like ADR-0033 on the Receiver).
- **Tests.** No unit tests (project policy). Regression — the default IT suite (RTSP-wire + FFT routing + burst). Latency/A/V — host-smoke: VLC directly to the device mount, measure glass-to-glass and the A/V clap delta; keep producers alive (a second device) and reconnect — latency must NOT grow.
- **Docs sync (same PR).** CLAUDE.md §Architectural invariants; ADR-0043/0059 cross-ref; `docs/adr/README.md`. Config/API do not change.
```

- [ ] **Step 2: Add the index row**

In `docs/adr/README.md`, after the `| 0059 | ... |` row, add:

```
| 0060 | Per-device timeline rebase at fan-out ingress (`DeviceRebaseState`: latch the PTS of the device's first buffer, subtract from all lanes → device timeline starts ~0, sink stops holding "future" buffers; fixes the latency-grows-with-uptime from the ADR-0059 frozen anchor; one offset per device preserves A/V/video-video sync; per-consumer rewrite in the `RawFanout` push) | Proposed (Phase 10 rework; host-smoke pending) |
```

- [ ] **Step 3: Note the full-fix landing in ADR-0059**

In `docs/adr/0059-shared-clock-base-time-across-producers.md`, in the `### §parallel-open` intro paragraph, find the sentence stating that the full solution is the per-device rebase of the producer timeline into the consumer timeline (a separate pass, amends ADR-0043) and append: ` Implemented in [ADR-0060](0060-per-device-timeline-rebase.md).`

- [ ] **Step 4: Update the CLAUDE.md capture-pipeline invariant**

In `CLAUDE.md`, in the `**Source capture pipeline — multi-source pool...**` invariant bullet, find the `**In-process raw fan-out ([ADR-0043]...)**` sentence describing verbatim PTS, and append after it:

```
 **Per-device rebase ([ADR-0060](docs/adr/0060-per-device-timeline-rebase.md)):** the fan-out rewrites the clone's PTS/DTS per-consumer on push via `DeviceRebaseState` (one per device, shared across all lanes) — latch the first buffer, subtract from all lanes → the device timeline starts ~0 (the sink stops holding "future" buffers, latency does not grow with producer uptime), A/V/video-video sync preserved by the single offset.
```

- [ ] **Step 5: Commit**

```bash
git add docs/adr/0060-per-device-timeline-rebase.md docs/adr/README.md docs/adr/0059-shared-clock-base-time-across-producers.md CLAUDE.md
git commit -m "docs(phase-10): ADR-0060 per-device timeline rebase + ADR-0043/0059 + CLAUDE.md invariant"
```

---

## Task 5: Validation — regression suite + operator host-smoke

**Files:** none (validation only).

- [ ] **Step 1: Full default suite, run 3× for stability**

Run (PowerShell):
```powershell
1..3 | ForEach-Object { $r = powershell -File tests/run-source-tests.ps1 -Suite default 2>&1; "RUN $_ -> " + (($r | Select-String "Total tests:|Passed:|Failed:") -join " | ") }
```
Expected: each run `Total tests: 7 | Passed: 7`. (The parallel-open build-lock work made these stable; the rebase must not regress them.)

- [ ] **Step 2: Operator host-smoke (REQUIRED — this is the gate; no unit tests can prove latency/sync)**

Hand to the operator with these checks (record results in the PR / master-tracker, not a code change):
1. Build Source, configure 2 cameras + stereo audio (the original repro), connect VLC directly to the device mount.
2. **A/V sync:** clap with hands in frame (NOT burst-vs-overlay — see memory `burst-injector-audiomixer-200ms-av-lag`). Expect skew within capture latency (tens of ms), no ~2 s offset.
3. **Latency (the fix):** measure glass-to-glass. Expect ~processing-only (≈1 s class), NOT 3 s.
4. **Uptime invariance (the core claim):** keep producers alive (open a second device, or reconnect within the 15 s grace), then connect a NEW client after the producers have run ≥30 s. Latency MUST be the same low value — it must NOT have grown with producer uptime. This is what distinguishes the rebase from the §parallel-open partial mitigation.
5. **Preview:** open the device preview; confirm video + audio levels track without the prior lag.

- [ ] **Step 3: On operator sign-off, flip ADR statuses**

When the operator ratifies (Phase 10 gate or interim), change ADR-0060 (and ADR-0059) `Status:` from `Proposed` to `Accepted` in the ADR file and `docs/adr/README.md`. Commit:
```bash
git add docs/adr/0060-per-device-timeline-rebase.md docs/adr/0059-shared-clock-base-time-across-producers.md docs/adr/README.md
git commit -m "docs(phase-10): ADR-0060/0059 Accepted — per-device rebase operator-ratified"
```

---

## Self-review notes (author)

- **Spec coverage:** offset holder (Task 1), apply at fan-out per-consumer (Task 2), one-per-device wiring incl. preview via shared binding (Task 3), docs (Task 4), validation incl. the uptime-invariance check that defines success (Task 5). Covered.
- **Type consistency:** `DeviceRebaseState.Apply(Gst.Buffer)`; `RawFanout.RegisterConsumer(AppSrc, DeviceRebaseState?)`; `Consumer(AppSrc, DeviceRebaseState?)` record struct; `IndexOfConsumer(Consumer[], AppSrc)`. Names match across tasks.
- **No unit tests:** deliberate — project policy (CLAUDE.md §Tests); verification is the black-box IT suite + operator host-smoke. The plan's "test" steps are the IT suite regression + the host-smoke gate, not unit TDD.
- **Risk note for the executor:** Task 2 is the hot path with the W10.9 I3 REFCOUNT history — keep the "one wrapper → one appsrc, dispose after push" discipline exactly; do not reintroduce pushing a shared wrapper to multiple appsrcs.
```
