# 0003. A single shared `rtspsrc` + `tee` fan-out on the Receiver

- Date: 2026-05-13
- Status: Accepted

## Context

The Receiver has two consumers of the RTSP stream: server-side recording and LL-DASH packaging. Options:
1. Per-branch `rtspsrc` — each branch opens its own RTSP session. Simple isolation, but duplicated network/CPU, two different media states, potential TS desynchronization.
2. Per-viewer ingest — a separate RTSP session per viewer. Does not scale, throws hardware pressure.
3. Shared `rtspsrc` + `tee` — one RTSP connection, fan-out via GStreamer.

## Decision

On the Receiver there is one managed consumer pipeline. One `rtspsrc name=src`. After the depay/parser stages — `tee` + per-branch `queue` for isolation. Branches: `recording` and `dash`. Per-branch `rtspsrc` is prohibited.

## Consequences

- Media facts (codec, payload type, channel count, AV1/H.264 profile, Opus mapping, AAC config) are determined once from SDP/RTP caps and shared between branches.
- Recording and LL-DASH are independent consumers of one connection (see ADR-0007).
- A branch failure (e.g. dash) does not bring down ingest; the runtime may remain degraded.
- Backpressure: recording can NOT drop buffers (overflow → fail), LL-DASH can drop oldest live buffers.
- Reconnect logic is prohibited — fail fast on RTSP disconnect.

See TDD §Component Deep Dive `RizoCast.MediaCore.Receiver`, §Edge Cases & Nuances.
