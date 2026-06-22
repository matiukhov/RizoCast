# 0024. Exclude `mfh264enc` from probe + codec map (CUDA MFT ABI)

- Date: 2026-05-17
- Status: Superseded by ADR-0050
- Related: 2026-05-14 incident in master-tracker ("gstnvcodec excluded — CUDA 13 ABI"); [ADR-0014](0014-gstreamer-1-24-lts-pin-rav1e-sw-av1.md) (GStreamer version pin); [ADR-0022](0022-gstreamer-sharp-in-repo-fork.md) (gstreamer-sharp + GStreamer 1.29 transition).

## Context

A post-cleanup smoke test on 2026-05-17 produced a host crash (`Source.Host.exe.4980.dmp`, c0000005 in `ntdll!+0x9A853` heap routines, no managed exception). Dump analysis showed:

1. The crashing process had `nvEncMFTH264x.dll` and `nvEncMFThevcx.dll` loaded (NVIDIA's Media Foundation H.264/HEVC encoder MFTs).
2. The operator's `PATH` included `CUDA/v13.2/bin/x64` — same CUDA-13-on-PATH condition that triggered the 2026-05-14 `gstnvcodec` exclusion.
3. All managed threads were idle/waiting at dump time; the Finalizer thread had an empty stack (in a native frame). Heap corruption was introduced earlier and tripped a later allocation.

The trigger for this specific session was different from prior successful smoke tests:

- Prior tests booted with a valid `hardware-map.json` and skipped hardware-detection encoder probing.
- This session's restored `hardware-map.json` was missing the `schema` field per ADR-0017 → deleted at boot → **full** hardware detection ran → `GstEncoderProber.ProbeEncoder("mfh264enc", ...)` ran.

The probe instantiates `mfh264enc` and transitions it to PAUSED. Inside `mfh264enc.set_state`, the GStreamer plugin calls `MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, MFVideoFormat_H264, ...)` to discover available H.264 encoder MFTs. The OS LoadLibrary's every registered MFT — including NVIDIA's `nvEncMFTH264x.dll`, which transitively links to the CUDA runtime via its NVRTC dependency. The bundled GStreamer 1.29.1 was built against CUDA 12 (per gstreamer-sharp fork build environment), while the operator's NVENC MFT loaded CUDA 13 from PATH. ABI mismatch produces heap corruption with delayed AV.

This matches the 2026-05-14 incident pattern exactly. The 2026-05-14 fix excluded `gstnvcodec` (direct NVENC via gst-plugins-bad) from the bundle. It did NOT close the transitive path through `gstmediafoundation`'s `mfh264enc` element, because that element loads NV MFTs only when instantiated — not at plugin registration.

## Decision considered alternatives

1. **Exclude entire `gstmediafoundation` plugin from bundle.** Cleanly removes the MFT path, but also removes `mfvideosrc` — the GStreamer integration for MediaFoundation camera capture. Operator's primary webcam (`mf:video:1`) depends on `mfvideosrc`. Too heavy; rejected.

2. **Detect NVIDIA CUDA presence pre-probe and skip `mfh264enc` conditionally.** Requires inspecting `nvcuda.dll` / `nvrtc*.dll` on PATH before probing. Adds risk surface: any inspection of those DLLs might itself trigger LoadLibrary. Rejected as more complex than the disease.

3. **Bundle a matching CUDA runtime (CUDA 12) alongside GStreamer.** Hundreds of MB; licensing complications; risks the operator's PATH-loaded CUDA 13 still winning DLL search order. Rejected.

4. **Exclude `mfh264enc` from `GstEncoderProber.CanonicalElements` + `CodecMapBuilder.CanonicalEncoders` + `EncoderLaunchBuilder` allowlists.** Targeted: the element is never probed, never instantiated, never offered in the UI, never accepted as an operator-edited config. The plugin DLL stays loaded (so `mfvideosrc` still works for camera capture). Direct continuation of the 2026-05-14 fix.

Option 4 wins.

## Decision

Remove `mfh264enc` from three locations:

1. **`GstEncoderProber.CanonicalElements`** (`src/RizoCast.Source/Capture/GstEncoderProber.cs`) — the prober's canonical list. With the entry removed, the prober never instantiates `mfh264enc`, never triggers MFT enumeration, never causes vendor MFT DLLs to load.

2. **`CodecMapBuilder.CanonicalEncoders[ProbeCategory.VideoH264]`** (`src/RizoCast.Source/Capture/CodecMapBuilder.cs`) — the H.264 encoder ordering used to build the codec map. Without `mfh264enc` in the array, the codec-map UI never offers it as a selection.

3. **`EncoderLaunchBuilder.VideoBitrateUnits` + `KeyframeProps`** (`src/RizoCast.MediaCore.Source/Encoding/EncoderLaunchBuilder.cs`) — the allowlist consulted at pipeline build. With the entries removed, an operator who manually edits `source.config.json` to set `encoder.video.element = "mfh264enc"` (bypassing the UI) hits `EncoderUnavailableException` at `POST /api/runtime/start` with a message explicitly citing ADR-0024.

The `case "mfh264enc":` switch arm with MF-specific encoder properties also goes away — defensively unreachable post-removal, but kept stale would mislead future maintainers.

## Consequences

### Positive

- Hardware detection no longer loads vendor MFT DLLs through `mfh264enc` instantiation. No CUDA mismatch heap corruption from this path.
- `mfvideosrc` continues to work for camera capture (the plugin DLL is still loaded; only the encoder factory is unused).
- Operators with Intel QSV (`qsvh264enc`) keep their hardware-accelerated H.264 path. Operators with software-only need still get `x264enc`.
- Continuation of the 2026-05-14 exclusion chain: NVIDIA hardware encoders had already lost direct access via `gstnvcodec`; this closes the last transitive native NV path.

### Negative

- NVIDIA-only systems lose `mfh264enc` as a fallback hardware encoder option. Falls back to `x264enc` (SW) at runtime. Operators see no functional difference besides higher CPU; their existing configs that referenced `mfh264enc` will now fail-fast at runtime/start with a clear error.
- No automatic detection of CUDA-version compatibility. Operators with CUDA 12 (compatible) lose access to `mfh264enc` even though it would work for them. Static exclusion is the conservative choice.

### Invariants reinforced

- Per CLAUDE.md §Fail-fast: missing/excluded encoder produces an explicit `EncoderUnavailableException` referencing this ADR, not a silent substitution.
- Per ADR-0010 (trust operator + no schema validation): operator-edited configs still pass through `SourceConfigStore.WriteAsync` without rejection. The fail-fast happens at `runtime/start` (the pipeline-build boundary), preserving the "config saves always succeed" UX.

## Implementation

Code changes (4 lines deleted, ~3 lines reworded, all comment block additions):

1. `GstEncoderProber.cs:55` — remove `("mfh264enc", ProbeCategory.VideoH264),` from the array literal.
2. `CodecMapBuilder.cs:39` — change `["nvh264enc", "qsvh264enc", "mfh264enc", "x264enc"]` to `["nvh264enc", "qsvh264enc", "x264enc"]`.
3. `EncoderLaunchBuilder.cs:49` (`VideoBitrateUnits`) — remove `["mfh264enc"] = BitrateUnit.Kbps,`.
4. `EncoderLaunchBuilder.cs:68` (`KeyframeProps`) — remove `["mfh264enc"] = "gop-size",`.
5. `EncoderLaunchBuilder.cs:168` — remove `case "mfh264enc":` switch arm + its body.
6. `EncoderLaunchBuilder.cs:97` — update `EncoderUnavailableException` message: drop `mfh264enc` from the allowed-list enumeration, add reference to ADR-0024.

Surrounding XML-docs + inline comments updated to reflect the exclusion and reference this ADR.

## Operator action items (one-time)

If the operator's current `source.config.json` has `encoder.video.element = "mfh264enc"`:
- Settings UI will no longer offer `mfh264enc`; saving via UI auto-picks the next available H.264 encoder (`x264enc` on this hardware).
- Manual file edits requesting `mfh264enc` will fail-fast at `POST /api/runtime/start`. Switch to `x264enc` (or `qsvh264enc` if Intel hardware is present).
- Any `hardware-map.json` snapshot containing `mfh264enc` as an encoder option will be rebuilt automatically at next launch when the prober re-runs (the entry simply won't be present in the new map).

## See also

- 2026-05-14 master-tracker entry "gstnvcodec excluded — CUDA 13 ABI" (the prior fix this ADR continues).
- [ADR-0017](0017-hardware-map-schema-versioning.md) — `schema` field whose absence triggers full re-detection (which is what exposed this path).
- 2026-05-17 master-tracker entry (added with this ADR) — diagnosis log including dump analysis findings.
