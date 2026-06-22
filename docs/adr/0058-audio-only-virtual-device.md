# 0058. Audio-only virtual device (0 video iff ≥1 audio)

- Date: 2026-06-12
- Status: Accepted (Phase 10 — W10.12 audio-only virtual devices; operator gate-ratified 2026-06-12 — audio-only + video-only both pull in VLC, audio artifact-free, video lag-free)

## Context

Phase 10 virtual devices ([ADR-0043](0043-inprocess-raw-fanout-composition.md)/[ADR-0044](0044-multi-mount-rtsp-virtual-devices.md), reshaped by [ADR-0057](0057-split-source-pools-per-device-processing.md)) currently require a device to carry **1..4 video sources**. `SourceConfigRunnability.CheckDeviceRunnability` enforces a hard `videoSourceIds.Count is < 1 or > 4` floor, and `DeviceLaunchBuilder` always emits a `compositor` + video encoder + `pay0`-video lane. A device with **only** audio sources (a microphone array, a routing-tone test feed) is therefore unbuildable, even though the producer/capture layer already supports an audio-only source path ([ADR-0026](0026-optional-substream-chains-and-per-substream-runnability.md): a producer is runnable with **≥1 of {video, audio}** substreams, not video-mandatory).

The device layer is thus stricter than the producer layer it composes from, with no architectural reason: the symmetric case — **video-only** (video, no audio) — already works, and `AudioSourceIds` is already documented "may be empty (video-only)". The asymmetry is an accident of the original "a View is a video grid" framing, not a deliberate constraint.

gst-rtsp-server imposes no video requirement either. Its media-factory contract names payloaders `pay0, pay1, …`; each payloader becomes one stream, and the stream's media type (audio/video) is determined by the **element**, not by the name. An audio-only launch string whose first audio payloader is `pay0` therefore produces a perfectly valid audio-only SDP (one `m=audio`, no `m=video`).

