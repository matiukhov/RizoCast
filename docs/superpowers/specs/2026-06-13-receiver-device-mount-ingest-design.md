# Receiver ↔ device-mount ingest — Design Spec

> Post-Phase-10 follow-on workstream. Source-side Phase 10 (closed 2026-06-13) replaced the single
> `/live` RTSP mount with per-device multi-mounts `rtsp://<source>:8554/devices/<name>` (ADR-0044).
> Gate criterion 3's "audio reaches Receiver recording/DASH when Receiver targets the device mount"
> was deferred to this workstream. **Receiver-side only.**
>
> Created 2026-06-13 (brainstorming). Next: `rizocast-phase-planning` (writing-plans) → detailed plan.

## Problem & key finding

The operator reported the Receiver "can't work with the new device mounts." A read-only investigation
(code-explorer, 2026-06-13) established that the **Receiver ingest pipeline is already device-mount-capable**:

- **Mount is config-driven.** `SourceLinkConfig.BuildRtspUrl()` builds `rtsp[s]://{Host}:{RtspPort}{MountPoint}`;
  `MountPoint` is a plain config field passed to `rtspsrc location` (`RtspIngestPipeline.ConfigureRtspsrc`,
  ~line 366). No `/live` is hardcoded in the pipeline. Pointing `source.mountPoint = "/devices/<name>"` is
  mechanically sufficient to ingest a device mount.
- **Multi-track audio already works.** `rtspsrc` `pad-added` (`RtspIngestPipeline.HandlePadAddedLocked`,
  serialised by `_padAddedGate`) calls `BranchManager.AttachStreamAsync` once per pad — video `pay0` + every
  audio `pay1..payN`. `RecordingBranch.AttachStream` calls `mux.RequestPadSimple("audio_%u")` per audio pad
  (matroskamux/mp4mux accept N audio inputs); `DashBranch.AttachStream` makes one `cmafmux→appsink` per stream
  with audio rep ids `a0,a1,…` → N MPD AdaptationSets. This path predates Phase 10 (built for the retired
  AudioLayout NxC) and survived intact. Audio-only mounts (ADR-0058, no video pad) are handled by the
  `_allPadsKnown` self-latch in `BranchManager.NotifyAllPadsAttachedAsync`.
- **Control-vs-media-plane respected.** Media facts (`MediaFactsDetector`) come only from RTSP DESCRIBE/RTP
  caps. `LiveSnapshot` carries no audio shape (WebClient derives audio topology from the DASH MPD). No dangling
  `audioLayout` plumbing in Receiver code.

**So this is NOT a media-plane rework.** The real gaps are: (1) device discovery is not surfaced to the
WebClient; (2) the first-run default `MountPoint = "/live"` is stale (Source no longer serves it); (3) the
WebClient AudioMixer does not yet visualize the device's N audio tracks per-track.

## Scope (ratified with operator 2026-06-13)

- **Single-device-at-a-time.** The Receiver targets ONE device mount per `runtime/start` (as it did for `/live`).
  Multi-device parallel ingest is explicitly OUT of scope (a separate, larger phase if ever needed).
- **Device picker = dropdown via proxied `/api/devices`** (not free-text).
- **AudioMixer per-track visualization IN scope** (read audio AdaptationSets from the DASH MPD).
- **Default mount = auto-fill first runnable device** (drop the stale `/live` default).
- **Recording + DASH ingest code unchanged** — already multi-track-capable; verification only.
- **No transcoding (remux-only)** — unchanged invariant.

## Architecture / data flow

1. **Receiver Source-proxy gains device discovery.** New route `GET /api/source/devices` forwards to Source
   `GET /api/devices`, returning `DeviceListResponse` (each entry: device name, mount path, runnable flag).
   This is **control-plane** (selection metadata, not media facts) — the existing Source-proxy precedent
   (`/source/config`, `/source/runtime/status`, `/source/capture/catalog`). Requires: new route in
   `SourceProxyEndpoints`, `GetDevicesAsync` on `SourceApiProxyClient`, `DeviceListResponse`/`DeviceListEntry`
   registration in `RizoCastJsonContext`.
2. **WebClient Settings device picker.** Replace the free-text `source.mountPoint` input with a `<select>`
   populated from the proxied device list (label = name; value = mount path; runnable=false → disabled option).
   Selecting a device sets `source.mountPoint = "/devices/<name>"`. When the current `mountPoint` is empty or
   does not resolve to a listed device, the picker auto-selects the first runnable device.
