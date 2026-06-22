# 0049. Re-enable `gstnvcodec` via a bundled ABI-matched CUDA-12 redistributable in `runtime/bin`

- Date: 2026-06-01
- Status: Accepted (Phase 6 gate, 2026-06-02)
- Supersedes (in part): the inline exclusion of `gstnvcodec` in `build/publish-source.ps1` (gstnvcodec-exclusion block, datestamp 2026-05-17). The curated-whitelist + per-file copy fail-fast from [ADR-0013](0013-portable-distribution-windows-x64.md) and [ADR-0034](0034-remove-post-publish-gst-inspect-self-check.md) remain in force; this document supersedes no *other* ADR.

## Context

The portable Win x64 bundle ([ADR-0013](0013-portable-distribution-windows-x64.md)) is built from a curated whitelist of DLLs sitting next to `Source.Host.exe` in `runtime/`, and picked up via `GstRuntime.EnsureInitialized` (probe the sibling `runtime\bin\gstreamer-1.0-0.dll` → **prepend PATH** + `GST_PLUGIN_PATH_1_0` + blank `GST_PLUGIN_SYSTEM_PATH_1_0`). The main goal — the bundle does not depend on what the operator has installed on the machine.

`gstnvcodec.dll` (NVENC: `nvh264enc` / `nvav1enc`, plus `nvjpegenc`) has been **deliberately excluded** from the whitelist since 2026-05-17 (inline comment in `build/publish-source.ps1`, gstnvcodec-exclusion block). The reason recorded there: at registration / first instantiation the plugin `LoadLibrary`'s the CUDA dependencies from the **operator's** CUDA install; the bundled GStreamer (MSVC, see [ADR-0014](0014-gstreamer-1-24-lts-pin-rav1e-sw-av1.md) pin) is built against CUDA ≤ 12.x; if the operator has CUDA 13.x on `PATH` (the NVRTC ABI changed), cross-ABI calls produce **deterministic heap corruption** — an AV in `ntdll!RtlpHpFree…` ~100 ms after rtsp-server-bound (the same ntdll offset as the mixed-runtime d3d12 bug fixed the same day). This is the same class of failure that motivated [ADR-0024](0024-exclude-mfh264enc-from-probe-cuda-mft-abi.md) (`mfh264enc` excluded — the transitive CUDA-MFT path). Since the active preset was software (`rav1enc` + `opusenc`), losing NVENC "cost nothing", and the exclusion was cheap.

Phase 6 (hardware encoding) changes the calculus: software AV1 (`rav1enc`) is sub-realtime on a consumer CPU (~21 fps on 480p 8-core, encoder stalls correlate with audio gaps — see master-tracker §AV1 encoder bottleneck), so bringing back hardware NVENC is a direct goal of the phase. Two independent seams make this possible:

1. **Safe to *probe*.** [ADR-0048](0048-subprocess-isolated-codec-probe.md) moves the probing of crash-prone elements (`nv*`/`qsv*`/`mf*`) into a short-lived child process: a worst-case ABI mismatch degrades to `probe_crashed` / `Available=false` rather than crashing the host. This removes the *detection* risk but does **not** make the encoder usable at runtime — the child may crash, and `nvh264enc` would stay `Available=false`.
2. **Safe to *use*.** The root cause from 2026-05-17 remains: the dynamic name-based `LoadLibrary` resolves against `PATH`, and the operator's mismatched CUDA wins. This ADR closes exactly that.

The root mechanism is confirmed by PE-import inspection of the actual `gstnvcodec.dll` + `gstcuda-1.0-0.dll` from GStreamer 1.29.1 (task C2; `dumpbin` was unavailable → import-table + dynamic-load string-literals were grepped directly):

- **Static imports = driver-only:** `nvcuda.dll` (CUDA Driver API), `nvEncodeAPI64.dll` (NVENC), `nvcuvid.dll` (NVDEC). These three come with the **GPU driver** and are **not bundled** (driver DLLs are non-redistributable — the operator installs the driver themselves).
- **Dynamic loads (the name is built with a runtime format):** `gstcuda-1.0-0.dll` loads NVRTC with the literal `nvrtc64_%d%d_0.dll` (→ `nvrtc64_120_0.dll` for the whole CUDA-12.x series) in `nvrtc_load_library_once_win32`; `gstnvcodec.dll` references `nvjpeg64_*` (the `nvjpegenc` element).
- **`cudart64_*` is NOT used.** gstcuda is built on the CUDA **Driver API** (`nvcuda.dll` + `cuModuleLoad`), not the runtime API. **Therefore the "cudart64_12.dll" guessed in phase-6-plan is dropped** — a plan correction recorded here explicitly.

This dynamic, name-based `LoadLibrary` is the crash vector: the operator's ABI-mismatched CUDA on `PATH` is resolved first and corrupts the heap. A bundle whose `runtime/bin` is **ahead** of `PATH` (via `GstRuntime.EnsureInitialized`) can hand the loader **its own** ABI-matched copy of CUDA-12 before the operator's.

## Decision

**Bundle an ABI-matched CUDA-12.x redistributable DLL set in `runtime/bin` and bring `gstnvcodec.dll` back into the whitelist.** Thanks to the PATH-prepend (`GstRuntime.EnsureInitialized`), the dynamic `LoadLibrary` from `gstcuda`/`gstnvcodec` resolves **our** CUDA-12 copy, not the operator's (potentially CUDA-13) — the cross-ABI heap corruption is eliminated at the root, not masked.

