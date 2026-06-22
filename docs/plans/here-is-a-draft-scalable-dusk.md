# Confidentiality Mode (face blur) on Source — implementation plan

## Context

The operator wants a toggleable "confidentiality" mode on **Source**: when enabled, detect
**faces** in the captured video and blur them **before** encode/stream, applied once in the
producer pipeline (so the effect reaches admin preview, RTSP, and downstream Receiver
recording/DASH). Decisions fixed in the 2026-05-28 brainstorm:

- **Faces only**, multiple faces per frame, **best-effort / cosmetic** (rare misses OK — not a
  privacy guarantee).
- **Heterogeneous/unknown hardware → CPU-first** with graceful degradation. No GPU/NPU assumption.
- **Strategy:** detect on a downscaled copy every *N* frames, blur the **full-res** frame using
  upscaled boxes **plus a margin**; reuse boxes between detect frames (speaker mode, no fast
  motion → hold-last-boxes is invisible).
- **Applied between sessions** (no live hot-toggle needed).
- **Detector:** default **YuNet** (compact DNN), **Haar** as configurable fallback. *(Operator
  choice 2026-05-28; YuNet model redistribution license must be cleared before merge — see Open
  questions.)*

This plan supersedes the draft on two technical points discovered during code review (below).

## Two corrections to the draft (grounded in code)

1. **Do NOT mutate buffers in-place via a pad-probe.** The draft's Variant B (pad-probe → `Map(WRITE)`
   → blur in place) is the exact approach that **failed three times** in this gstreamer-sharp fork
   and was abandoned. See `HardwareBurstInjector` class doc
   (`src/RizoCast.MediaCore.Source/Pipeline/HardwareBurstInjector.cs:22-38`) and `docs/contracts.md:118`:
   `Map(WRITE)` refused on pooled buffers; `MakeWritable+Map(WRITE)` refused; `info.Buffer = newBuf`
   triggered `gst_mini_object_unref: REFCOUNT > 0` asserts. Reading via `Map(MapFlags.Read)` +
   `Marshal.Copy` **does** work (preview does it: `PreviewBranchBuilder.cs:198-216`). The proven
   write path is creating a **fresh** `new Gst.Buffer(byte[])` and pushing via an `appsrc`
   (ADR-0022 refleak fix) — exactly the pivot the burst injector made (pad-probe → `audiomixer`+`appsrc`).
   → **Implement the blur as a managed `appsink → OpenCvSharp → appsrc` bridge**, not a pad-probe.

2. **There is no runtime-state gate on config writes** (ADR-0019). The draft's step 6 ("rejected in
   starting/running/stopping") is wrong: `SourceConfigStore.WriteAsync`
   (`src/RizoCast.Source/Config/SourceConfigStore.cs:106-112`) explicitly removed the write-lock;
   every save fires `ConfigChanged`, the orchestrator force-closes the producer, and the new config
   takes effect when consumers re-acquire. Confidentiality is therefore **read-once at producer open**,
   identical to `InstrumentationConfig` (which documents this at `SourceConfig.cs:314-319`). No new
   gate, no live element add/remove.

## Why not the alternatives

- **Native `faceblur` (gstopencv):** cannot implement the operator's chosen strategy — it detects
  every frame at full res with no downscale / skip-frame / margin control, is frontal-Haar only, and
  `gstopencv.dll` is not in the curated MSVC bundle (uncertain prebuilt availability). Rejected.
- **OpenVINO / DL Streamer (`gvadetect`):** overkill for faces-only best-effort, heavy bundle,
  Intel/commercial coupling, contradicts CPU-first. Out of scope.

## Integration point

Producer video chain today (`CapturePipelineHost.OpenAsync`,
`src/RizoCast.MediaCore.Source/Pipeline/CapturePipelineHost.cs:238-310`):

```
videoSrc → videoconvert(video_pre_tee_convert) → capsfilter(video_caps) → [timeoverlay → clockoverlay]? → tee(video_tee) → per-kind intervideosink
```

`video_caps → … → video_tee` is the single point where raw frames exist once and feed all
consumers (same spot the optional instrumentation overlays splice in). The face-blur bridge inserts
here, **before** the optional overlays (overlays are diagnostic and need not be blurred):

