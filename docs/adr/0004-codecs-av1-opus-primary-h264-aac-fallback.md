# 0004. Codec presets: AV1+Opus primary, H.264+AAC fallback

- Date: 2026-05-13
- Status: Accepted

## Context

The Source emits one codec set at a time — the Receiver does not transcode. The choice:
- AV1: best quality/bit, nv/qsv/svt hardware encoders available, browser support growing; AV1 RTP packetization (`rtpav1pay`/`depay`) historically draft (TDD Open Issue).
- H.264: universal compatibility, low-risk encoders, all working.
- VP9 / HEVC — rejected (HEVC licensing, VP9 hardware encoder scarcity on Windows).
- Opus — modern, low-latency, mandatory for the WebRTC ecosystem (also compatible with DASH).
- AAC — ubiquitous, slightly higher latency, needed for the legacy/Safari fallback path.

Silent codec substitution when an encoder is unavailable is prohibited — it breaks the predictability of the media flow.

## Decision

Two fixed presets, the operator selects in config:
- `av1-opus` — primary. AV1 video, Opus audio.
- `h264-aac` — fallback. H.264 video, AAC audio.

The selected encoder element must be present in the current codec map. Otherwise `encoder_unavailable` on runtime start.

## Consequences

- The codec map contains an availability flag for each encoder element (nv/qsv/svt/x264, opusenc, avenc_aac, ...).
- Mixed presets (e.g. AV1+AAC) are prohibited — this simplifies the Receiver branch matrix.
- AV1 stability is re-validated in the Phase 1b VLC gate; if `rtpav1pay`/`depay` are unstable — the default switches to H.264+AAC (Open Issue in the TDD).
- Browser Safari may not play AV1 — client responsibility.

See TDD §Stack & Dependencies, §High-Level Design, [error-catalog.md](../error-catalog.md) `encoder_unavailable`.
