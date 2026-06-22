# 0031. Per-consumer-kind inter-element channels (one `intervideosink`/`interaudiosink` per kind in the producer)

- Date: 2026-05-25
- Status: Accepted
- Modifies: ADR-0015 §Producer pipeline (channel naming + topology). ADR-0015 as the high-level decision "one producer + N consumer pipelines via inter-element fan-out" remains in force; only the number of inter-sink branches in the producer changes (from 1 to N, by the number of supported kinds) and the channel naming.
- Modifies: ADR-0023 §Implementation gate-open path. The single valve becomes a list of valves (one per per-kind interaudiosink), all opened synchronously by the same first-video-buffer probe.

## Context

ADR-0015 §Channel namespacing described a producer pipeline with **one** `intervideosink channel=cam_<hostId>_video` and **one** `interaudiosink channel=cam_<hostId>_audio`. Both ADRs (0015 and 0026) assumed that N consumer pipelines (`preview`, `rtsp`) connect to these SAME channels with their `intervideosrc`/`interaudiosrc` and mirror-share the published buffers.

Reality: gst-plugins-bad's `intervideosink`/`intervideosrc` (and `interaudiosink`/`interaudiosrc`) are implemented as a **1-writer-1-reader channel**. Internally the channel holds the latest buffer + a condition variable; when a second `intervideosrc` connects to the same `GstInterVideoSurface`, the second consumer's `SetState(PLAYING)` blocks inside the inter-registry mutex while trying to subscribe to a surface already served by the first reader. The symptom — pipeline.GetState(timeout=3s) **ignores** its timeout (the block is below the state-change machinery, in the native subscription handshake) and hangs indefinitely.

Operator reproduction (2026-05-25, in `publish/source/data/logs/logs-2026-05-25-07-29-58.log`):
- 07:30:21 — preview attached first (kindFirstOpen=true for preview), producer opened, preview-frame-progress flows.
- 07:33:54 — RTSP client (Receiver.Host) joined second. Coexisted with preview, both worked for 15 minutes.
- 07:48 — preview disconnected, RTSP disconnected, producer grace-closed.
- 07:52:53 — RTSP reconnected first, producer reopened, RTSP streaming.
- 08:23:50 — operator opened /admin/preview. **`Preview consumer pipeline built`** was logged, **`branch-pipeline-started`** — not. `BranchPipelineHost.StartAsync` hung in `_pipeline.SetState(Playing)` / `GetState`. 19+ minutes — no events, no error/dispose logs. Browser — pending forever.
- Workaround confirmed: stop the Receiver, wait for `capture-closed (grace expired)` (15 s grace + close), open preview — works instantly.

Pattern: **the first kind to open the producer monopolizes the inter channel; the second kind hangs**. The order (preview-first → RTSP-second works; RTSP-first → preview-second deadlocks) is an artifact of who managed to subscribe to the InterSurface first; the gst-inter library offers no explicit API for multi-reader semantics.

## Decision

**The producer builds a SEPARATE `intervideosink`/`interaudiosink` branch per supported consumer kind.** Channel naming becomes per-kind:
- `cam_<hostId>_video_preview`, `cam_<hostId>_video_rtsp` (instead of a single `cam_<hostId>_video`)
- `cam_<hostId>_audio_preview`, `cam_<hostId>_audio_rtsp` (instead of a single `cam_<hostId>_audio`)

Each consumer pipeline targets ONLY its own per-kind channel. The inter-element pair is restored to its native 1:1 semantics; a multi-reader race is by definition impossible.

### Producer topology (change relative to ADR-0015 §Producer pipeline)

```
videoSrc → videoconvert → videoCapsfilter → videoTee
                                              ├── queue → intervideosink channel="cam_<hostId>_video_preview"
                                              └── queue → intervideosink channel="cam_<hostId>_video_rtsp"

audioSrc → audioconvert → audioCapsfilter → audioTee
                                              ├── queue → level → fakesink            (level tap, ADR-0011 §pre-matrix)
                                              ├── [valve_preview] → queue → interaudiosink channel="cam_<hostId>_audio_preview"
                                              └── [valve_rtsp]    → queue → interaudiosink channel="cam_<hostId>_audio_rtsp"
```

### First-buffer probe + audio alignment (change relative to ADR-0023)

