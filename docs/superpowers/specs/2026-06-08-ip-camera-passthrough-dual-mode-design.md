# Phase 8 re-design — IP camera as a video source (dual-mode)

> Design spec produced by `superpowers:brainstorming` (Step 0 gate of `rizocast-phase-planning`).
> Created 2026-06-08. Supersedes the decode-to-raw-only premise frozen in
> [phase-8.md](../../phases/phase-8.md) / [phase-8-plan.md](../../phases/phase-8-plan.md) (both stale draft).
> Terminal state: feed these decisions into `docs/phases/phase-8-plan.md` via `writing-plans`.

## Problem

Phase 8 was planned as **decode-to-raw + re-encode** ingest for an external RTSP IP camera. On
2026-06-06 the operator pivoted: the camera already emits an encoded RTSP stream, and Source should
**retransmit** it to Receiver (recording + LL-DASH) **without decode/re-encode** — passthrough. The
old phase log and plan are built on the inverted premise (provisional ADR-0039 "decode-to-raw, not
passthrough") and are frozen as reference. The critical-path open question — passthrough-only vs
dual-mode, and how passthrough integrates with the Source RTSP/producer/consumer architecture — is
resolved here before any detailed plan is written.

## Closed decisions (operator-ratified 2026-06-08)

1. **Dual-mode.** Source supports both passthrough and decode-to-raw for an IP camera. Both ship in
   Phase 8 and close on a single gate.
2. **Passthrough carries camera video + audio.** Both RTP streams are republished to Source's RTSP
   mount; Receiver records/packages both.
3. **Strict codec policy.** Passthrough accepts only ADR-0004-compliant codecs (video H.264/AV1,
   audio AAC/Opus). Anything else (H.265, MJPEG, G.711, …) → loud `ip_camera_codec_unsupported`
   (fail-fast). No widening, no recording-only degraded mode.
4. **Integration = Approach A.** Passthrough is a separate RTSP-mount factory that bypasses the
   producer/consumer/inter-channel model entirely; lifecycle comes from gst-rtsp-server's shared
   media. The dual-mode switch is made at mount-factory selection time.
5. **Both paths, single gate.** Phase 8 builds passthrough and decode-to-raw together; the gate
   validates both on a real/simulated camera.

## Rejected alternatives

- **Passthrough-only** (defer decode-to-raw) — rejected: operator wants dual-mode as a shipped
  capability now.
- **Approach B — encoded data through producer inter-channels** — rejected: inter-channels assume
  raw; carrying encoded forces conditional skips in every raw-dependent stage (preview `jpegenc`,
  face-blur, capsfilter) → pervasive branching in `CapturePipelineHost`. Ugly.
- **Approach C — separate `PassthroughPipelineHost`** for shared status/lifecycle — rejected: more
  code than A for marginal benefit; status is already observable from gst-rtsp-server media state.
- **Camera audio in decode mode** (symmetry with passthrough) — rejected for scope: decode-mode
  audio stays local-device/none; decoding camera audio into the producer audio chain balloons
  scope. Deliberate asymmetry, documented in §Audio.

## Architecture

### Config shape (Contracts)

`SourceType` stays a closed enum `{ local-capture, ipcamera }` (room for `desktop` in Phase 9). The
ingest mode lives inside `IpCameraConfig`:

```
SourceType            { local-capture, ipcamera }      // ADR-0038
IpCameraTransport     { tcp }
IpCameraMode          { passthrough, decode }          // ADR-0039
IpCameraConfig {
  url        : string                 // rtsp:// | rtsps://
  username?  : string                 // redacted to *** in logs
  password?  : string                 // redacted to *** in logs
  transport  : IpCameraTransport = tcp
  mode       : IpCameraMode     = passthrough          // default — operator's fresh need, lighter
}
VideoCaptureConfig += { sourceType = local-capture, ipCamera? }
```

`contracts.ts` mirrors. Pre-Phase-8 configs (no `sourceType`) deserialize as `local-capture`
(default), `ipCamera` null.

### Passthrough path (Approach A — separate RTSP-mount factory)

When `sourceType == ipcamera && mode == passthrough`, the Source RTSP mount's media is built by a
custom `GstRTSPMediaFactory` (programmatic bin, **not** a launch string — `rtspsrc` exposes dynamic
pads that cannot be statically linked in a parse-launch):

```
rtspsrc(location, protocols=tcp, user-id, user-pw, latency) → pad-added →
  video pad (encoding-name ∈ {H264, AV1}):
     rtph264depay → h264parse(config-interval=-1) → rtph264pay  name=pay0
     rtpav1depay  → av1parse                       → rtpav1pay   name=pay0
  audio pad (encoding-name ∈ {MPEG4-GENERIC(AAC), OPUS}):
     rtpmp4gdepay → aacparse → rtpmp4gpay  name=pay1
     rtpopusdepay →          → rtpopuspay   name=pay1
```

- **Re-payload, not raw forward** (`depay → parse → pay`): Source emits a fresh SSRC and a correct
  SDP/caps for Receiver; `h264parse config-interval=-1` keeps SPS/PPS in-band so a late-joining
  Receiver `rtspsrc` negotiates caps.
- **Codec gating** happens in `pad-added` by reading the pad's `encoding-name`. Non-policy codec →
  the media build fails → mapped to `ip_camera_codec_unsupported`. Non-video/non-audio pads are left
  unlinked.
- **Demand-driven for free**: gst-rtsp-server shared-media lifecycle opens the camera connection
  when Receiver connects and tears it down when the last client leaves. The producer refcount /
  15 s grace timer is not involved — the producer is not built for a passthrough source.

### Decode-to-raw path (reuse old design)

When `sourceType == ipcamera && mode == decode`, `CaptureSourceFactory.CreateVideo` returns a `Bin`
`rtspsrc → depay → parse → decode → videoscale → videorate → ghost-src-pad` that feeds the existing
producer head (`videoconvert → video_caps → tee`). Producer/consumer/preview/face-blur (ADR-0035)/
overlay/re-encode are unchanged. The load-bearing detail is the dynamic-pad timing: the bin exposes
an unlinked `GhostPad` immediately and calls `SetTarget(decoder.src)` in `pad-added`, so the
producer's synchronous `video_src.Link(videoconvert)` succeeds before the camera pad appears.

### Mount-factory selection

The RTSP mount wiring branches once:
- `ipcamera && passthrough` → new passthrough `GstRTSPMediaFactory`.
- everything else (`local-capture`, `ipcamera && decode`) → existing producer-fed
  `RtspLaunchBuilder` factory; for `ipcamera && decode` the producer's `CaptureSourceFactory`
  supplies the decode bin.

### Audio

- **Passthrough**: camera audio is passed through (pay1, §passthrough path).
- **Decode**: camera audio is **ignored**; audio = local Source device or none (unchanged scope).
  `CaptureSourceFactory.CreateAudio` / `AudioCaptureConfig` untouched in decode mode.

This asymmetry is deliberate (scope control). Symmetry would require an audio-decode branch in the
producer audio chain — out of scope for Phase 8.

### Receiver — no changes

In both modes Source republishes policy-compliant codecs (H.264/AV1 + AAC/Opus), so Receiver sees an
ordinary Source RTSP mount: one shared `rtspsrc` → `tee` → recording + LL-DASH. No Receiver code
changes.

**Known consequence (passthrough only):** DASH segment cadence and keyframe spacing follow the
**camera's GOP**, not the 1.6 s setpoint (ADR-0029) — Source does not drive the camera encoder.
Recording is correct regardless; a large camera GOP grows DASH segments / latency. The startup
keyframe gate (ADR-0033) still applies (the stream starts on the first camera keyframe). Documented
as a known limitation, not a blocker.

### Endpoints / runnability

| Source kind | `/capture/preview` | `/capture/levels` | RTSP mount | runnability requires |
| --- | --- | --- | --- | --- |
| `ipcamera + passthrough` | 409 (no producer) | 409 | works | `url` only |
| `ipcamera + decode` | works (raw) | works (raw) | works | `url` + `format` + `encoder.video.element` |
| `local-capture` | works | works | works | `deviceId` + `format` + `encoder.video.element` |

`CheckVideoRunnability` branches on `SourceType` **and** `mode`.

### UI (SourceAdminClient)

Video-capture section gains a source-type selector (Local / IP camera). For IP camera: URL +
username + password + transport + a **mode toggle (Passthrough / Decode)**. In passthrough the
video-profile block is hidden (the camera dictates the format); in decode it shows a manual format
editor plus the existing preview/privacy toggles. Matches the operator's "UI toggles + app derives
the rest" preference.

### ADRs

- **ADR-0038** — generalized video `SourceType` taxonomy + non-enumerable addressing (URL, not
  deviceId-prefix). Status Proposed → Accepted at gate.
- **ADR-0039** — IP-camera ingest = **dual-mode**: passthrough via a separate RTSP-mount factory
  (default) + optional decode-to-raw. Inverts the prior provisional-0039 "not passthrough" premise
  (no file existed yet — fresh ADR). Status Proposed → Accepted at gate.

## Gate (both paths on a camera)

Passthrough: both RTP streams (video + audio) republished; Receiver recording + DASH valid; codec
facts from camera DESCRIBE; unsupported codec → `ip_camera_codec_unsupported`; unreachable →
`ip_camera_connect_failed` with host alive and no reconnect loop; credentials redacted in logs.
Decode: preview + face-blur + overlay apply to the IP source (proves the raw path). Docs synced
(contracts.md ↔ contracts.ts ↔ C# DTO; hardware-detection "IP not enumerable"; CLAUDE.md
source-flow sanctioned-change note); 2 ADRs Accepted; `dotnet build` 0/0 + `npm run build` green.

## Verification discipline

Unit tests are not written (operator directive — Source feature work). Verification per block =
`dotnet build` 0/0 + `npm run build` + integration suite (where Source behavior is touched) +
operator host-smoke on a real/simulated RTSP camera + operator gate.
