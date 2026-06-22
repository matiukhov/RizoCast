# Changelog

All notable changes to RizoCast are recorded here. The project does not yet
publish semantic versions; work is organized by development **phase**, each of
which ships a coherent feature set behind an operator-ratified gate. Entries are
ordered newest-first. Architecture decisions are referenced by ADR number; the
ADRs themselves live in [`docs/adr/`](docs/adr/).

RizoCast is a local two-process media system: **Source.Host** (capture, encode,
RTSP server, local admin UI) and **Receiver.Host** (RTSP ingest, server-side
recording, LL-DASH packaging, WebClient).

## In progress / planned

- **Phase 11 — Virtual USB video device (Windows, video-only) — deferred.** Paused
  at its feasibility gate: the feature appears driverless-feasible but requires a
  one-time elevated COM media-source install plus unconfirmed cross-process frame
  transport, which departs from the portable "double-click" distribution ethos.
  Awaiting an operator re-scope decision. (ADR-0045/0046 planned.)
- **Phase 3 — Operational hardening — deferred.** CI portable publish, Windows
  Service verification, code signing, failure-mode coverage. Partially started.
- **Follow-on workstreams.** Receiver-to-device-mount recording (Receiver ingest
  against per-device RTSP mounts) and an LL-DASH playback rework (DASH packaging
  plus dash.js playback smoothness).

## Phase 10 — Virtual Views / virtual devices — 2026-06-13

Introduced named composite **virtual devices**: a split source pool
(`videoSources[]` / `audioSources[]`) feeds per-device composition — a computed
video grid (1–4 sources per device) plus straight audio channel concatenation —
each exposed as an independent RTSP mount at `/devices/<name>`. Physical sources
are a reusable pool opened exactly once regardless of how many devices consume
them (refcount keyed by source id), with in-process zero-copy raw fan-out,
per-device codec/bitrate/fps, processing (face blur, voice anonymization,
diagnostics) moved to the device output, audio-only and video-only devices, and
graceful degradation when a single source cell fails.
ADR-0042/0043/0044/0057/0058 (plus ADR-0059/0060/0061 shared-clock and
per-device timeline rebase).

## Phase 9 — Desktop / screen capture source — 2026-06-09

Added desktop screen capture as a third video source type (`desktop`):
`d3d11screencapturesrc` capturing at the monitor's native resolution with
operator-set frame rate only, addressed via a visual monitor picker. Video-only —
desktop audio loopback was evaluated and rejected. ADR-0040 (ADR-0041 rejected).

## Phase 8 — External IP camera source — 2026-06-08

Added external IP cameras as a video source via dual-mode RTSP ingest:
**passthrough** (re-payload the camera's encoded RTSP straight to a device mount,
no decode/re-encode, carries video and audio) and **decode-to-raw** (decode into
the producer head for preview, face blur, and overlay). Generalized the video
source type taxonomy (`local-capture` / `ipcamera`) with strict codec policy and
fail-fast on unreachable cameras. ADR-0038/0039.

## Phase 7 — Secure transport (HTTPS / WSS / RTSPS) — 2026-06-03

Added TLS across all transport surfaces: HTTPS and WSS for the admin and
WebClient UIs and RTSPS for the RTSP plane, on a single boot-time listener that
fails fast rather than falling back to plaintext. Certificates are
operator-provided or app-generated (self-signed via a one-toggle admin/WebClient
HTTPS switch), with a unified secure-mode on the Receiver. Authentication remains
disabled (anonymous-over-TLS). ADR-0037/0054/0055.

## Phase 6 — Hardware video encoding — 2026-06-02

Enabled hardware video encoding (NVIDIA NVENC, Intel QSV, Media Foundation) in
the portable bundle, made safe by out-of-process, crash-isolated codec probing so
a native encoder crash never takes down the host. Ships matched CUDA-12
redistributables so portable NVENC works without an operator CUDA install, and
re-enables `mfh264enc`. Landed alongside a native audio-capture rework (real
resampling to a normalized working rate). ADR-0048/0049/0050 (ADR-0053).

## Phase 5 — Audio privacy (voice de-identification) — 2026-06-01

Added an optional voice-anonymization mode on Source: a managed DSP bridge
applies a randomized McAdams formant transform before encoding, so speech stays
intelligible while the speaker's identity is removed. Best-effort (CPU-only, not
forensic-grade), with no trivial inverse, applied everywhere downstream (RTSP,
recording, LL-DASH). ADR-0036.

## Phase 4 — Source confidentiality (face blur) — 2026-05-29

Added an optional best-effort face-blur mode on Source: faces are detected
(YuNet ONNX with a Haar fallback, CPU-only) and blurred before encoding, so the
effect reaches admin preview, RTSP, and downstream Receiver recording and
LL-DASH. ADR-0035.

## Phase 2 — Receiver + LL-DASH — 2026-05-28

Shipped the Receiver media plane: a single shared `rtspsrc` ingest tee'd into two
independent consumers — server-side recording (MKV or fragmented MP4) and
low-latency DASH packaging (chunked CMAF via `cmafmux` per representation plus a
managed MPD writer) — with a React WebClient playing LL-DASH via dash.js. Steady-
state glass-to-glass latency landed in the 2–4 s target window.
ADR-0025/0028/0029/0030/0031/0032/0033.

## Phase 1b — RTSP media plane + shared capture pipeline — 2026-05-17

Brought up the Source media plane: a shared, ref-counted capture pipeline with
tee fan-out and a 15-second grace close, an RTSP server (AV1+Opus and H.264+AAC
presets), MJPEG preview plus audio-level endpoints, and the SourceAdminClient
Preview tab. The Source RTSP/capture flow was fixed as a contract after VLC
validation. ADR-0011/0015/0021/0023.

## Phase 1a — Discovery & configuration via web UI — 2026-05-14

Established the foundation: the Source process boundary, hardware detection and
codec map, file-based configuration, runtime state machine, JSON-Lines logging,
and the SourceAdminClient (Settings and Hardware tabs) — without a media plane.
Operators can run detection, review the catalog and codec map, and save a valid
`source.config.json`. Also established the portable Windows x64 distribution.
ADR-0001 through ADR-0014.