```mermaid
flowchart LR
  src[videoSrc] --> conv[videoconvert] --> caps[capsfilter video_caps]
  caps --> cvt1[videoconvert → BGR]
  cvt1 --> sink["appsink (blur_sink)"]
  sink -. managed bridge .-> srcq["appsrc (blur_src)"]
  srcq --> cvt2[videoconvert → capture fmt]
  cvt2 --> ovl{{overlays?}}
  ovl --> tee[tee video_tee]
  tee --> v1[intervideosink preview]
  tee --> v2[intervideosink rtsp]

  subgraph bridge["FaceBlurBridge (OpenCvSharp, runs on appsink streaming thread)"]
    p1["Map READ → Mat view (zero-copy)"]
    p2["every N frames: downscale + detect → boxes"]
    p3["scale boxes → full-res, expand by margin, hold last boxes"]
    p4["clone src → dst Mat, GaussianBlur/pixelate each box ROI"]
    p5["dst → byte[] → new Gst.Buffer; copy PTS/DTS/Duration; PushBuffer"]
    p1 --> p2 --> p3 --> p4 --> p5
  end
  sink -.-> p1
  p5 -.-> srcq
```

**Critical:** copy `Pts`/`Dts`/`Duration`/`Offset` verbatim from the pulled buffer onto the pushed
buffer, and set the `appsrc` to `is-live=true, format=time, do-timestamp=false`, caps =
`video/x-raw,format=BGR,width=W,height=H,framerate=N/D` (from `cfg.Capture.Video.Format`). This keeps
the video timeline in the same running-time domain as the audio branch so A/V alignment and the
ADR-0023 audio gate (opened by the first buffer reaching `intervideosink`, downstream of the bridge)
still hold.

## Changes (in order)

### 1. ADR-0035 (Proposed) — `docs/adr/0035-source-confidentiality-face-blur.md`
Producer-level best-effort face blur; faces-only; **managed appsink→OpenCvSharp→appsrc bridge**
(explicitly NOT pad-probe in-place mutation, citing the burst-injector failures); CPU-first with
downscale-detect + skip-frame + hold-last-boxes + margin; YuNet default, Haar fallback; "not a
privacy guarantee". Records that this modifies the **frozen Source capture flow** (CLAUDE.md
§"Source RTSP/capture flow is frozen") under explicit operator approval (this request).

### 2. Contracts — `src/RizoCast.Contracts/Source/SourceConfig.cs`
Add optional `ConfidentialityConfig? Confidentiality { get; init; }` to `SourceConfig` (mirror the
`InstrumentationConfig?` shape + XML-doc style at `SourceConfig.cs:32-52`). New record with full
XML-doc + closed enums:
- `bool Enabled`
- `FaceDetector Detector` (closed enum `YuNet | Haar`, default `YuNet`)
- `int DetectEveryNFrames` (e.g. 4)
- `int DownscaleWidth` (e.g. 320)
- `float MarginPercent` (box expansion, e.g. 0.25)
- `BlurMethod Method` (closed enum `Gaussian | Pixelate`)
- `int KernelSize` (odd; Gaussian kernel / pixelate block)
- `float ConfidenceThreshold` (YuNet score, e.g. 0.6)

Seed it **disabled** in `SourceConfigDefaults.FirstRun()`
(`src/RizoCast.Source/Config/SourceConfigDefaults.cs`) right after the `Instrumentation = …` block
(line ~133), with the defaults above. Null on-disk = treated as off by the consumer.

### 3. MediaCore.Source — the bridge + wiring + dependency
- **New `src/RizoCast.MediaCore.Source/Pipeline/FaceBlurBridge.cs`** (`internal sealed`, modeled on
  `HardwareBurstInjector`): owns the `appsink`+`appsrc` pair and the OpenCvSharp detector; exposes
  the elements for the host to add+link, plus `OnPipelineClosing` (stop flag, drain like the burst
  injector) registered into `_sourceCleanups`. NewSample handler does Map-READ → detect/blur →
  PushBuffer as above. Tolerate `FlowReturn.Flushing/Eos` on teardown (burst injector pattern,
  `HardwareBurstInjector.cs:344-348`). Detection behind a small `IFaceDetector` abstraction with two
  impls: `YuNetFaceDetector` (`FaceDetectorYN`) and `HaarFaceDetector` (`CascadeClassifier`) — both
  return full-res-scaled boxes; bridge applies margin + hold-last-boxes.