3. **Default mount.** `ReceiverConfigDefaults.FirstRun()` seeds `MountPoint = ""` (was `/live`); the picker's
   auto-select fills it. An empty mount at `runtime/start` fails fast with the existing connect error (no silent
   connect to a non-existent mount).
4. **AudioMixer per-track.** The WebClient reads the audio AdaptationSets from the DASH MPD (dash.js exposes
   tracks) and renders per-track levels/labels + track selection. Media-plane (MPD), not Source API.
5. **Recording + DASH.** Unchanged. Verified end-to-end against a device mount: recording ffprobe-clean
   (H.264/AV1 video + N audio tracks), LL-DASH MPD with 1 video + N audio AdaptationSets playing in the browser.

## Waves

| Wave | Title | Acceptance (distinct from gate) |
| --- | --- | --- |
| W1 | Receiver Source-proxy device discovery | `GET /api/source/devices` returns the Source device list (name/mount/runnable); typed client + JSON ctx; build 0/0 |
| W2 | WebClient Settings device picker + default-mount fix | dropdown lists devices, selection sets `/devices/<name>`, empty/unresolved auto-selects first runnable; `ReceiverConfigDefaults` mount empty; tsc + vite green |
| W3 | WebClient AudioMixer per-track audio | AudioMixer reads N audio AdaptationSets from MPD → per-track levels/labels + selection; tsc + vite green |
| W4 | End-to-end host-smoke + docs/gate | operator: Receiver targets a device mount → recording ffprobe `probe_score=100` (video + N audio) + LL-DASH plays in browser (multi-audio); docs synced |

Each wave ends build 0/0 (+ existing IT regression where Source-touching — here mostly Receiver/WebClient).
**No unit tests** (operator directive). W4 = operator host-smoke gate.

## Out of scope

- Multi-device parallel ingest on the Receiver (one rtspsrc per mount). Separate phase if needed.
- Any Source-side change (Phase 10 closed; device mounts are the contract).
- Transcoding / re-encode on the Receiver (remux-only invariant).
- Changing the recording mux or DASH cmafmux/MpdWriter logic (already N-audio-capable).

## Key files (from code-explorer 2026-06-13)

- `src/RizoCast.Receiver/Api/SourceProxyEndpoints.cs` — add `GET /source/devices` route (W1).
- `src/RizoCast.Receiver/SourceProxy/SourceApiProxyClient.cs` — add `GetDevicesAsync` (W1).
- `src/RizoCast.Contracts/Source/SourcePoolApi.cs` — `DeviceListResponse`/`DeviceListEntry` (MountPath present); register in `RizoCastJsonContext` (W1).
- `src/RizoCast.Receiver/Config/ReceiverConfigDefaults.cs:52` — `MountPoint = "/live"` → `""` (W2).
- `clients/WebClient/src/pages/Settings/SettingsPage.tsx:222-228` — free-text mount → dropdown (W2).
- `clients/WebClient/src/.../AudioMixer.tsx` — per-track audio from MPD AdaptationSets (W3).
- `src/RizoCast.Contracts/Receiver/ReceiverConfig.cs:76-111` — `SourceLinkConfig`/`BuildRtspUrl` (reference; unchanged).
- Ingest (reference, unchanged): `src/RizoCast.MediaCore.Receiver/Ingest/RtspIngestPipeline.cs`,
  `.../Branching/BranchManager.cs`, `.../Recording/RecordingBranch.cs`, `.../Dash/DashBranch.cs`, `.../Dash/MpdWriter.cs`.

## Assumptions / closed open questions

- **OQ — single vs multi-device** → single-device-at-a-time (operator 2026-06-13).
- **OQ — picker mechanism** → dropdown via proxied `/api/devices` (operator).
- **OQ — AudioMixer N-track** → per-track visualization in scope (operator).
- **OQ — default mount** → auto-fill first runnable; `ReceiverConfigDefaults` mount empty (operator).
- **Assumption** — recording mux + DASH MpdWriter need no change (code-explorer: N-audio already handled). W4 verifies.
- **Assumption** — `GET /api/devices` on Source returns runnable flag per device (code-explorer: `DeviceListEntry` has mount + the device runnability is computable). The planner confirms the exact response shape in W1 research.
