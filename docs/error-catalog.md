# Error Catalog — Source slice

> Tier 2 reference. Parent TDD §RizoCast.Contracts. Each error code here is the value of the `code` field in an error response. Receiver-specific codes are added in Phase 2.

## Error response shape

All API errors are returned as JSON of the same shape:

```json
{
  "code": "encoder_unavailable",
  "message": "encoder element 'nvav1enc' is not present in the current codec map",
  "details": {
    "element": "nvav1enc",
    "preset": "av1-opus"
  },
  "traceId": "0HMVS9QO0R8U3:00000001"
}
```

- `code` — snake_case, stable, machine-readable.
- `message` — human-readable, English, no secrets.
- `details` — optional, structured context (fields depend on the code).
- `traceId` — ASP.NET Core trace id for cross-reference with logs.

## Principles

- **Fail fast.** No automatic retry/recover. An error → `failed` state or a 4xx response.
- **One code — one cause.** Do not reuse a code for different conditions.
- **No backward compatibility.** Renaming a code is a breaking change; old names are removed.
- **HTTP status is a consequence of the category**, not a standalone signal. Clients should look at `code`.

## Catalog (Source slice)

| Code | HTTP | Emit layer | Condition | Recovery hint |
| --- | --- | --- | --- | --- |
| `config_not_runnable` | 409 | Runtime | Config is saved, but a **substream is not runnable** (placeholders, no capture device, no encoder selected for that substream). Runtime preflight, not save-time validation. `details.substream` — `"video"` or `"audio"` (per [ADR-0026](adr/0026-optional-substream-chains-and-per-substream-runnability.md): preview MJPEG requires video, levels — audio, RTSP factory requires at least one). `details.missingFields` — array of dotted JSON paths of that substream's fields that block runnability (e.g. `["sources[mic].audioFormat","encoder.audio.element"]`). The single check is `RizoCast.Contracts.Source.SourceConfigRunnability` (`CheckVideoRunnability`/`CheckAudioRunnability`/`CheckRunnability`). Emitted by `GET /api/capture/preview` (video), `GET /api/capture/levels` (audio), and `RtspServerHost.TryMountFactory` (IsAnyRunnable — defer factory mount until at least one substream is runnable). | Fill in the missing fields in the Settings UI; SourceAdminClient parses `details.substream` to highlight the correct section. |
| `config_write_locked` | 409 | Config store | A write attempt in `starting`/`running`/`stopping`. Runtime-state gate, not validation. | Wait for `idle` or `failed`. |
| `encoder_unavailable` | 409 | Runtime | The selected `encoder.video.element` or `encoder.audio.element` is absent from the current codec map or is `available: false`. | `POST /api/capture/reprobe` or select a different encoder. |
| `encoder_preset_mismatch` | 409 | Runtime | `encoder.video.element` is incompatible with `encoder.preset` (e.g. `nvh264enc` with `preset="av1-opus"`). | Select a compatible element or change the preset. |
| `capture_device_missing` | 409 | Runtime | `sources[].deviceId` (local-capture / mic pool source) is not found in the hardware map. | `reprobe` or change the device. |
| `capture_open_failed` | 500 | MediaCore | Hardware open failed (in use, driver error, hotplug gone). | Release the device, check the drivers, retry manually. |
| `pipeline_build_failed` | 500 | MediaCore | gstreamer-sharp returned an error on `gst_parse_launch` / link / state change. | See `details.gstreamerError` and the logs. |
| `rtsp_server_start_failed` | 500 | MediaCore | `gst-rtsp-server-sharp` failed to bind the mount point. | Check port, mount, permissions. |
| `hardware_detection_busy` | 409 | Hardware detection | A conflicting operation during detection. | Wait for completion via `GET /api/capture/hardware-detection/status`. |
| `hardware_detection_failed` | 500 | Hardware detection | Detection itself crashed. | Restart `POST /api/capture/hardware-detection/rebuild`. |
| `runtime_invalid_transition` | 409 | Runtime state | An invalid transition (e.g. `start` from `running`). | See [runtime-states.md](runtime-states.md). |
| `runtime_already_running` | 409 | Runtime | `POST /api/runtime/start` when the state is already `running`. | `stop` first. |
| `runtime_not_running` | 409 | Runtime | `POST /api/runtime/stop` when the state is `idle`. | — |
| `auth_credentials_missing` | 409 | RTSP | Emitted at RTSP server bind when `rtsp.credentials.mode == "basic"` but the username and/or password is empty. Runtime fail-fast — ADR-0010 leaves save-time unvalidated (ADR-0071). | Fill in both the username and password for basic auth. |
| `encoder_param_invalid` | 500 | MediaCore | An encoder/payloader numeric parameter is invalid (e.g. a zero frame-rate denominator → undefined GOP). `details` points to the offending parameter. | Fix the config. |
| `internal_error` | 500 | Any | An unexpected exception. Must be accompanied by a full stack trace in the log. | Bug; report with `traceId`. |