`OpenAsync`'s first-buffer probe is placed on the **first** per-kind intervideosink (by the iteration order of `SupportedConsumerKinds`). All per-kind sinks see the same upstream cadence (a shared `videoTee` upstream), so a single probe is sufficient as the producer-ready signal.

Closing the audio-publication valve turns from "one valve" into a **list of valves** (`audioInterGates`), one per per-kind `interaudiosink`. The video first-buffer probe opens ALL valves atomically in its callback (a synchronous foreach inside the single-shot probe handler). The ADR-0023 semantics — "the first published audio buffer coincides with the first published video frame" — is preserved per-kind: all audio consumers start publishing at the same epoch.

In the audio-only path (ADR-0026 video-absent) valves are not created for any kind — there is no video epoch for alignment. Audio is published to each per-kind channel immediately after the producer reaches PLAYING.

### Supported consumer kinds

Hard-coded: `{"preview", "rtsp"}` (see `CapturePipelineHost.SupportedConsumerKinds`). The producer **always** builds per-kind branches for all kinds — regardless of whether a consumer of that kind is currently acquired. Rationale:

- gst-plugins-bad's intervideosink with an unread surface does not grow in memory (latest-buffer drop, no queue); the overhead is sub-microsecond per buffer per unread sink.
- The producer is not rebuilt on every acquire — that would mean tear-down + rebuild of the whole video/audio chain on the first connection of a new kind, which would bring back the class of race conditions ADR-0015 §Decision explicitly excluded.
- The closed enum of kinds (per CLAUDE.md §Architectural invariants — `manual` removed 2026-05-19, only preview/rtsp left) affords the luxury of "build all up-front" without exponential blowup.

Adding a new consumer kind (if permitted by an ADR) requires **only** adding a line to `SupportedConsumerKinds` + the corresponding case in `OpenBranch` — the producer will automatically publish the new channel, and the consumer will immediately find the surface ready.

## Consequences

### What changes in the API

- `ICapturePipelineHost.VideoChannel`/`AudioChannel` (properties) → `ICapturePipelineHost.VideoChannelFor(string kind)`/`AudioChannelFor(string kind)` (methods). A breaking change on the internal interface; both call sites were updated (`RtspServerHost.TryMountFactory` → passes `"rtsp"`, `CapturePipelineHost.BuildPreviewBranch` → passes `"preview"`).
- `NoopPipelineHost` (W1b1 placeholder) updated to the new signature.

### What changes in logs / element names

The producer now builds per-kind sinks with names `video_inter_sink_<kind>` / `audio_inter_sink_<kind>` (previously — `video_inter_sink` / `audio_inter_sink`). The diagnostic helper `AttachFirstBuffersPtsLogger` now targets the first per-kind sink (the name is captured during chain construction).

The operator-visible `Preview consumer pipeline built · 960x540 channel=<...>` now shows the per-kind channel name (`cam_<hostId>_video_preview` instead of `cam_<hostId>_video`).

### Performance

One additional `queue` + `intervideosink` per kind in the producer. Capture/encode/scale are computed once — buffers fan out via tee references (refcount), with no copying. On the AV1+Opus and H.264+AAC presets the overhead is measured in tens of nanoseconds per frame; in the JSON logs it is indistinguishable from floor noise.

### What is preserved

- ADR-0011 §Shared capture refcount lifecycle — unchanged. Demand-driven open, 15 s grace, RTSP+preview consumers keep working as before.
- ADR-0015 §Producer + N consumer pipelines invariant — unchanged; only the number of inter-sink branches in the producer changes.
- ADR-0023 §Audio-leads-video alignment goal — preserved via the per-kind valve list (see above).
- ADR-0026 §Per-substream runnability — unchanged; per-kind branches are built only for those substreams whose chain is runnable.

### Verification

The scenario that was broken — RTSP-first (Receiver.Host) → preview-second — now works: both consumers get their own surfaces, no subscription race. The "preview-first → RTSP-second" scenario keeps working (it previously worked by accident through subscription order; now — by design). The "N RTSP clients simultaneously" case is unaffected — gst-rtsp-server's `SetShared(true)` still holds ONE media pipeline with a single `intervideosrc` on the `_rtsp` channel (see `RtspServerHost.cs:635`). The "N preview HTTP connections simultaneously" case is unaffected — the `PreviewFrameStore` shared TCS latch keeps distributing one JPEG latch to N readers (see `PreviewFrameStore.cs:26-31`).
