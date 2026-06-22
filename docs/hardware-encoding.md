# Hardware Encoding

> Tier 2 reference (operator-facing). Parent TDD §RizoCast.Source / §Build. Explains which hardware **video** encoding RizoCast supports, what is in the portable bundle, what the operator installs themselves, and how to publish an NVENC bundle. The probe mechanics (how availability is detected) — in [hardware-detection.md §Encoder probe](hardware-detection.md#encoder-probe). The decisions — [ADR-0048](adr/0048-subprocess-isolated-codec-probe.md) / [ADR-0049](adr/0049-bundle-cuda12-redist-reenable-gstnvcodec.md) / [ADR-0050](adr/0050-reenable-mfh264enc.md).

## What is supported

RizoCast enables hardware **video** encoding via GStreamer plugins from four vendors: **NVIDIA NVENC**, **Intel Quick Sync (QSV)**, **Microsoft Media Foundation (MF)** and **AMD AMF** ([ADR-0067](adr/0067-amd-amf-hardware-encoder-support.md)). The operator selects a specific encoder element in config (`encoder.video.element`); silent substitution is forbidden — an unavailable encoder gives a fail-fast `encoder_unavailable` on `runtime/start` (CLAUDE.md §Fail-fast, [ADR-0004](adr/0004-codecs-av1-opus-primary-h264-aac-fallback.md)). The first-run seeder prefers a hardware encoder and takes `av1-opus` if hardware AV1 is available (`nvav1enc`/`qsvav1enc`), otherwise `h264-aac` with hardware H.264 prioritized over `x264enc`.

**Audio is always encoded in software.** There is no hardware audio encoder in scope — Opus (`opusenc`) and AAC (`fdkaacenc` / `avenc_aac`) are encoded on the CPU. `mfaacenc` (OS AAC) is **not** a GPU path and is out of scope. AMD AMF is **video-only** (H.264/HEVC/AV1), AMF has no audio encoders ([ADR-0067](adr/0067-amd-amf-hardware-encoder-support.md)).

Which encoder elements are actually available on a specific machine is determined by the encoder probe during hardware detection and is visible in the codec map (`GET /api/capture/catalog`, field `codecMap`). `available: true` — the probe passed; `available: false` with `unavailableReason` — unavailable (plugin missing, probe crashed or hung). See [contracts.md §Capture Catalog DTO](contracts.md#capture-catalog-dto).

## Vendors, elements and installation

| Vendor / path | GStreamer elements | What is in the bundle | What the operator installs | Installer |
| --- | --- | --- | --- | --- |
| **NVIDIA NVENC** | `nvh264enc`, `nvav1enc` | `gstnvcodec.dll` + ABI-matched CUDA-12 redist DLLs in `runtime/bin` (only if published with `-CudaRedistDir`; otherwise NVENC is not included in the bundle) | NVIDIA GPU driver (driver DLLs `nvcuda` / `nvEncodeAPI64` / `nvcuvid` are **not** redistributable — they come with the driver) | **NVIDIA GeForce Game Ready / Studio driver R550+** — <https://www.nvidia.com/en-us/drivers/> |
| **Intel Quick Sync (QSV)** | `qsvh264enc`, `qsvav1enc` | `gstqsv.dll` (already in the bundle whitelist) | Intel Graphics Driver, which includes the oneVPL runtime (`libvpl` / `libmfx`) | **Intel Graphics Driver** — <https://www.intel.com/content/www/us/en/download-center/home.html> |
| **Media Foundation** | `mfh264enc` | `gstmediafoundation.dll` (built into the bundle) | **nothing** — MF is built into Windows 10/11 | — (zero-install) |
| **AMD AMF** | `amfh264enc`, `amfav1enc` | `gstamfcodec.dll` (already in the bundle whitelist; **no** redist — the runtime is in the driver) | AMD Adrenalin GPU driver, which includes the AMF runtime `amfrt64.dll` (driver DLL is **not** redistributable) | **AMD Software: Adrenalin Edition** — <https://www.amd.com/en/support> |
| **Audio (software-only)** | `opusenc`, `avenc_aac` (`fdkaacenc` opt.) | `opusenc`/`avenc_aac` unconditionally in the bundle; `fdkaacenc` + `fdk-aac-2.dll` are bundled **opportunistically** (`publish-source.ps1` copies them if present in the GStreamer install, otherwise silently skips) — stock installations do not include it, build it from the monorepo `meson compile -C builddir gstfdkaac` | nothing | — (no hardware audio encoder) |

### NVIDIA NVENC

`nvh264enc` / `nvav1enc` via the `gstnvcodec` plugin. On first instantiation the plugin dynamically (`LoadLibrary` by name) loads CUDA-12 NVRTC; so that the bundle does not depend on whichever CUDA the operator has installed (CUDA-13 has a different NVRTC ABI and causes heap corruption — see [ADR-0049](adr/0049-bundle-cuda12-redist-reenable-gstnvcodec.md) §Context), RizoCast **ships** an ABI-matched CUDA-12 redist in `runtime/bin`, which shadows the operator's CUDA via PATH-prepend (`GstRuntime.EnsureInitialized`). The operator only needs to install the **GPU driver** — the driver DLLs (`nvcuda.dll`, `nvEncodeAPI64.dll`, `nvcuvid.dll`) come with it and are **not** bundled (driver DLLs are not redistributable). The **R550+** driver covers NVENC AV1 on Ada/Blackwell and H.264 on all supported generations.

### Intel Quick Sync

`qsvh264enc` / `qsvav1enc` via `gstqsv` (already in the bundle whitelist, requires no separate provisioning from RizoCast). The operator installs the Intel Graphics Driver, which includes the **oneVPL runtime** (`libvpl` / legacy `libmfx`) — without it the QSV elements do not initialize. AV1 QSV requires Intel Arc / later iGPU generations; H.264 QSV is available from older generations onward.

### Media Foundation

`mfh264enc` (Media Foundation H.264) — **zero-install**: `gstmediafoundation` is built into Windows 10/11, requires no separate driver/runtime. MF is **GPU-accelerated** when a vendor MFT is present on the machine (for example NVIDIA `nvEncMFTH264x.dll`), and silently falls back to the **OS software MFT** otherwise. This is the only H.264 path faster than plain `x264enc` on a machine without NVENC/QSV. `mfh264enc` was previously statically excluded ([ADR-0024](adr/0024-exclude-mfh264enc-from-probe-cuda-mft-abi.md)) due to a probe-time crash during MFT enumeration; now it is safely probed out-of-process and reinstated — see [ADR-0050](adr/0050-reenable-mfh264enc.md).

### AMD AMF

`amfh264enc` / `amfav1enc` via the `gstamfcodec` plugin (LGPL, gst-plugins-bad; already in the bundle whitelist). **Fundamentally simpler than NVENC:** the runtime `amfrt64.dll` comes with the **AMD Adrenalin GPU driver** (dynamically loaded by the plugin from `System32`), no separate CUDA-12-level redist (ADR-0049) is **required** — the AMF SDK is header-only at build time, the runtime is entirely in the driver (symmetric to NVIDIA driver DLLs not being bundled). Without the driver the plugin loads but registers **0 elements** with the warning `amfrt64.dll not found` → detection gives `hardware_unsupported` (not `plugin_missing`). AV1 (`amfav1enc`) requires **RDNA3 (RX 7000)** and newer; H.264 (`amfh264enc`) — on older Radeon. HEVC (`amfh265enc`) is out of scope. Details — [ADR-0067](adr/0067-amd-amf-hardware-encoder-support.md).

## What is in the bundle and what is operator-provisioned

| Artifact | Source | Bundled? |
| --- | --- | --- |
| `gstnvcodec.dll`, `gstqsv.dll`, `gstmediafoundation.dll`, `gstamfcodec.dll` (GStreamer plugins) | the bundle's curated whitelist ([ADR-0013](adr/0013-portable-distribution-windows-x64.md)) | yes |
| CUDA-12 redist (`nvrtc64_120_0.dll`, `nvrtc-builtins64_12X.dll`, `nvjpeg64_12.dll`, opt. `nvJitLink_120_0.dll`) | publish-time `-CudaRedistDir` / `CUDA12_REDIST_DIR` (copied from an operator-provisioned path) | yes — **only if** publish was given a path to the redist |
| NVIDIA GPU driver (`nvcuda` / `nvEncodeAPI64` / `nvcuvid`) | NVIDIA driver installer | **no** — operator-provisioned |
| Intel Graphics Driver + oneVPL (`libvpl` / `libmfx`) | Intel driver installer | **no** — operator-provisioned |
| AMD Adrenalin driver + AMF runtime (`amfrt64.dll`) | AMD Adrenalin installer | **no** — operator-provisioned (the runtime is in the driver, no redist needed — [ADR-0067](adr/0067-amd-amf-hardware-encoder-support.md)) |
| Media Foundation (`gstmediafoundation` runtime) | built into Windows 10/11 | OS — nothing to install |

**CUDA-12 redist set** ([ADR-0049](adr/0049-bundle-cuda12-redist-reenable-gstnvcodec.md) §Decision):

- `nvrtc64_120_0.dll` — what `gstcuda` loads by the literal `nvrtc64_120_0.dll` (the same file for the whole CUDA-12.x series).
- `nvrtc-builtins64_12X.dll` — the mandatory NVRTC companion. **`cudart64_*` is NOT needed** — gstcuda is built on the CUDA **Driver API** (`nvcuda.dll`), not the runtime API.
- `nvjpeg64_12.dll` — for `nvjpegenc`.
- `nvJitLink_120_0.dll` — **only for nvrtc 12.4+** (an NVRTC dependency in CUDA 12.4 and newer); not required for earlier redists.

> **Minor-pair invariant ([ADR-0049](adr/0049-bundle-cuda12-redist-reenable-gstnvcodec.md) §Consequences).** The bundled `nvrtc-builtins64_12X` (minor `X`) **must** come from the same CUDA-12 redist version as `nvrtc64_120_0.dll`. Mixing minors from different redist versions recreates exactly the ABI mismatch that bundling eliminates. Take all CUDA-12 redist DLLs from **one** redistributable version.

The GPU driver always remains operator-provisioned, because driver DLLs are not redistributable — they cannot be bundled even in theory. The CUDA-12 redist, conversely, is redistributable and is bundled so that NVENC is truly portable regardless of the operator's CUDA toolkit version.

## Publishing an NVENC bundle

`build/publish-source.ps1` builds the portable bundle ([ADR-0013](adr/0013-portable-distribution-windows-x64.md)). By default (without specifying a CUDA redist source) `gstnvcodec` and the CUDA-12 DLLs are **not** included in the bundle — you get a non-NVENC build, and the script logs a warning about it. To build an NVENC bundle, pass the path to the CUDA-12 redist one of two ways:

```powershell
# via parameter
pwsh build\publish-source.ps1 -CudaRedistDir C:\path\to\cuda12-redist\bin

# or via environment variable
$env:CUDA12_REDIST_DIR = 'C:\path\to\cuda12-redist\bin'
pwsh build\publish-source.ps1
```

The script copies the bundleable CUDA-12 redist set (see above) from the given path into `runtime/bin` and includes `gstnvcodec.dll` in the whitelist. A whitelisted-but-absent-in-source DLL → **publish fail** (`Copy-WhitelistFiles` fail-fast, [ADR-0013](adr/0013-portable-distribution-windows-x64.md) / [ADR-0034](adr/0034-remove-post-publish-gst-inspect-self-check.md)) — that is, if `-CudaRedistDir` points at a directory without the needed DLLs, publish fails loudly rather than silently producing a broken NVENC bundle.

**Where to get the CUDA-12.x redistributable.** NVIDIA publishes per-component CUDA redist archives at <https://developer.download.nvidia.com/compute/cuda/redist/> (directories `cuda_nvrtc/`, `libnvjpeg/`, `libnvjitlink/` under the desired CUDA 12.x version for `windows-x86_64`). Unpack them, gather all the needed DLLs into one directory (respecting the minor-pair invariant) and point `-CudaRedistDir` at it. The exact build wiring (commit-into-repo vs copy-from-path) is finalized by task C3 per operator decision — this access describes the "pass a path, the script copies" contract.

## Crash isolation during probe

The probe of crash-prone encoder elements (`nv*` / `qsv*` / `mf*`) runs **out-of-process** in a short-lived child process (`Source.Host.exe --probe-codecs --element <X>`), not in-process — see [ADR-0048](adr/0048-subprocess-isolated-codec-probe.md). This means: if the operator has a bad driver or a mismatched CUDA ABI, a native crash (`c0000005` / heap corruption) during the probe of that element stays inside the sacrificial child process and does **not** crash the live `Source.Host`. Such an element is simply shown unavailable — `available: false`, `unavailableReason: "probe_crashed"` (or `"probe_timeout"` if the child hung on driver init). Software elements are batched into one child; each hardware-risky element gets its own, so that a single crasher does not take down neighboring hardware encoders.

> **Residual risk (MF).** Probe isolation covers only *probe-time*. When the operator actually runs `mfh264enc` (`runtime/start`), encode-time MFT selection may still pick a vendor MFT in-process; the bundled CUDA-12 redist mitigates but does not eliminate this. This path is covered by the operator host-smoke gate, not by automation — see [ADR-0050](adr/0050-reenable-mfh264enc.md) §Decision.

## Troubleshooting — NVENC `Failed to open session` (runtime preroll 503)

**Symptom (operator-facing).** Receiver "cannot connect to Source" / `runtime/start` fails after ~20 s. Misleading — it looks like a Receiver↔Source connectivity failure, but the root cause is **on Source, in the video encoder**.

**The chain across the logs** (observed 2026-06-16, device `main-1`, `nvh264enc`):
- *Receiver* (`logs-*.log`): `rtsp-ingest-bus-error … gst_rtspsrc_send (): Service Unavailable (503)`, then `Runtime failed from Starting · code=rtsp_stream_timeout · step=RtspDiscover` + `TimeoutException: rtspsrc did not emit no-more-pads within 15s`; plus `recording-eos-timeout` (drain) on empty mux pads. The Receiver **did reach** Source (`GET /api/source/devices` → 200, `runtime/start` arrived) — this is NOT a connectivity failure.
- *Source* (`logs-*.log`, stdout): **NO error** — `rtsp-media-configure` → producers opened → `Runtime: Idle -> Running` → overlay stamped → immediately `rtsp-media-target-null`. Looks like a clean configure→teardown.
- *Source* (`gst-debug-*.log`) — **the only place with the real cause**:
  ```
  rtspmedia … got error Could not encode stream.
    (gstnvencoder.cpp: gst_nv_encoder_init_session(): /GstNvH264Enc:rz_video_encoder: Failed to open session)
  rtspmedia … wait_preroll: failed to preroll pipeline
  rtspmedia … gst_rtsp_media_prepare: failed to preroll pipeline
  ```
  `nvh264enc` did not open the NVENC session → the media factory did not preroll → gst-rtsp-server returned 503 to the client → the Receiver's `rtspsrc` timed out on the 15-s no-more-pads.

**The cause — startup skips the codec probe when `codecMap` is cached, and runtime CUDA stays "cold" (root-caused 2026-06-16, controlled A/B).** The real error code (visible only under `GST_DEBUG=nvencoder:7`):
```
nvencoder gstnvencobject.cpp: NvEnc API call failed: 0xf, NV_ENC_ERR_INVALID_VERSION
nvencoder gstnvencobject.cpp: NvEncOpenEncodeSessionEx failed
nvencoder gstnvencobject.cpp: CUDA call failed: CUDA_ERROR_NO_DEVICE, no CUDA-capable device is detected
```
The leading error is `CUDA_ERROR_NO_DEVICE` (the bundled CUDA path does not see the dGPU at open-session time); `INVALID_VERSION` is secondary (the session is opened on an invalid CUDA context). **The trigger is the cached `codecMap` in `hardware-map.json`:**

> **Controlled A/B (same camera/mics/config/driver, identical device resolution, ONLY `codecMap` differs):**
> - `hardware-map.json` **with `codecMap`** (startup loads the map → **skips** the subprocess codec probe, ADR-0048) → `nvh264enc` runtime **FAIL 3/3** (`NO_DEVICE`).
> - `hardware-map.json` **without `codecMap`** (startup is forced to run the probe) → `nvh264enc` runtime **OK 3/3**, zero errors.

The startup codec probe opens `nvh264enc` in an isolated subprocess (ADR-0048) and **primes the dGPU/CUDA state**; the runtime session opens after that. When `codecMap` is already cached, the probe **does not run** → CUDA is not primed → the runtime `NvEncOpenEncodeSessionEx` fails on the cold device. So **"it used to work"** = runs on which the map (with codecMap) was REBUILT from scratch (the probe ran and primed it); it breaks on runs that LOAD a ready-made map. **The system NVENC is fine** — ffmpeg `-c:v h264_nvenc` encodes on the same GPU at the same moment.

**Ruled out (my dead ends — do not repeat):** NOT stale device resolution / NOT the camera / mics / overlay / channels / power state (the GPU reached P0, still 503); NOT a "concurrent CUDA context" (I held ffmpeg-nvenc in parallel — does not help); `POST /api/capture/reprobe` on an already-running process does **NOT** fix it (the priming is needed at STARTUP, before the first runtime CUDA context). The early conclusions "stale hardware-map picks the wrong device" and "bundle/driver version mismatch" are both wrong; the real trigger is skip-probe-on-cache.

**Recovery.**
- **Reliable workaround without CUDA:** `encoder.h264.element` → `x264enc` (software; recording+VLC ok; browser video on x264enc gives dash.js append errors — a separate dash.js limitation) or `mfh264enc` (hardware via Media Foundation, no bundled CUDA; ADR-0050).
- **If you specifically need `nvh264enc`:** force startup to run the probe — delete `<data-dir>/hardware-map.json` BEFORE each Source start (the map rebuilds, the probe primes CUDA). ⚠️ rebuilding re-enumerates devices (index-based device IDs may shift — check the sources in the admin UI). reprobe at runtime does NOT work.

**Engineering fix (candidate for Phase 3 / ADR-0048-0049 follow-up).** Priming CUDA must not be a side effect of the codec probe. Options: (a) explicitly initialize/prime the CUDA context at host startup independently of the probe; (b) do not skip the probe when codecMap is cached (or always run a lightweight CUDA warm-up); (c) figure out why the bundled CUDA path (ADR-0049) cannot cold-init the dGPU without a prior subprocess probe (laptop Optimus / CUDA device enumeration). The root cause is the cold CUDA initialization of the bundled path against this driver/GPU.

**Diagnostic gap (candidate for Phase 3 hardening).** The failure is invisible in Source stdout/JSON log — the standard log shows only `Failed to open session`, the real `NVENCSTATUS`/`CUDA_ERROR` is visible only under `GST_DEBUG=nvencoder:7` in `gst-debug`. The managed pipeline does not surface the `rtspmedia` preroll/encode bus error (with the `NV_ENC_ERR_*`/`CUDA_ERROR_*` code) into the normal log with an error code. It would be worth surfacing the media-prepare/preroll bus error under a dedicated code (e.g. `encoder_session_failed`), so that an operator's "Receiver does not connect" reads immediately as a Source encoder failure. This is the gap between the probe-time `encoder_unavailable` (which exists) and the runtime session-open failure (which is silent) — and the probe marks `nvh264enc` available, yet the runtime session open fails.

## See also

- [hardware-detection.md](hardware-detection.md) — how the catalog is built + encoder probe (out-of-process flow).
- [contracts.md §Capture Catalog DTO](contracts.md#capture-catalog-dto) — the codec map / `EncoderEntry` shape (`vendor` / `kind` / `unavailableReason`).
- [ADR-0048](adr/0048-subprocess-isolated-codec-probe.md) — subprocess-isolated codec probe.
- [ADR-0049](adr/0049-bundle-cuda12-redist-reenable-gstnvcodec.md) — bundled ABI-matched CUDA-12 redist → re-enable `gstnvcodec`.
- [ADR-0050](adr/0050-reenable-mfh264enc.md) — re-enable `mfh264enc` (supersedes [ADR-0024](adr/0024-exclude-mfh264enc-from-probe-cuda-mft-abi.md)).
- [ADR-0013](adr/0013-portable-distribution-windows-x64.md) — portable bundle layout + `GstRuntime.EnsureInitialized`.
