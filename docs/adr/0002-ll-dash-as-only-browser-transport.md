# 0002. LL-DASH as the sole browser transport

- Date: 2026-05-13
- Status: Accepted

## Context

Browser delivery options:
1. WebRTC — sub-second latency, but per-viewer signaling, ICE/TURN, SDP munging, a large surface area.
2. HLS — broad support, but 6–20 s latency even in LL-HLS.
3. LL-DASH (CMAF, chunked fMP4) — 2–4 s latency achievable via `dashsink2`, a single MPD shared between viewers.

Initial use cases do not require sub-second latency. WebRTC would introduce operational complexity without clear demand.

## Decision

LL-DASH via `dashsink2` is the sole browser transport. Target end-to-end latency 2–4 s. The MPD and segments are served by Kestrel from `wwwroot/dash`.

## Consequences

- WebRTC code, DTOs, and endpoints are fully removed from the design.
- dash.js 5.1 on the client with `lowLatencyEnabled: true`, `liveCatchup`, CMAF profile.
- Single-flight DASH branch — shared between viewers over HTTP.
- `maxViewers` advisory cap; hard limits — Kestrel connection limits (Open Issue).
- Safe path Source → browser: only Receiver-side packaging, no transcoding.
- Safari AV1 — client responsibility (Open Issue in the TDD).

See TDD §Summary, §Stack & Dependencies, §Data Flow & Logic.
