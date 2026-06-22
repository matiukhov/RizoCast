# 0048. Subprocess-isolated codec probe (crash-prone elements probed out-of-process)

- Date: 2026-06-01
- Status: Accepted (Phase 6 gate, 2026-06-02)
- Related: [ADR-0024](0024-exclude-mfh264enc-from-probe-cuda-mft-abi.md) (`mfh264enc` excluded — this ADR revisits the *probe-isolation assumption* underlying it, but does **not** supersede it); 2026-05-14 master-tracker incident ("gstnvcodec excluded — CUDA 13 ABI"); [ADR-0014](0014-gstreamer-1-24-lts-pin-rav1e-sw-av1.md) (GStreamer pin); [ADR-0022](0022-gstreamer-sharp-in-repo-fork.md) (gstreamer-sharp fork).

## Context

Encoder-availability detection is today performed **in-process** in `GstEncoderProber` (`src/RizoCast.Source/Capture/GstEncoderProber.cs`): for each encoder element a `<testsrc> ! <encoder> ! fakesink` is built and driven to `PAUSED` (a successful state-change ⇒ `Available=true`), while RTP payloaders and the `startup-fast` refresh are checked with a cheap `gst_element_factory_find` (plugin-presence). The algorithm is described in [hardware-detection.md §Encoder probe](../hardware-detection.md#encoder-probe). Serialization of the probe cycle is already chosen deliberately: first-instance creation of NVENC/MF/D3D11 encoders takes per-process driver contexts that are not re-entrant from parallel `gst_element_factory_make()`.

The problem is that the in-process model protects only against **managed** exceptions. `ProbeAllAsync` catches `Exception` and writes `probe_exception:<Type>` — but this is powerless against a whole class of native failures that **this very probe provokes**:

- **`gstnvcodec`** at its first instantiation eager-LoadLibrary's the CUDA runtime; on an ABI mismatch of the bundled GStreamer (CUDA 12, see ADR-0022 build env) against the CUDA on the operator's `PATH` — native heap corruption + a delayed access violation. This is exactly why `gstnvcodec` has been excluded from the bundle since 2026-05-14.
- **`gstmediafoundation` (`mfh264enc`)** on the transition to `PAUSED` calls `MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, …)`, the OS LoadLibrary's **all** registered MFTs, including the vendor `nvEncMFTH264x.dll` → the same transitive CUDA path. This is the diagnosis of [ADR-0024](0024-exclude-mfh264enc-from-probe-cuda-mft-abi.md) (host crash 2026-05-17, `c0000005` in `ntdll` heap-routines, no managed exception).

Such a crash — `c0000005` / heap corruption — is **not caught** by a managed `try/catch`: it either crashes the process instantly or poisons the native heap and explodes later in an arbitrary place (including on the Finalizer thread with an empty managed stack). [hardware-detection.md §Failure modes](../hardware-detection.md#failure-modes) states the invariant "any exception in detection must not crash the host process" — but the in-process model does **not** hold this invariant for native crashes.

ADR-0024 closed the problem in the only way then available — a **static exclusion** of `mfh264enc` (and earlier `gstnvcodec`) from the probe entirely. This is conservative but expensive: NVENC and MF are forever unavailable, even on machines with compatible CUDA 12, with no chance to detect compatibility. Phase 6 (hardware encoding) wants both encoders back — which means a way is needed to **safely** probe them, not to forbid them.

Alternatives considered:

1. **Leave as-is (static exclusion).** Incompatible with the goals of Phase 6 — NVENC/MF cannot be brought back. Rejected.
2. **Pre-probe inspection of CUDA/MFT on `PATH`, conditional skip.** Already rejected in ADR-0024 §alternative 2 — the inspection of these DLLs may itself trigger LoadLibrary, adding exactly the risk surface we are trying to remove.
3. **SEH / vectored-exception-handler inside the process.** Catching `c0000005` in a managed process is unreliable: the heap is already corrupted, you cannot continue in the same process — recovery is illusory.
4. **Probe in a short-lived child process, one risky element per child.** The crash stays inside the sacrificial process; the host observes only the exit-code/timeout. The only option that gives **true** isolation of the crash from the live `Source.Host`.

## Decision

**Encoder-availability probing of risky elements is performed out-of-process, in a short-lived child process.** A new host CLI mode is introduced:

```
Source.Host.exe --probe-codecs --element <X>
```

The child initializes GStreamer, runs the existing `GstEncoderProber` logic (`<testsrc> ! <X> ! fakesink` to `PAUSED`, or `factory_find` for payloaders) **for a single** element, serializes the `ProbeResult` to stdout, and exits. The parent (`Source.Host`, the hardware-detection phase) spawns this child, waits for the result under a watchdog, and interprets the outcome:

- **Clean exit `0` + a valid serialized `ProbeResult`** → result as-is (`Available` + `Profile` + `UnavailableReason` from the child).
- **Crash (non-zero/abnormal exit-code, e.g. `c0000005`)** → the element is reported `Available=false`, `UnavailableReason="probe_crashed"`.
- **Watchdog timeout** (the child hung, e.g. on driver init) → kill child + `Available=false`, `UnavailableReason="probe_timeout"`.

`probe_timeout` already exists in `ProbeResult` (in-process Bus.Poll timeout, [hardware-detection.md §Failure modes](../hardware-detection.md#failure-modes)) and is reused without changing the semantics of "probe did not fit the budget". Exactly one new `UnavailableReason` is added — **`probe_crashed`** — for the case "the child process died on this element". Existing reasons (`plugin_missing`, `state_change_failed`, `link_failed`, `factory_create_failed`, `probe_exception:*`) keep their meaning; the managed-level ones of them now come from the child's stdout.

**Batching (to amortize the cost of spawning):**

- **Software-only elements** (`x264enc`, `rav1enc`, `opusenc`, `fdkaacenc`/`avenc_aac`/`faac`, all RTP payloaders) carry no native-crash risk → batched into **one** child process, probed serially within it. If this child crashes (which is not expected), all its elements get `probe_crashed` — acceptable, since SW elements by definition should not crash.
- **Each hardware-risky element** (`nv*`, `qsv*`, `mf*`) gets **its own** child. This is the essence of the isolation: one crasher loses only itself, instead of taking down the probe of the neighboring hardware encoders. Serialization between hardware-children is preserved (driver contexts are not re-entrant — the reason from the current `ProbeAllAsync` XML-doc still holds, only now it is serialization of processes rather than of calls in one process).

The `startup-fast` refresh (`RefreshPresenceAsync`, a pure `factory_find` without instantiation) stays **in-process** — it does not build a pipeline and does not trigger driver/MFT LoadLibrary, so it has no crash surface. Out-of-process is needed only for the full/reprobe pass, which actually instantiates encoders.

## Consequences

### What it gives

- **The host survives a crashing probe.** A `c0000005` / heap corruption of any encoder stays inside the sacrificial child process; the live `Source.Host` observes only the exit-code/timeout and calmly reports the element `Available=false`. This closes the class of failures against which an in-process `try/catch` is powerless — exactly the one that caused the 2026-05-14 and 2026-05-17 incidents (ADR-0024).
- **Cornerstone for Phase 6.** This isolation is the foundation that makes **W6.2 (re-enable `gstnvcodec` + portable NVENC + matching CUDA-12 redist)** and **W6.3 (re-enable `mfh264enc`)** shippable: both returned elements are now probed safely, and a worst-case ABI mismatch degrades to `probe_crashed`/`Available=false` instead of crashing the host. Without ADR-0048 these encoders cannot be brought back — their crash-prone probe was precisely the reason for their exclusion.

### What it costs

- **Extra process spawns per detection.** Each child pays a full GStreamer re-init (≈ hundreds of ms) on top of the probe itself. Mitigated by batching: all software-only elements in one child; a separate child only per `nv*`/`qsv*`/`mf*`. On a typical machine this is a handful of child processes per full pass, not "a process per element".
- **New cross-process serialization** of `ProbeResult` (stdout contract child↔parent) and watchdog/kill logic — a surface that the in-process cycle did not have.

### Invariants

- **New invariant:** *codec availability probing of risky elements is performed out-of-process; a probe-crash never reaches the host process.* `--probe-codecs --element <X>` is the only point that instantiates a potentially-crashing encoder; full/reprobe detection must go through child processes for hardware-risky elements.
- The [hardware-detection.md §Failure modes](../hardware-detection.md#failure-modes) invariant "detection does not crash the host" is preserved — it now holds for native crashes too, not only managed exceptions.
- CLAUDE.md §Fail-fast is preserved: `Available=false` still guarantees fail-fast on `runtime/start`; the out-of-process probe changes only *how* `Available` is obtained, not the failure semantics.
- **Does not touch ADR-0024's Status.** ADR-0048 revisits only the *probe-isolation assumption* (now crash-prone elements CAN be probed safely); ADR-0024's decision "exclude `mfh264enc`" remains `Accepted` until a separate ADR-0050 (W6.3) brings `mfh264enc` back on top of this isolation. Probe serialization (driver contexts not re-entrant) is preserved — moved from the call level to the process level.

## References

- `src/RizoCast.Source/Capture/GstEncoderProber.cs` — the in-process probe that is moved into the child (`<testsrc> ! enc ! fakesink` → `PAUSED`; `CanonicalElements`; `RefreshPresenceAsync` stays in-process).
- `src/RizoCast.Source/Capture/ProbeResult.cs` — `UnavailableReason` strings; `probe_crashed` is added, `probe_timeout` reused.
- [hardware-detection.md §Encoder probe](../hardware-detection.md#encoder-probe) + [§Failure modes](../hardware-detection.md#failure-modes) — algorithm + the "detection does not crash the host" invariant.
- [ADR-0024](0024-exclude-mfh264enc-from-probe-cuda-mft-abi.md) — the motivating ADR (probe-time crash class); its Status is NOT changed here (see the future ADR-0050 / W6.3).
- 2026-05-14 / 2026-05-17 master-tracker incidents — dump analysis of the crash class this isolation neutralizes.
- [phase-6.md](../phases/phase-6.md) + [phase-6-plan.md](../phases/phase-6-plan.md) — W6.2 (`gstnvcodec`) / W6.3 (`mfh264enc`) re-enable, for which ADR-0048 is the cornerstone.