- **Wire into `CapturePipelineHost.OpenAsync`** inside the `if (videoRun.IsRunnable)` block
  (`CapturePipelineHost.cs:238-310`): when `cfg.Confidentiality?.Enabled == true`, construct the
  bridge, add its elements, and link `video_caps → cvt1 → appsink` and `appsrc → cvt2 → (overlay head
  or tee)`. Reuse the existing branch logic that links `video_caps` to overlay-or-tee — the bridge
  output takes `video_caps`'s place as the head of that segment. Register cleanup in `_sourceCleanups`
  (mirrors `_burstInjector` handling at `:425-430`, `:799-804`). Field `FaceBlurBridge? _faceBlur`.
- **Dependency:** add `PackageReference` for `OpenCvSharp4` + `OpenCvSharp4.runtime.win` to
  `src/RizoCast.MediaCore.Source/RizoCast.MediaCore.Source.csproj`. Native DLLs
  (`OpenCvSharpExtern.dll`, `opencv_world*.dll`) are copied automatically by
  `dotnet publish -r win-x64` (runtime nupkg `runtimes/win-x64/native/`), so no whitelist edit in
  the publish script for them.
- **Detector model asset:** add the YuNet `.onnx` (and rely on OpenCvSharp's bundled Haar XML, or
  add the cascade XML too) as a Content/CopyToOutputDirectory asset so it lands next to
  `Source.Host.exe`; bridge loads it from `AppContext.BaseDirectory`.

### 4. Bundle — `build/publish-source.ps1`
- Confirm OpenCvSharp natives land in `publish/source/` after `dotnet publish` (manual check in W0;
  no `$Plugin*Files` whitelist change expected since these aren't GStreamer plugins).
- Ensure the detector model file is present in the publish output (Content copy, or an explicit copy
  step alongside the existing fontconfig copy at `publish-source.ps1:598-607`).
- Add OpenCV (Apache-2.0) + model license to `LICENSES/` (the `Emit LICENSES` step, `:611-667`).

### 5. UI — `clients/SourceAdminClient/src/pages/Settings/SettingsForm.tsx` (+ its config type)
Add a "Face blur (best-effort)" section: enable toggle + detector select + the numeric knobs, mirroring
how Instrumentation toggles are rendered. Label honestly as best-effort (not a guarantee). The Preview
tab already shows the producer output, so when enabled the preview is blurred (no Preview-specific code
needed).

### 6. Docs (same PRs as code, per CLAUDE.md doc-maintenance protocol)
- `docs/contracts.md`: add `confidentiality` rows to the `source.config.json` field-rules table
  (after the `instrumentation.*` rows at `:116-119`) and to the JSON example block (`:75`). Note
  read-once-at-open + ADR-0019 recycle semantics, same wording as the instrumentation row.
- `docs/api.md`: note on `GET /api/capture/preview` (`:84`) + `PUT /api/config` that confidentiality
  is a config field applied on next producer open; no new endpoint.
- `CLAUDE.md` §Architectural invariants: one line noting the optional pre-tee face-blur bridge and
  ADR-0035; update the frozen-capture-flow note to reference the approved change.

## Verification

- **Smoke:** enable in config, `runtime/start`, open admin Preview → faces blurred; disable → clean.
  Confirm blur in RTSP out (VLC) and downstream DASH on Receiver (scope = everywhere).
- **Perf (the main risk):** run against a real 1080p@30 source; measure producer CPU and watch
  `logs/rtsp/runtime-*.log` for frame drops / `BranchStartupTimeout`; compare LL-DASH steady-state
  latency vs the 2.7 s / 1.6 s-cadence baseline. Note that skip-frame reduces *detection* cost only —
  the per-frame BGR convert + clone + marshal floor is independent of *N*.
- **Quality (best-effort):** eyeball a clip with frontal + rotated faces; confirm frontal faces blur
  stably; document profile/occlusion misses as a known limitation.
- **Optional integration test:** extend a capture test to assert a known face region's
  variance/Laplacian drops when `Confidentiality.Enabled` (feed a face image via a file source in
  test mode).

## Open questions (resolve before merge)
- **YuNet model license** must be confirmed for redistribution (OpenCV Zoo) — this gates merging
  YuNet as the default; if it can't be cleared, fall back to Haar default and ship YuNet later.
- Confirm the `FaceDetectorYN` API surface against the pinned `OpenCvSharp4` version in W0.
- Tune `DetectEveryNFrames` / `DownscaleWidth` / `MarginPercent` / `KernelSize` on a real source.