> gst-rtsp-server media-factory documentation (fetched 2026-06-12):
> "The description should return a pipeline with payloaders named pay0, pay1, etc.. Each of the payloaders will result in a stream."
> (https://gstreamer.freedesktop.org/documentation/gst-rtsp-server/rtsp-media-factory.html)

### Alternatives considered

- **Keep the 1..4 video floor; require a dummy/black video lane for audio-only devices.** Rejected — a black `videotestsrc` lane wastes a compositor + video encoder per audio-only mount (resource cost) and emits a meaningless video stream RTSP clients must ignore; it also contradicts the [ADR-0026](0026-optional-substream-chains-and-per-substream-runnability.md) producer precedent ("≥1 of {video, audio}", no synthetic-floor padding).
- **A separate "audio device" type distinct from `VirtualDevice`.** Rejected — greenfield ([ADR-0005](0005-no-backward-compatibility-during-greenfield.md)) favours one shape; an audio-only device is structurally a `VirtualDevice` with an empty `VideoSourceIds`, and the mount/recycle/preview machinery is identical save for the skipped video lane.

## Decision

A virtual device admits **0 video sources iff it has ≥1 audio source** — symmetric to the already-valid video-only case. The runnability floor changes from "1..4 video" to **"≥1 of {video, audio}"** (the [ADR-0026](0026-optional-substream-chains-and-per-substream-runnability.md) producer precedent, lifted to the device layer):

- **Video sources: 0..4.** When present (≥1) the count must be **1..4** — the computed-layout floor ([ADR-0057](0057-split-source-pools-per-device-processing.md) (e)) still applies to the video grid. 0 video is valid **only** when audio is present.
- **Audio sources: 0..N.** 0 audio is valid only when video is present (video-only, already supported).
- **0 video AND 0 audio → not runnable** (new token `device.no-sources`): nothing to mount.

When a device has 0 video, its RTSP mount is **audio-only**: `DeviceLaunchBuilder` skips the `compositor`/video-processing/video-encoder lane entirely, and the audio payloaders occupy `pay0..payN-1` (no video `pay0`). Pay numbering is derived: `videoPayBase = VideoSourceIds.Count > 0 ? 1 : 0`, audio track `k → pay<videoPayBase + k>`. The resulting SDP carries one `m=audio` per track and no `m=video` — a valid audio-only RTSP stream (gst-rtsp-server derives the SDP from the payloader elements).

Per-lane encoder-element requirements become **conditional**: a device requires the **video** encoder element only when it carries video, and the **audio** encoder element only when it carries audio (fail-fast `encoder_unavailable` semantics per the carried lane — never silent substitution). This also fixes a latent over-strict check: a video-only device previously wrongly required the audio encoder element.

**Audio-only preview = levels-only.** A device with 0 video has no composited picture, so its preview surface is the levels meter alone (no MJPEG `<img>`). Symmetric to video-only (picture, no levels). The MJPEG preview endpoint, when hit for an audio-only device, fails fast (it has no jpeg appsink to feed).

**Video-only remains valid** (the symmetry this ADR completes): video, no audio, no audio encoder requirement, no levels.

## Consequences

- **Runnability floor relaxes** (`CheckDeviceRunnability`): video `< 1` is no longer an error; `> 4` remains; `device.no-sources` is a new stable token (synced to `docs/error-catalog.md` in the W10.12 docs wave). Per-codec encoder-element checks become conditional on the carried lane — fixing the latent video-only-requires-audio-element bug as a side effect. `DeviceNotRunnable` error code is unchanged (it carries the missing-field tokens).
- **Launch builder skips the video lane** when `VideoSourceIds.Count == 0`: no `compositor`/`videoscale`/video encoder/`pay0`-video; audio takes `pay0`. Video-only and mixed devices are byte-for-byte unchanged (`videoPayBase = 1`, audio still `pay1..`). Resource use scales to the carried lanes (no black-video padding).
- **Computed layout 0-case** ([ADR-0057](0057-split-source-pools-per-device-processing.md) (e)): `VirtualDeviceLayout.ComputedLayout(0)` is now reachable in principle, but audio-only devices never derive video geometry — the launch builder skips the video lane, so the function is not called with 0 in any visible path. Doc updated from "0 structurally invalid" to that semantics.
- **UI** (`SourceAdminClient`, AO.4): device-editor commit guard relaxes to `videoSourceIds.length > 0 || audioSourceIds.length > 0`; the video section (badges, output gear, preview image) is hidden for audio-only; the preview modal mounts the levels meter only.
- **Receiver / LL-DASH consumption of an audio-only mount and WebClient audio-only playback are out of scope** for W10.12 — validated via VLC + recording ffprobe, not WebClient.
- **No new device type, no backward-compatibility surface** ([ADR-0005](0005-no-backward-compatibility-during-greenfield.md)): an audio-only device is a `VirtualDevice` with empty `VideoSourceIds`; the contract type is unchanged (`required IReadOnlyList<string>` already admits an empty list).

## Supersedes / amends

- **Amends [ADR-0043](0043-inprocess-raw-fanout-composition.md) §Decision (composition)** — the composition path is video-optional: 0 video → no compositor, audio channel-concat is the whole device output. Body unchanged (append-only).
- **Amends [ADR-0044](0044-multi-mount-rtsp-virtual-devices.md) §multi-mount** — a device mount may be audio-only (no `m=video`); per-device runnability/recycle/lifecycle are otherwise unchanged. Body unchanged (append-only).
- **Amends [ADR-0057](0057-split-source-pools-per-device-processing.md) (e)** — the "videoSourceIds must be 1..4" runnability rule narrows to "1..4 **when present**; 0 valid iff audio present"; the computed-layout 0-case is reachable only for audio-only devices (no video geometry). Bodies unchanged (append-only).
- **References [ADR-0026](0026-optional-substream-chains-and-per-substream-runnability.md)** as the precedent: the producer is already runnable with ≥1 of {video, audio}; this ADR lifts the same "≥1 of either" floor to the device layer.

## References

- gst-rtsp-server media factory — https://gstreamer.freedesktop.org/documentation/gst-rtsp-server/rtsp-media-factory.html (fetched 2026-06-12): pay0/pay1 = streams; type from element, not name; audio-only SDP valid.
- Detailed plan (source of truth): [docs/phases/phase-10-audio-only-plan.md](../phases/phase-10-audio-only-plan.md) (Wave AO.1).
- [ADR-0026](0026-optional-substream-chains-and-per-substream-runnability.md) — producer "≥1 of {video, audio}" precedent.
- [ADR-0043](0043-inprocess-raw-fanout-composition.md) / [ADR-0044](0044-multi-mount-rtsp-virtual-devices.md) / [ADR-0057](0057-split-source-pools-per-device-processing.md) — Phase 10 device model amended here.
- [ADR-0010](0010-no-config-validation-trust-operator.md) — no save-time validation (runnability is a runtime gate, not validation); [ADR-0005](0005-no-backward-compatibility-during-greenfield.md) — greenfield deletion discipline.
