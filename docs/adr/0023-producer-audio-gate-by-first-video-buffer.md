# 0023. Producer audio publication gated by first raw video buffer

- Date: 2026-05-17
- Status: Accepted
- Related: [ADR-0011](0011-shared-source-capture-refcount.md) (shared-capture refcount, demand-driven hardware), [ADR-0015](0015-branch-gating-via-inter-elements.md) (inter-element fan-out), [ADR-0019](0019-config-change-orchestrator-and-tcp-only.md) (`do-timestamp=false` on consumer inter sources).

## Context

After the 2026-05-17 fix that reduced `interaudiosrc.buffer-time` from 1 s to 200 ms (`RtspLaunchBuilder.InterAudioBufferTimeNs`), the operator-observed A/V drift in VLC dropped from ~1–2 s to "visually fine" (≤ 200 ms, below perceptual threshold). The residual drift came from two sources:

1. **Producer-side audio inter-surface pre-fill (~50–200 ms).** Between the moment the producer pipeline reaches PLAYING (audio chain begins pushing buffers into `interaudiosink`) and the moment the consumer pipeline is built + reaches PLAYING (the RTSP factory's `gst_parse_launch`'d pipeline includes `interaudiosrc` which begins pulling), audio buffers accumulated in the inter surface. The 200 ms `buffer-time` cap bounded this fill but did not eliminate it.

2. **Consumer-side encoder warmup asymmetry (~50 ms).** `x264enc`/`rav1enc` first-frame latency differs from `avenc_aac`/`opusenc` first-frame latency by typically 50–80 ms in our configuration. Outside producer control.

Source #1 is on the producer side and addressable cheaply by gating audio publication to the inter surface until video publication has actually begun. Source #2 requires cross-pipeline coordination with gst-rtsp-server's factory and is deferred indefinitely.

The operator suggested the architectural shape ("запускать видео pipeline вначале, потом аудио — из-за того что аудио запустится очень быстро, рассинхронизация будет минимальной"). The literal phrasing — sequential PAUSED→PLAYING of separate video and audio pipelines — does not fit our single-Gst.Pipeline producer, but the underlying intuition (defer audio publication until video has begun) maps directly onto the existing `firstBufferTcs` probe on `intervideosink.sink`.

### Why not gate on encoder keyframe instead

Three reasons gating on consumer-side encoded keyframe is rejected:

1. **First encoded frame is always a keyframe** in our configuration. `x264enc tune=zerolatency bframes=0` forces IDR at stream start; `rav1enc low-latency=true` forces a sequence header + key frame. So "encoded keyframe" ≡ "first encoded frame" at startup — no additional information.

2. **Encoder lives in the consumer pipeline**, owned by gst-rtsp-server's factory. The producer cannot observe encoder bus events without cross-pipeline signal wiring (a managed callback from `media-configure`'s bus watch into a producer-side element). That signal path introduces race conditions on factory recycle and violates ADR-0015's "consumer failure must not cascade to producer" invariant.

3. **Raw frame at `intervideosink.sink` is semantically equivalent to a keyframe** for our purposes — every uncompressed NV12/YUY2 frame from `mfvideosrc` is independently usable. There is no decoder dependency between successive raw frames.

## Decision

Insert a `valve` element (`audio_inter_gate`) between the producer's `audioTee` and `audioInterQueue`. The valve starts with `drop=true` (every audio buffer is discarded before reaching the inter surface). The existing first-buffer pad probe on `intervideosink.sink` — which is installed before the audio chain is built and was previously used only to signal `firstBufferTcs` — additionally flips the valve to `drop=false` synchronously inside its callback.

Topology change in `CapturePipelineHost.OpenAsync`:

```
Before:  audioTee → audioInterQueue → audioInterSink → (inter surface)
After:   audioTee → audio_inter_gate (valve) → audioInterQueue → audioInterSink → (inter surface)
                                ↑
                  drop=true at construction
                  drop=false on first-buffer probe fire
```

Probe callback change:

```csharp
firstBufferProbeId = probedPad.AddProbe(PadProbeType.Buffer, (pad, info) =>
{
    audioInterGate?.Prop("drop", false);  // ← new
    firstBufferTcs.TrySetResult(true);
    return PadProbeReturn.Remove;
});
```

The `audioInterGate` reference is captured by the lambda closure. It is declared above the video chain build (so the probe can capture it) and assigned inside the audio chain build. C# closure variables are captured by reference; assignment to the outer variable is observed by the lambda when the lambda runs.

### Ordering guarantee

The lambda cannot fire before the audio chain assigns `audioInterGate`:

1. `audioInterGate` declared as `Element? = null`.
2. Video chain built; first-buffer probe installed on `intervideosink.sink`.
3. Audio chain built; `audioInterGate` assigned (or remains null if `DisableAudioPipeline=true`).
4. `pipeline.SetState(Playing)` invoked.
5. Buffers begin flowing from sources.
6. First raw video buffer reaches `intervideosink.sink` → probe fires → `audioInterGate?.Prop("drop", false)`.

Steps 1–4 run synchronously on the OpenAsync caller thread. Step 6 runs on a GStreamer streaming thread but cannot happen before step 4. Therefore by the time the probe runs, `audioInterGate` is either assigned (audio enabled) or null (audio disabled). The null-conditional handles both cases.