**Bundleable CUDA-12 redist set** (from the CUDA-12.x redistributable, **not** from the GPU driver):

- `nvrtc64_120_0.dll` — what `gstcuda` loads with the literal `nvrtc64_120_0.dll`.
- `nvrtc-builtins64_12X.dll` — the mandatory NVRTC companion (nvrtc always loads builtins). **Minor X** must match the CUDA-12-minor against which the bundled `gstcuda` is built: `nvrtc64_120_0` and `nvrtc-builtins64_12X` are a **matched pair from one redist version**, mixing minors recreates exactly the ABI mismatch we are removing.
- `nvjpeg64_12.dll` — for `nvjpegenc` (referenced from `gstnvcodec`).
- `nvJitLink_120_0.dll` — **possibly** (an NVRTC-12 dependency); confirmed against the actual redist source in C3.

`cudart64_*` is **not in** the set (see Context — driver API, not runtime API). The driver DLLs (`nvcuda` / `nvEncodeAPI64` / `nvcuvid`) are also not in it — that is the GPU driver, which **remains operator-provisioned** and is documented in `docs/hardware-encoding.md` (W6.5).

**Sourcing of the redist DLLs is left open.** The concrete way the build machine obtains these CUDA-12 redist DLLs (commit-to-repo / copy from an operator-provisioned path / download), and the exact wiring in `build/publish-source.ps1`, are finalized in task **C3** by the operator's decision. This ADR records the *architectural* decision (ship an ABI-matched CUDA-12 redist in `runtime/bin` → re-enable `gstnvcodec`), not the build plumbing.

## Consequences

### What it gives

- **True-portable NVENC.** `nvh264enc` / `nvav1enc` work regardless of the operator's CUDA-toolkit version — the loader always takes the bundled ABI-matched CUDA-12 before the operator's. This unblocks the main goal of Phase 6 (moving away from sub-realtime software AV1 `rav1enc`).
- **Safe to *probe* already now** — on top of [ADR-0048](0048-subprocess-isolated-codec-probe.md): even if the bundled redist turns out incomplete/wrong, the probe-crash is isolated in the child process (`probe_crashed`), and the host survives.

### What it costs

- **The bundle grows.** `nvrtc64_120_0.dll` is large (tens–hundreds of MB); plus builtins + nvjpeg (+ a possible nvJitLink).
- **A new build-time provisioning requirement.** A source of the CUDA-12 redist appears that the publish pipeline did not have before (finalized in C3).
- **Residual risk — the minor pair.** If `gstcuda` is built against a specific CUDA-12 minor, the bundled `nvrtc-builtins64_12X` must match `nvrtc64_120_0` by minor (they come from one redist version). A minor desync reproduces the original ABI mismatch.

### Invariants

- **New invariant:** *NVENC portability rests on a bundled CUDA-12 redist that **shadows** the operator's CUDA via PATH-prepend (`GstRuntime.EnsureInitialized`).* The GPU driver (`nvcuda`/`nvEncodeAPI64`/`nvcuvid`) is **operator-provisioned**, not bundled (documented in `docs/hardware-encoding.md`, W6.5).
- The [ADR-0013](0013-portable-distribution-windows-x64.md)/[ADR-0034](0034-remove-post-publish-gst-inspect-self-check.md) invariant is preserved: "a whitelisted DLL missing from the source → publish fail" (`Copy-WhitelistFiles`). Bringing `gstnvcodec.dll` + the redist DLLs back into the whitelist means their absence at the source is now caught fail-fast at publish time.
- Does not touch the Status of [ADR-0024](0024-exclude-mfh264enc-from-probe-cuda-mft-abi.md): the `mfh264enc` re-enable is a separate **ADR-0050 / W6.3**, on the same isolation basis ([ADR-0048](0048-subprocess-isolated-codec-probe.md)). This ADR is only about `gstnvcodec`.

## References

- `build/publish-source.ps1` — gstnvcodec-exclusion block (2026-05-17 inline comment), **superseded in part** by this ADR; the whitelist arrays (`$PluginFiles` for `gstnvcodec.dll`, `$RuntimeBinFiles` for the CUDA-12 redist) are wired in C3.
- [ADR-0048](0048-subprocess-isolated-codec-probe.md) — subprocess-isolated probe; the safety net that makes the re-enable safe to *probe* (cornerstone W6.2).
- [ADR-0013](0013-portable-distribution-windows-x64.md) — portable bundle layout + `GstRuntime.EnsureInitialized` PATH-prepend, on which the shadowing rests.
- [ADR-0014](0014-gstreamer-1-24-lts-pin-rav1e-sw-av1.md) — GStreamer pin (the build-env against which the CUDA-12 ABI is defined) + the software-AV1 substitution whose sub-realtime pain this relieves.
- [ADR-0024](0024-exclude-mfh264enc-from-probe-cuda-mft-abi.md) — the related CUDA-MFT crash class; Status is NOT changed (see the future ADR-0050 / W6.3 for `mfh264enc`).
- `docs/hardware-encoding.md` (W6.5) — the operator-provisioned GPU driver; the bundled CUDA-12 redist vs driver-DLL boundary.
- [phase-6.md](../phases/phase-6.md) + [phase-6-plan.md](../phases/phase-6-plan.md) — W6.2 (`gstnvcodec` re-enable + CUDA-12 redist), C2 (PE-import inspection), C3 (sourcing + publish wiring), W6.3/ADR-0050 (`mfh264enc`); the "cudart64_12.dll" from the plan is dropped (see Context).
