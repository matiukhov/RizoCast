# 0067. AMD AMF hardware encoders (`amfh264enc` / `amfav1enc`) — bundle plugin only, runtime ships with driver

- Date: 2026-06-22
- Status: Proposed (positive host-smoke deferred — no AMD GPU on the dev machine; negative path verified)
- Relates to: [ADR-0048](0048-subprocess-isolated-codec-probe.md) (subprocess-isolated probing — `amf*` joins `nv*/qsv*/mf*` as hardware-risky), [ADR-0049](0049-bundle-cuda12-redist-reenable-gstnvcodec.md) (NVENC — the *contrast* case: NVENC needs a bundled CUDA-12 redist, AMF does not), [ADR-0013](0013-portable-distribution-windows-x64.md) (curated whitelist). No ADR superseded.

## Context

RizoCast supports three hardware video-encoder vendors — NVIDIA (`nv*`), Intel Quick Sync (`qsv*`), Microsoft Media Foundation (`mf*`). AMD GPUs (the fourth desktop vendor) were unsupported: an operator on a Radeon card fell back to software (`rav1enc` sub-realtime, or `x264enc`), with no hardware AV1 path at all.

GStreamer ships an AMD encoder plugin — **`gstamfcodec.dll`** (gst-plugins-bad, LGPL, present in the 1.29.x MSVC x64 bundle), elements `amfh264enc`, `amfh265enc`, `amfav1enc` — built on AMD's **AMF** (Advanced Media Framework) API.

The key question (mirroring the CUDA-12 redist problem ADR-0049 solved for NVENC): **does AMF need a bundled vendor runtime like CUDA?** Verified on the dev machine (no AMD GPU) by loading the plugin and inspecting its native deps:

- `gst-inspect-1.0 amfcodec` **loads the plugin** but registers **zero elements**, warning `AMF runtime library "amfrt64.dll" was not found`.
- `gstamfcodec.dll`'s only vendor native dependency is **`amfrt64.dll`**, resolved **dynamically** (the plugin loads fine without it — not a hard static import). Other deps are `dxgi.dll` (Windows system) + the already-bundled gstreamer/glib/`gstd3d11` stack.

`amfrt64.dll` is the **AMF runtime, which ships inside the AMD Adrenalin GPU driver** (installed into `System32` with the driver). The AMF SDK is header-only at build time; there is **no separately-redistributable runtime** equivalent to CUDA's `nvrtc`. So unlike NVENC — where gstnvcodec dynamically loads a CUDA compiler (`nvrtc64_120_0.dll`) that is NOT in the driver and must be bundled ABI-matched (ADR-0049) — AMF's runtime is entirely driver-provisioned, exactly like NVIDIA's own driver DLLs (`nvEncodeAPI64.dll`/`nvcuda.dll`), which RizoCast already leaves operator-provisioned.

Hardware capability: AV1 encode via AMF requires **RDNA3 (RX 7000) or newer**; older Radeon GPUs expose only H.264/HEVC. HEVC (`amfh265enc`) is out of scope — H.265 is not in RizoCast's codec set.

## Decision

**Add AMD AMF as the fourth hardware video-encoder vendor by bundling `gstamfcodec.dll` only — no vendor runtime redist.** `amfrt64.dll` stays operator-provisioned via the Adrenalin driver (symmetric to how NVIDIA/Intel driver components are not bundled).

Wiring is symmetric to the existing `nv*/qsv*/mf*` seams:

1. **Probe inventory** (`CodecProbeInventory.Elements`): add `amfav1enc` (after `qsvav1enc`) and `amfh264enc` (after `mfh264enc`).
2. **Crash isolation** (`CodecProbeInventory.IsHardwareRisky`): `amf` prefix joins `nv/qsv/mf` → probed in a dedicated child process per ADR-0048 (first `amfrt64.dll` load is a native-crash surface on a broken driver).
3. **Missing-reason classification** (`CodecProbeInventory.OwningHardwarePlugin`): `amf*` → plugin `amfcodec`, so the [hardware_unsupported](../hardware-detection.md#encoder-probe) reason (a loaded plugin that registers no element) applies. For AMF this reason covers **both** "no AMD GPU/driver" (no `amfrt64.dll` → 0 elements) **and** "GPU older than RDNA3 for AV1" — coarser granularity than qsv/nv, accepted as an honest "hardware/driver can't do this codec" signal (still strictly better than the misleading `plugin_missing`).
4. **Vendor/kind mapping** (`CodecMapBuilder`): `amf*` → `(Hardware, "amd")`; inserted into `CanonicalEncoders` after the Intel/MF entries (AV1: `nv → qsv → amf → rav1e`; H.264: `nv → qsv → mf → amf → x264`).
5. **Publish whitelist** (`build/publish-source.ps1`): `gstamfcodec.dll` added unconditionally to `$PluginFiles`. On non-AMD machines the plugin loads and registers nothing (harmless); no redist step, no PATH-shadowing — the ADR-0049 machinery is NOT needed for AMF.

**Audio is unaffected** — AMF is a video-only framework; there is no AMD audio encoder. Opus/AAC remain software-only.

## Consequences

- An operator on a Radeon GPU with a current Adrenalin driver gets `amfh264enc` (any supported Radeon) and `amfav1enc` (RDNA3+) in the codec map, selectable like any other encoder; fail-fast `encoder_unavailable` / `hardware_unsupported` policy is unchanged.
- Bundle grows by one small plugin DLL; no CUDA-style redist, no licensing addition beyond the existing LGPL GStreamer coverage (gstamfcodec is LGPL, same as the rest of `runtime/`).
- **Verification gap:** positive host-smoke (real `amfh264enc`/`amfav1enc` to RTSP/recording) requires an AMD RDNA2/RDNA3 machine with Adrenalin and is **deferred** until such hardware is available. Verified on the dev machine: the negative path — plugin bundled, `amfrt64.dll` absent → detection reports `hardware_unsupported` (not `plugin_missing`). Status stays **Proposed** until an operator runs the positive smoke; ratify to Accepted then.
