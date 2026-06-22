# 0035. Source confidentiality mode — producer-level best-effort face blur

- Date: 2026-05-28
- Status: Accepted (2026-05-29 — Phase 4 gate ratified by operator). Amended by 0057 (application point): bridge moves from producer pre-tee to the device composition pipeline; CV mechanics unchanged.

## Context

The operator requested a toggleable "confidentiality" mode on Source: when enabled, **faces** in the captured video are detected and blurred (blur/pixelate) **before** encoding, so the effect reaches all consumers (admin preview, RTSP, and the downstream Receiver recording + LL-DASH).

Decisions fixed in the 2026-05-28 brainstorm:

- **Faces only** (not full human silhouettes); multiple faces in frame are allowed.
- **Best-effort / cosmetic**, not a privacy guarantee: occasional misses (profile, back of head, occlusion, poor lighting) are acceptable. This deliberately lowers the difficulty class — no heavy general-purpose object detector is needed.
- **CPU-first**: Source hardware is heterogeneous/unknown, with no reliance on GPU/NPU.
- **Strategy:** detect on a downscaled copy once every *N* frames; blur on the full frame using rescaled boxes **+ margin**; between detect frames — **hold last boxes** (presenter/speaker scenario → no fast movement, holding the boxes is visually imperceptible).
- **Applied between sessions** (hot-toggle not required).

This changes the **Source capture/RTSP flow that was frozen after VLC validation** (CLAUDE.md §"Source RTSP/capture flow frozen as a contract"). This ADR is the explicit approval of that change.

### Alternatives considered

- **Native `faceblur` (gst-opencv).** Does not implement the chosen strategy (detects every frame at full-res, no downscale / skip-frame / margin), frontal-Haar only, and `gstopencv.dll` is absent from the curated MSVC bundle (the existence of a prebuilt for 1.29 MSVC x64 is unclear). Rejected.
- **OpenVINO / DL Streamer (`gvadetect`).** Overkill for faces-only best-effort, a heavy bundle, tied to Intel/commercial, contradicts CPU-first. Out of scope.
- **Pad-probe with in-place buffer mutation.** Rejected on technical grounds (see Decision §2) — this approach failed three times for the burst injector.

## Decision

1. **Implement blur as a managed `appsink → OpenCvSharp → appsrc` bridge** (`FaceBlurBridge`), inserted into the producer video chain between `video_caps` and the optional overlay/`video_tee` (`CapturePipelineHost.OpenAsync`). This is the only point where raw frames exist once and feed all consumers. The bridge is placed **before** the diagnostic overlays (which do not need to be blurred).

2. **In-place buffer mutation via pad-probe is forbidden.** Confirmed by the documented failures in this fork (`HardwareBurstInjector.cs:22-38`): `Map(WRITE)`, `MakeWritable+Map(WRITE)` and `info.Buffer = newBuf` produce a map refusal / `gst_mini_object_unref: REFCOUNT > 0` asserts. The proven write path is to create a **fresh** `new Gst.Buffer(byte[])` and push it via `appsrc` (the same way the burst injector moved to `audiomixer`+`appsrc`). Reading via `Map(MapFlags.Read)` + `Marshal.Copy` works (as in preview, `PreviewBranchBuilder.cs`).

3. **Timing preservation is mandatory.** The pushed buffer copies `Pts/Dts/Duration/Offset` verbatim from the pulled buffer; appsrc — `is-live=true, format=time, do-timestamp=false`, caps `video/x-raw,format=BGR,W,H,N/D` from `cfg.Capture.Video.Format`. This keeps video in the same running-time domain as the audio branch → A/V alignment and the ADR-0023 audio gate (opens on the first buffer to reach `intervideosink`, downstream of the bridge) remain valid.

4. **Detector behind the `IFaceDetector` abstraction:** default `YuNetFaceDetector` (`OpenCvSharp.FaceDetectorYN`, a compact DNN), fallback `HaarFaceDetector` (`CascadeClassifier`). The bridge itself applies margin + hold-last-boxes; the detector returns boxes in full-res coordinates.

5. **Config — read once when the producer opens**, like `InstrumentationConfig`. **No new runtime-state gate is introduced**: config writes already have no write-lock (`SourceConfigStore.WriteAsync`), each save recycles the producer via the ConfigChanged orchestrator (ADR-0019), and the new config is picked up when consumers reconnect. There is no dynamic add/remove of elements in the live pipeline.

6. **Honest semantics in the UI:** "Face blur (best-effort)", not "privacy guarantee".

## Consequences

- **What it gives.** A single detection/blur pass feeds preview + RTSP + downstream recording/DASH (privacy is uniform everywhere). CPU real-time is achievable for faces-only (detect on downscale + skip-frame + hold-last-boxes). The architecture reuses the proven appsink/appsrc pattern (`HardwareBurstInjector`) and does not introduce fragile in-place mutation.
- **What it costs.** The producer gains a managed stage at capture-fps: per-frame BGR conversion + clone + marshal — a **CPU floor independent of *N*** (skip-frame only reduces the detection cost). On insufficient CPU the producer goes into backpressure → frame drops / A/V desync / `BranchStartupTimeout`. The bundle grows by OpenCvSharp natives (`OpenCvSharpExtern.dll`, `opencv_videoio_ffmpeg*.dll`) + the model file. A dependency on `OpenCvSharp4`/`OpenCvSharp4.runtime.win` is added.
- **Invariants.** The Source capture flow ceases to be "pure GStreamer" — an optional managed pre-tee stage appears; this is fixed here and in CLAUDE.md. The timing invariant (PTS/DTS passthrough) is a mandatory correctness condition; violating it breaks A/V and the ADR-0023 gate.
- **Best-effort, not a guarantee.** Face misses are possible and are considered a known limitation, not a defect. This is a contractual property of the mode.
- **Model license.** YuNet (OpenCV Zoo) as the default requires confirmation of the redistribution license before merge; if it cannot be cleared — the default switches to Haar and YuNet is added later.
- **Docs sync (same PR).** `docs/contracts.md` (the `confidentiality` field + read-once/ADR-0019 recycle semantics), `docs/api.md` (a note on `PUT /api/config` + `GET /api/capture/preview`), CLAUDE.md §Architectural invariants (the line about the optional pre-tee face-blur bridge + a link here; update to the frozen-capture-flow note).

## References

- `src/RizoCast.MediaCore.Source/Pipeline/FaceBlurBridge.cs` (new), `CapturePipelineHost.cs` (wiring).
- `src/RizoCast.MediaCore.Source/Pipeline/HardwareBurstInjector.cs:22-38` — documented failures of in-place pad-probe mutation; the appsink/appsrc pattern.
- `src/RizoCast.Source/Config/SourceConfigStore.cs` — absence of a write-lock; [ADR-0019](0019-config-change-orchestrator-and-tcp-only.md) — ConfigChanged producer recycle.
- `src/RizoCast.Contracts/Source/SourceConfig.cs` — `ConfidentialityConfig` (new), `InstrumentationConfig` (the model read-once optional block).
- [ADR-0023](0023-producer-audio-gate-by-first-video-buffer.md), [ADR-0026](0026-optional-substream-chains-and-per-substream-runnability.md), [ADR-0031](0031-per-consumer-kind-inter-channels.md) — producer pipeline invariants the bridge must preserve.
- [ADR-0013](0013-portable-distribution-windows-x64.md), [ADR-0034](0034-remove-post-publish-gst-inspect-self-check.md) — bundle/whitelist mechanics for adding the OpenCvSharp natives + model.
