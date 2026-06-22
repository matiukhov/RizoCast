# 0050. Re-enable `mfh264enc` on top of subprocess-isolated probe + bundled CUDA-12

- Date: 2026-06-01
- Status: Accepted (Phase 6 gate, 2026-06-02)
- Supersedes: [ADR-0024](0024-exclude-mfh264enc-from-probe-cuda-mft-abi.md) (static exclusion of `mfh264enc` from probe + codec map + launch builder)
- Related: [ADR-0048](0048-subprocess-isolated-codec-probe.md) (subprocess-isolated probe — primary justification); [ADR-0049](0049-bundle-cuda12-redist-reenable-gstnvcodec.md) (bundled ABI-matched CUDA-12 redist); 2026-05-17 master-tracker incident (host crash, dump analysis); [ADR-0014](0014-gstreamer-1-24-lts-pin-rav1e-sw-av1.md) (GStreamer pin); [ADR-0022](0022-gstreamer-sharp-in-repo-fork.md) (gstreamer-sharp fork).

## Context

[ADR-0024](0024-exclude-mfh264enc-from-probe-cuda-mft-abi.md) **statically excluded** `mfh264enc` (Media Foundation H.264) from three places: `GstEncoderProber.CanonicalElements`, `CodecMapBuilder.CanonicalEncoders[VideoH264]` and the `EncoderLaunchBuilder` allowlists. The reason recorded there and confirmed by the dump analysis of the 2026-05-17 host crash (`c0000005` in `ntdll` heap-routines, no managed exception): instantiating `mfh264enc` and transitioning to `PAUSED` calls `MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, MFVideoFormat_H264, …)`; the OS `LoadLibrary`'s **all** registered vendor MFT DLLs — including NVIDIA's `nvEncMFTH264x.dll`, which transitively links the CUDA runtime. The bundled GStreamer (built against CUDA 12, see ADR-0022 build env) against the operator's CUDA 13 on `PATH` → cross-ABI heap corruption with a delayed AV. The same class of failure as 2026-05-14 (`gstnvcodec` excluded).

ADR-0024 was conservative but expensive: `mfh264enc` forever unavailable even on machines with compatible CUDA, with no chance to detect compatibility. Phase 6 (hardware encoding) wants it back, because **MF is the only zero-install hardware-ish H.264 path**: `gstmediafoundation` is built into Win10/11 (no vendor-driver provisioning required, unlike NVENC `gstnvcodec` or Intel `qsvh264enc`), GPU-accelerated when a vendor MFT is present, and quietly falls back to the OS software-MFT otherwise. On a machine without NVENC/QSV it is the only H.264 path faster than pure `x264enc` SW.

Two independent Phase-6 seams make bringing `mfh264enc` back safe:

1. **[ADR-0048](0048-subprocess-isolated-codec-probe.md) — subprocess-isolated probing (PRIMARY justification).** Encoder-availability probing of risky elements (`nv*`/`qsv*`/`mf*`) is performed out-of-process: each hardware-risky element is probed in its own short-lived child process (`Source.Host.exe --probe-codecs --element mfh264enc`). An `MFTEnumEx` crash during MFT enumeration stays **inside the sacrificial child**; the live `Source.Host` observes only the abnormal exit-code and reports the element `Available=false` / `UnavailableReason="probe_crashed"`, and the host survives. It is precisely ADR-0048 that neutralizes the *probe-time* crash class that was the reason for the ADR-0024 exclusion.

2. **[ADR-0049](0049-bundle-cuda12-redist-reenable-gstnvcodec.md) — bundled ABI-matched CUDA-12 redist.** When NVENC is bundled, the operator's CUDA is shadowed by our ABI-matched CUDA-12 copy in `runtime/bin` via PATH-prepend (`GstRuntime.EnsureInitialized`). This reduces the cross-ABI risk for the MF path too: if a NVIDIA MFT is nonetheless enumerated at probe/encode time, its transitive NVRTC `LoadLibrary` (`nvrtc64_120_0.dll`) resolves against the bundled CUDA-12, not the operator's CUDA-13.

The alternatives considered repeat ADR-0024 §alternatives and are closed by the same arguments (excluding all of `gstmediafoundation` breaks `mfvideosrc` camera capture; pre-probe CUDA inspection itself triggers LoadLibrary; SEH recovery in a corrupted process is illusory). What is new here is that ADR-0048/0049 removed the **root** cause of the exclusion, not the symptom, so the static exclusion is no longer justified.

## Decision

**Bring `mfh264enc` back into the encoder probe + codec map + launch builder, undoing the static exclusion of ADR-0024.** `mfh264enc` reappears in:

1. **`CodecProbeInventory.Elements`** (probe inventory, hoisted from `GstEncoderProber` in W6.1 per ADR-0048) — `mfh264enc` is added as a hardware-risky (`mf*`) element, probed **out-of-process** in its own child process per ADR-0048 (not in-process). Its `Available` is dynamic: a clean exit ⇒ the child's result; a crash ⇒ `probe_crashed`; a timeout ⇒ `probe_timeout`. *Implemented by task D2 (addition to the probe inventory).*
2. **`CodecMapBuilder.CanonicalEncoders[VideoH264]`** — `mfh264enc` returns to the H.264 encoder ordering, so the codec-map UI offers it again when the probe reported `Available=true`.
3. **`EncoderLaunchBuilder`** — the MF-specific props are restored: `VideoBitrateUnits["mfh264enc"] = Kbps`, keyframe prop `gop-size`, plus `rc-mode=cbr` and `low-latency` for LL-DASH-compatible CBR. *Implemented by task D3 (launch-builder props).*