## Reserved for Phase 1b

To be added when MediaCore.Source appears:

- `gst_plugin_missing` — a mandatory GStreamer plugin is absent from the runtime.
- `rtp_pay_missing` — `rtpav1pay`/`rtph264pay` etc. is unavailable.

## Catalog — Receiver slice (Phase 2 W2.1+)

Receiver-side error codes. Added 2026-05-18 at W2.1 close together with the `RizoCast.Contracts/Errors/ErrorCodes.cs` Phase 2 block. Emit layers:
- **Receiver / proxy** — `SourceApiProxyClient` (HttpClient against Source's API) and `/api/source/*` endpoint handlers.
- **Receiver runtime** — preflight checks before `runtime/start` accepts (W2.4 wires).
- **Receiver MediaCore** — `RizoCast.MediaCore.Receiver.*` (RTSP ingest in W2.2, recording + LL-DASH branches in W2.3).

| Code | HTTP | Emit layer | Condition | Recovery hint |
| --- | --- | --- | --- | --- |
| `source_unreachable` | 502 | Receiver / Source-API proxy | `SourceApiProxyClient` failed: TCP refused/timeout/DNS, or Source returned 5xx, or the Polly resilience pipeline timed out/broke the circuit. | Bring Source up; operator-driven restart per ADR-0003 (no auto-retry). |
| `source_runtime_failed` | 4xx (proxied) | Receiver / Source-API proxy | Source returned 4xx (e.g. 409 `config_write_locked`, 409 `runtime_already_running`, 409 `encoder_unavailable`). Receiver re-emits with this code + the original status; the underlying Source code is in the operator logs / `/api/source/runtime/status`. | Depends on the Source-side reason — the operator checks the Source logs. |
| `rtsp_connect_failed` | 500 | Receiver MediaCore | `rtspsrc` failed to connect to the RTSP URL built from `source.host`/`source.rtspPort` + the `/devices/<name>` mount resolved live from `deviceName` (scheme `rtsp`/`rtsps` derived from secure-mode, ADR-0055) — TCP refused, host unreachable, malformed URL, or a secure-mode/Source-scheme mismatch (plaintext client → RTSPS listener or vice versa). | Check that the Source RTSP server is bound + reachable; verify the Receiver secure-mode matches Source's TLS posture. |
| `rtsp_describe_failed` | 500 | Receiver MediaCore | RTSP `DESCRIBE` succeeded transport-wise but yielded no usable SDP (empty media section, unsupported transport). | Check Source's RTSP server logs. |
| `rtsp_stream_timeout` | 500 | Receiver MediaCore | `rtspsrc` emitted `GstRTSPSrcTimeout` — Source stopped sending RTP within the configured `tcp-timeout` (3s default). | Investigate the Source-side encoder stall; operator-triggered `runtime/restart`. |
| `rtsp_unexpected_eos` | 500 | Receiver MediaCore | `rtspsrc` emitted EOS while the runtime expected a live stream. | Same as `rtsp_stream_timeout`. |
| `media_facts_unsupported` | 500 | Receiver MediaCore | RTP caps surfaced an `encoding-name` the depay/parse path does not support (outside `{H264, AV1, OPUS, MPEG4-GENERIC}`). | Change Source's encoder preset to a supported pair. |
| `recording_root_missing` | 409 | Receiver runtime preflight | `recording.root` does not exist under `wwwroot/` and could not be created. | Fix permissions or create the directory manually. |
| `recording_disk_full` | 500 | Receiver MediaCore | `filesink` reported `ENOSPC`. | Free disk space; restart. |
| `recording_overflow` | 500 | Receiver MediaCore | The recording branch queue overflowed (the muxer/disk can't keep up). Recording **cannot** drop buffers (CLAUDE.md §Startup gates) — overflow is a hard failure. | Faster storage or reduce bitrate. |
| `recording_container_unsupported` | 409 | Receiver runtime preflight | A `recording.container` value the muxer factory cannot map (the closed enum makes this code unreachable today, but it is reserved for future extensions). | Pick a supported container. |
| `dash_root_missing` | 409 | Receiver runtime preflight | `dash.root` does not exist under `wwwroot/` and could not be created. | Symmetric to `recording_root_missing`. |
| `dash_branch_failed` | 500 | Receiver MediaCore | `cmafmux` emitted a bus error (init segment malformed, fragment alignment failure). | Verify Source's encoder output via a VLC pull from `rtsp://<source>`; reset the Source pipeline. |
| `no_usable_branch` | 409 | Receiver runtime preflight | Both `recording.enabled` and `dash.enabled` are false. | Enable at least one branch. |
| `branch_startup_timeout` | 500 | Receiver MediaCore | A branch (recording or LL-DASH) failed to reach `PLAYING` within the startup deadline. | Inspect the bus errors of the failing branch in the file log. |
| `device_name_required` | 400 | Receiver runtime | `POST /api/runtime/start` (and `/restart`) was accepted without `RuntimeStartRequest.deviceName` (body missing/empty or `deviceName` blank). The Receiver resolves the device→mount live at start, so the name is mandatory — there is no stored mount fallback. | Send a body `{ "deviceName": "<virtual device name>" }`. |
| `device_not_found` | 404 | Receiver runtime | `deviceName` matches none of the configured Source devices in `GET /api/devices` (fetched at start; control plane, [ADR-0044](adr/0044-multi-mount-rtsp-virtual-devices.md)). Mirror of the Source-side `device_not_found` (§Virtual devices) — surfaced on Receiver start instead of the Source preview path. | Create the device on Source or pick an existing name. |
| `device_not_runnable` | 409 | Receiver runtime | The resolved Source device exists but is not runnable (`runnable:false` in `GET /api/devices` — unresolved/wrong-kind sources or both lanes empty). Standard Receiver envelope `{ code, message, traceId }` — **no structural `details`** (as with all other Receiver runtime errors); the reasons (unresolved-source reasons) are folded into a human-readable `message`. Same condition as the Source preview/levels path (§Virtual devices) — now also gates Receiver start; **but** structured `details.missingFields` is carried only by the Source preview/levels path, not Receiver start. | Fill in the device's sources on Source, then retry start. |

## Catalog — TLS slice (Phase 7 W7.4+)

Secure-transport error codes. Added 2026-06-03 at W7.4 together with the `RizoCast.Contracts/Errors/ErrorCodes.cs` Phase 7 block. All three are **fail-fast** paths ([ADR-0037](adr/0037-tls-for-http-ws-rtsp-surfaces.md)): TLS misconfiguration never degrades into silent plaintext (parity with the `encoder_unavailable` posture). Emit layers:
- **Hosting / MediaCore (boot)** — Kestrel cert load (Source + Receiver) or Source RTSP `g_tls_certificate_new_from_pem`.
- **Receiver MediaCore** — `rtspsrc` TLS handshake against the Source RTSPS endpoint.
- **Receiver / proxy** — `SourceApiProxyClient` TLS validation against the Source `https://` API.

| Code | HTTP | Emit layer | Condition | Recovery hint |
| --- | --- | --- | --- | --- |
| `tls_cert_load_failed` | 500 | Hosting / MediaCore (boot) | Boot-time cert load/parse/password failure — Kestrel PFX/PEM load (Source + Receiver) OR Source RTSP `g_tls_certificate_new_from_pem`. The host crashes loudly; it does **not** fall back to plaintext ([ADR-0037](adr/0037-tls-for-http-ws-rtsp-surfaces.md)). | Fix `certificatePath`/`keyPath`/`password`, then restart (certs are boot-only). |
| `rtsps_handshake_failed` | 500 | Receiver MediaCore | `rtspsrc` TLS handshake against the Source RTSPS endpoint failed (server cert untrusted/expired/hostname mismatch). Ingest faults, no silent downgrade. | Trust/renew the operator-provisioned Source cert on Receiver. |
| `tls_trust_failed` | 502 | Receiver / Source-API proxy | `SourceApiProxyClient` TLS validation against the Source `https://` API failed (untrusted/expired/mismatched cert). Distinct from `source_unreachable` (transport reachability). | Pin/trust the operator-provisioned Source cert on Receiver. |
| `tls_provision_failed` | 500 | Source API | `POST /api/tls/provision` ([ADR-0054](adr/0054-https-toggle-admin-app-generated-self-signed-cert.md)) failed to generate/write the app-generated self-signed cert behind the admin HTTPS toggle (RSA/cert build error or PEM file write failed). Provisioning is explicit, writes cert FILES only — it does **not** persist config (ADR-0010). Fail-fast: never a half-written cert. | Check the writability of `data/certs/` + free disk space, then retry the toggle. |

## IP camera

Phase 8 IP-camera ingest error codes ([ADR-0038](adr/0038-generalized-video-sourcetype-taxonomy.md)/[ADR-0039](adr/0039-ip-camera-ingest-dual-mode.md)). Declared in `ErrorCodes.cs` (Block A3), emitted at mount/probe (passthrough) and producer-open (decode). **Both are soft-fail-via-log, with no separate status-error field in the API response** — parity with how `encoder_unavailable` surfaces in `RtspServerHost.TryMountFactory` (log `state:` + the factory is NOT mounted → RTSP 404; the host stays alive). **NO reconnect / retry loop** (CLAUDE.md §Fail fast). Surface per mode:
- **Passthrough** — `TryMountFactory` logs with a structural `state:"ip_camera_connect_failed"` / `"ip_camera_codec_unsupported"` and returns `false` → the factory is not mounted → RTSP `DESCRIBE` 404.
- **Decode** — failure manifests as a producer-open failure: `BuildIpCameraDecodeSource` builds `rtspsrc→depay→parse→decode→raw`; unreachable camera / unsupported codec → no first buffer → producer first-buffer probe timeout on `AcquireAsync` → the same failed-runtime path as local capture (see [runtime-states.md](runtime-states.md)).

| Code | HTTP | Emit layer | Condition | Recovery hint |
| --- | --- | --- | --- | --- |
| `ip_camera_connect_failed` | 500 | Source MediaCore (mount/probe · producer-open) | `rtspsrc`/DESCRIBE-probe failed to connect to `sources[].ipCamera.url` (ipcamera-kind pool source) — host unreachable, connection refused, RTSP auth rejected, or TLS handshake fail on an `rtsps://` URL. Not save-time validation (ADR-0010) — surfaced at mount/probe (passthrough) or producer-open first-buffer timeout (decode). The host stays alive, the factory is not mounted (passthrough) / producer-open fails (decode); **no reconnect-loop**. | Check the URL/credentials and the camera's reachability; re-save the config. |
| `ip_camera_codec_unsupported` | 500 | Source MediaCore (mount/probe · producer-open) | The camera's RTSP `DESCRIBE` announced a codec outside policy — **video** not H.264/AV1 (passthrough: no matching `rtp*pay`; decode: no matching decoder) or **audio** not AAC/Opus (passthrough). The codec facts come from the camera, not from config (CLAUDE.md §Control vs media plane). Applies in **both** modes. Silent substitution / recording-only fallback are prohibited. | Reconfigure the camera to a policy codec (video H.264/AV1, audio AAC/Opus). |

## Desktop capture

Phase 9 desktop / screen-capture source ([ADR-0040](adr/0040-windows-screen-capture-element-and-addressing.md)). Declared in `ErrorCodes.cs` (Block A3), emitted at producer-open / runtime-start. A **fail-fast** path (parity with `encoder_unavailable`): the capture factory throws an `InvalidOperationException` naming `gstd3d11.dll`, with **no** soft retry / fallback. Not save-time validation (ADR-0010) — surfaced only when an attempt is made to open the producer.

| Code | HTTP | Emit layer | Condition | Recovery hint |
| --- | --- | --- | --- | --- |
| `desktop_capture_unavailable` | 500 | Source MediaCore (producer-open · runtime-start) | `d3d11screencapturesrc` is absent from the runtime bundle (no `gstd3d11.dll`) **or** `sources[desktop].desktop.monitorIndex` is out-of-range (no such monitor). The `desktop` source is **not enumerable** ([hardware-detection.md](hardware-detection.md)) — the operator enters the monitor index manually, and validity is checked on open, not on save (ADR-0010). Fail-fast, no reconnect/fallback. | Install the d3d11 plugin in the bundle; pick a valid monitor index. |

## Virtual devices

Phase 10 virtual-device codes ([ADR-0042](adr/0042-multi-source-capture-pool.md)/[ADR-0043](adr/0043-inprocess-raw-fanout-composition.md)/[ADR-0044](adr/0044-multi-mount-rtsp-virtual-devices.md); shape reworked [ADR-0057](adr/0057-split-source-pools-per-device-processing.md), audio-only [ADR-0058](adr/0058-audio-only-virtual-device.md)). Declared in `ErrorCodes.cs`; surfaced at device mount / composition. The source of truth for the structural checks is `SourceConfigRunnability.CheckDeviceRunnability` (current tokens after the ADR-0057 ordered-source-ids rework: `device.no-sources` — both lanes empty, 0 video AND 0 audio → nothing to mount (ADR-0058); `videoSources.count=<n>` — `videoSourceIds` present but > 4 (0 is **no longer** an error — audio-only, ADR-0058); `video[<i>].sourceId=<id>` — entry i does not resolve in `videoSources[]`; `video[<i>].source-not-runnable=<id>` — resolves, but the source is not runnable; `audio[<id>]` — `audioSourceIds` entry does not resolve in `audioSources[]`; `audio[<id>].not-runnable`; `encoder.<codec>.element` — the node-global element for a carried lane is empty (`encoder_unavailable` semantics; the check is conditional on the lane's presence — ADR-0058). Floor = **≥1 of {video, audio}**; video 1..4 when present). Not save-time validation (ADR-0010 — runnability is a runtime gate). **Fail-fast, never silent-drop** (CLAUDE.md §Fail fast).

| Code | HTTP | Emit layer | Condition | Recovery hint |
| --- | --- | --- | --- | --- |
| `view_source_unresolved` | 409/500 | Source | A `VirtualDevice` references a pool source id (`videoSourceIds[]` or `audioSourceIds[]`) that **does not resolve** in the corresponding pool (`videoSources[]` / `audioSources[]`, ADR-0057 (a)). Surfaced by `CheckDeviceRunnability` at device mount; loud, not silent-drop. | Fix the device's source references or add the missing pool source. |
| `device_not_runnable` | 409/500 | Source | A `VirtualDevice` cannot mount: a structural rule is violated (`device.no-sources` — both lanes empty; `videoSources.count` > 4) **or** a constituent pool source resolves but is itself not runnable (no deviceId/format/url), **or** the node-global encoder element of a carried lane is empty. Floor = ≥1 of {video, audio}; video 1..4 when present; 0 video iff ≥1 audio (audio-only, ADR-0058). Companion `view_source_unresolved` for "resolves but cannot start". Surfaced by `CheckDeviceRunnability`. **As of W10.9 I3** it also 409-gates both device-scoped diagnostic endpoints `GET /api/devices/{name}/preview|levels` ([ADR-0057](adr/0057-split-source-pools-per-device-processing.md) (d)) — the envelope carries `details.missingFields`. **The same code is re-emitted Receiver-side** (§Receiver slice) when `POST /api/runtime/start` resolves a `deviceName` to a non-runnable device. | Fill in the source's capture config, add the missing lane, or pick an encoder element. |
| `device_mount_conflict` | 500 | Source RTSP | Two `VirtualDevice`s claim the same mount segment (`name` → `/devices/<name>`), so the second factory cannot be added to the RTSP mount-point table. Fail-fast at mount, no silent last-writer-wins. | Give each device a unique name. |
| `device_not_found` | 404 | Source | W10.9 I3 ([ADR-0057](adr/0057-split-source-pools-per-device-processing.md) (d)): `GET /api/devices/{name}/preview` / `GET /api/devices/{name}/levels` with a `name` matching no configured `VirtualDevice` (Ordinal match). Mirrors the RTSP-mount 404-until-fixed posture. **The same code is re-emitted Receiver-side** (§Receiver slice) when `POST /api/runtime/start` resolves an unknown `deviceName` against `GET /api/devices`. | Create the device or fix the URL. |
| `device_video_absent` | 409 | Source | W10.12 ([ADR-0058](adr/0058-audio-only-virtual-device.md)): `GET /api/devices/{name}/preview` (MJPEG) called on an **audio-only** `VirtualDevice` (0 video sources — valid iff ≥1 audio). Such a device composites no video canvas → no MJPEG; its preview = **levels-only** (SourceAdminClient renders a levels-only modal polling `/levels`, and does **not** hit this endpoint). Defensive fail-fast: a stray call gets a precise diagnostic code instead of a silent 200/empty stream. **Emit point:** the preview endpoint when `device.VideoSourceIds.Count == 0`. `/levels` for audio-only works (200). | Use `/levels` for audio-only devices. |

## See also

- [contracts.md](contracts.md) — where these codes appear in DTOs.
- [runtime-states.md](runtime-states.md) — which codes are emitted in which transition.
- [logging.md](logging.md) — how `code` ends up in log records.