### Dropped-buffer window

Between producer reaching PLAYING and the first video buffer arriving at `intervideosink`, audio buffers from the capture source flow through `audioTee → audio_inter_gate (drop)` and are discarded. Observed window: ~10–100 ms for MediaFoundation + WASAPI capture; up to ~500 ms for Bluetooth HFP audio capture during codec switch.

These dropped samples are samples no consumer would have heard:
- Inter surface had no reader (consumer pipeline not yet built).
- Preview branch does not consume audio.
- Levels tap consumes from a *separate* `audioTee` branch (not gated) so `/api/capture/levels` reflects captured audio from the moment producer reaches PLAYING.

The result is that the FIRST audio sample published to the inter surface has wall-clock-time equal to the first video frame published there (modulo single-buffer scheduling jitter of a few milliseconds). Consumer-side `interaudiosrc` then reads this newly-arrived sample as the first item in its ringbuffer, with no pre-fill latency.

## Consequences

### Positive

- Residual producer-side A/V drift drops from "up to 200 ms" to "≤ ~10 ms" (scheduling jitter between video and audio chain pad pushes after probe fire). Combined with the unchanged consumer-side encoder asymmetry (~50 ms), total expected drift at VLC ≤ 60 ms — well below operator perceptual threshold.
- No new shared state between producer and consumer pipelines. The gate is entirely within the producer's process and observable via existing pipeline introspection.
- `valve` element is a stable, single-purpose gst-plugins-base element. No new bundle dependency.

### Negative

- Audio capture-source open + first-sample latency now defines the upper bound on the gated window. If a Bluetooth HFP headset takes 500 ms to deliver its first sample after WASAPI open, the producer still pushes one video buffer ~33 ms after capture open, and 500 ms of audio samples get dropped. Visible to operator as a brief "silent intro" at session start — typically <100 ms in practice.
- Adds one element (`valve`) and one property mutation to the OpenAsync hot path. Negligible CPU cost; gate state change is a single GObject property set.

### Invariants preserved

- ADR-0011 §Producer + per-consumer-kind pipelines via inter-element fan-out: still one producer, one tee per kind, multiple consumer pipelines.
- ADR-0015 §Consumer failure cannot cascade to producer: the gate is producer-internal; no consumer signal influences it.
- ADR-0019 §No consumer-side `do-timestamp=true`: producer PTS is preserved. The gate drops buffers but never restamps them.

### Failure mode

If the first-buffer probe never fires (e.g., capture device wedged after PAUSED→PLAYING), the audio gate stays closed indefinitely. This is acceptable: the existing `ProducerFirstBufferTimeout = 5 s` watchdog in `OpenAsync` will throw `InvalidOperationException`, the pipeline is torn down, the lifecycle returns failure. The operator sees a clear "producer pipeline reached Playing but emitted no buffers" error rather than a silent audio-only stream.

If `DisableAudioPipeline = true` (diagnostic flag for crash bisection, `CapturePipelineHost.cs`), the audio chain is skipped entirely. `audioInterGate` remains null. The probe's `audioInterGate?.Prop(...)` is a no-op. Behavior identical to pre-ADR-0023.

## Implementation

Code in `src/RizoCast.MediaCore.Source/Pipeline/CapturePipelineHost.cs` `OpenAsync`:

1. Declare `Element? audioInterGate = null;` above the `pipeline = new GstPipeline("producer")` line.
2. Inside the existing `if (!DisableAudioPipeline) { ... }` block, after `audioTee` is created and before `audioInterQueue`:
   ```csharp
   audioInterGate = ElementFactory.Make("valve", "audio_inter_gate")
       ?? throw new InvalidOperationException("Failed to create 'valve' ...");
   audioInterGate.Prop("drop", true);
   ```
3. Change `pipeline.Add(audioInterQueue, audioInterSink)` to `pipeline.Add(audioInterGate, audioInterQueue, audioInterSink)`.
4. Change the link chain to `audioInterGate.Link(audioInterQueue) && audioInterQueue.Link(audioInterSink)`.
5. Change `LinkTeeToBranch(audioTee, audioInterQueue, "audio_inter")` to `LinkTeeToBranch(audioTee, audioInterGate, "audio_inter")`.
6. In the first-buffer probe handler, add `audioInterGate?.Prop("drop", false);` before the `firstBufferTcs.TrySetResult(true);` line.

Total diff: ~20 lines including comments.

## Open questions for follow-up

- **Receiver Phase 2:** The dashsink2-based DASH packager also consumes from the producer via a separate consumer pipeline. ADR-0023 applies equally to Receiver-side consumers because the gate is producer-side. No Receiver-specific work needed.
- **Multi-RTSP-client gating:** If a second VLC connects mid-session, its consumer pipeline reads from the inter surface as it stands. By that time the gate has been open for the entire session — second client sees current audio with no extra latency. No drift accumulation between sessions.
- **Consumer-side encoder warmup asymmetry (~50 ms residual):** Deferred indefinitely. Would require cross-pipeline signal from gst-rtsp-server's bus watch back into producer — high architectural cost, low practical benefit (below operator perceptual threshold, dominated by VLC's own jitterbuffer of ~200 ms).