**Residual risk is recorded honestly.** ADR-0048 isolates only the *probe-time* crash. When the operator actually runs `mfh264enc` (`runtime/start`), the **encode-time MFT selection** can still pick a vendor MFT with mismatched CUDA — this happens **in-process** in the live `Source.Host`, outside the child isolation. The ADR-0049 bundled CUDA-12 reduces this risk (shadowing) but does not guarantee that a vendor MFT will not be selected. Coverage — the **operator host-smoke gate (W6.3 acceptance)**: both the vendor-MFT GPU path (on a machine with NVENC) AND the OS software-MFT fallback (on a machine without a vendor MFT) are tested. The gate is the only check of the encode-time path; per ADR-0034 lazy-loaded media-plane elements are validated only by running the application, not by the probe.

## Consequences

### What it gives

- **Zero-install hardware-ish H.264 is back in the codec map.** `mfh264enc` is available again; critical for machines without NVENC/QSV, where it is the only path faster than `x264enc` SW and without vendor-driver provisioning (MF is built into Win10/11).
- **Safe to probe.** A worst-case MFT-enumeration crash degrades to `probe_crashed` / `Available=false` in the child process (ADR-0048), the host survives — the class of failure that motivated ADR-0024 is neutralized at the probe level.
- **Compatible CUDA is no longer cut off blindly.** ADR-0024 §Negative noted that operators with compatible CUDA-12 lost `mfh264enc` for nothing; the dynamic probe now gives `Available=true` where MFT enumeration passes cleanly.

### What it costs

- **Encode-time vendor-MFT selection risk (residual).** On an actual run of `mfh264enc` the in-process MFT selection may pick a vendor MFT; the bundled CUDA-12 (ADR-0049) reduces but does not eliminate the cross-ABI risk. Covered by the host-smoke gate (W6.3), not by automation.
- **A larger probe matrix.** One more hardware-risky element = one more child process per full/reprobe pass (per ADR-0048 batching: `mf*` gets its own child), a full GStreamer re-init per spawn.

### Invariants

- **The ADR-0024 invariant is revoked** — "`mfh264enc` is statically excluded from probe/codec-map/launch-builder". **New invariant:** *`mfh264enc` is probed out-of-process like any `mf*`/`nv*`/`qsv*` element (ADR-0048); its availability is dynamic, not statically forced-off.* There is no longer a static allowlist exclusion by element name — refusal is expressed only via `Available=false` from the child-probe, fail-fast on `runtime/start`.
- CLAUDE.md §Fail-fast is preserved: `Available=false` (including `probe_crashed`/`probe_timeout`) guarantees an `EncoderUnavailableException` on `runtime/start`, not a silent substitution. The ADR-0024 message that quoted "mfh264enc excluded per ADR-0024" goes away together with the allowlist exclusion (D3).
- ADR-0010 (trust operator) is preserved: an operator-edited config with `mfh264enc` is still saved without validation; fail-fast is at the pipeline-build boundary, if the probe reported `Available=false`.
- Does not touch the Status of ADR-0048/0049 (both `Proposed`, ratified at the Phase 6 gate together with this ADR).

## References

- [ADR-0024](0024-exclude-mfh264enc-from-probe-cuda-mft-abi.md) — **superseded** by this ADR (static exclusion of `mfh264enc`); Status → `Superseded by ADR-0050`. The body is not touched (append-only).
- [ADR-0048](0048-subprocess-isolated-codec-probe.md) — subprocess-isolated probe; **primary justification** (probe-time crash isolated in the child → re-enable is safe). W6.3 cornerstone.
- [ADR-0049](0049-bundle-cuda12-redist-reenable-gstnvcodec.md) — bundled ABI-matched CUDA-12 redist; reduces the encode-time vendor-MFT cross-ABI risk via PATH-prepend shadowing.
- `src/RizoCast.Source/Capture/CodecProbeInventory.cs` — probe inventory (hoisted from `GstEncoderProber` in W6.1), into which `mfh264enc` returns as an out-of-process `mf*` element (task **D2**).
- `src/RizoCast.Source/Capture/CodecMapBuilder.cs` — `CanonicalEncoders[VideoH264]`, into which `mfh264enc` returns in the H.264 ordering.
- `src/RizoCast.MediaCore.Source/Encoding/EncoderLaunchBuilder.cs` — the MF-specific props are restored (`bitrate=Kbps`, `gop-size`, `rc-mode=cbr`, `low-latency`) (task **D3**); the ADR-0024 exclusion message is removed.
- [hardware-detection.md §Encoder probe](../hardware-detection.md#encoder-probe) + [§Failure modes](../hardware-detection.md#failure-modes) — probe algorithm + the "detection does not crash the host" invariant (now covers native crashes via ADR-0048).
- 2026-05-17 master-tracker incident — dump analysis of the MFT-enumeration crash that this ADR safely brings back on top of the isolation.
- [phase-6.md](../phases/phase-6.md) + [phase-6-plan.md](../phases/phase-6-plan.md) — W6.3 (`mfh264enc` re-enable), D1 (this ADR), D2 (probe inventory), D3 (launch-builder props); host-smoke gate (vendor-MFT GPU path + OS software-MFT fallback).
