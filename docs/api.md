# API — Source + Receiver

> Tier 2 reference. Parent TDD §API & Contracts. Source surface — Phase 1a/1b. Receiver surface — Phase 2 W2.1 (minimal set: health, config, runtime status, source-proxy, WS), W2.4 expanded it to the full set: runtime control verbs (orchestrator-driven), `/api/recordings`, `/api/dash/status`, `/api/live`.

## General rules

- Listener: `http://127.0.0.1:5444` (configurable, see [contracts.md](contracts.md)).
- Content-Type: `application/json; charset=utf-8` for request and response. Exception: MJPEG preview endpoints — `multipart/x-mixed-replace; boundary=rzc-preview-frame` (mechanics — [ADR-0021](adr/0021-preview-mjpeg-stream.md)): `GET /api/devices/{name}/preview` (processed device output, device-scoped since W10.9 I3, [ADR-0057](adr/0057-split-source-pools-per-device-processing.md) (d)), `GET /api/sources/{id}/preview` (raw source) and `GET /api/capture/preview?deviceId=<id>` (raw catalog device) — both [ADR-0069](adr/0069-source-and-catalog-raw-preview.md).
- Error shape — see [error-catalog.md](error-catalog.md).
- `PUT /api/config` atomically overwrites the file without revision/validation. See [ADR-0010](adr/0010-no-config-validation-trust-operator.md).
- `traceId` header (`Request-Id`) is logged and returned in the error response.
- **TLS scheme** ([ADR-0037](adr/0037-tls-for-http-ws-rtsp-surfaces.md)). When `tls` is set in config (non-null `TlsConfig`, see [contracts.md §tls](contracts.md#tls-tlsconfig--fields)), the admin/API/WebClient surfaces are served over `https://`, and WS endpoints upgrade to `wss://` (the client derives the scheme from `window.location.protocol`); the Source RTSP mount becomes `rtsps://`. **A single listener** — when TLS is set, the plaintext HTTP listener is not opened (no dual-listen, no fallback). When `tls: null` — everything runs over plaintext `http://`/`ws://`/`rtsp://` as in Phase 1/2.

The endpoint list matches TDD §API; here are the request/response shapes.

## Health

### `GET /healthz`
Liveness probe. Always 200 while the process is alive.
```json
{ "status": "ok" }
```

### `GET /readyz`
Readiness — config loaded, hardware detection finished (or skipped), API ready to respond.
- 200: `{ "status": "ready" }`
- 503: `{ "status": "not_ready", "reason": "hardware_detection_running" }`

## Config

### `GET /api/config`
Response — the entire current `source.config.json` ([contracts.md](contracts.md#sourceconfigjson)).

### `PUT /api/config`
Request body — the whole document. The server atomically overwrites the file. Schema validation is not performed (see [ADR-0010](adr/0010-no-config-validation-trust-operator.md)).

- 200: `{}`.
- 409: `config_write_locked` (if runtime state is `starting`/`running`/`stopping`).
- 500: `internal_error` (malformed JSON, type mismatch, I/O fail).

**Confidentiality (face blur).** The `confidentiality` field ([ADR-0035](adr/0035-source-confidentiality-face-blur.md)) — **there is no dedicated endpoint**. Changes take effect on the next producer open (read-once, like `instrumentation`): saving the config recycles the producer via the ConfigChanged orchestrator ([ADR-0019](adr/0019-config-change-orchestrator-and-tcp-only.md)), and the blur becomes effective when consumers reconnect. Skipped when `testMode.enabled==true`. Missing model asset → `pipeline_build_failed` on producer open (fail-fast, not silent disable).

**Audio privacy (voice anonymization).** The `audioPrivacy` field ([ADR-0036](adr/0036-source-audio-privacy-voice-anonymization.md)) — **there is no dedicated endpoint**, same read-once / producer-recycle model as `confidentiality`. **Unlike face blur, it is also applied when `testMode.enabled==true`** (synthetic audio is anonymized too). Bad DSP parameters (`lpcOrder < 1`, `frameMs ≤ hopMs`, `pitchSemitones != 0`) → `pipeline_build_failed` on producer open (fail-fast). A minimal `{ "enabled": true }` is runnable — missing tunables are floored to McAdams reference defaults (see [contracts.md](contracts.md#field-rules)).

**Source pool & virtual devices (Phase 10, [ADR-0042](adr/0042-multi-source-capture-pool.md)/[ADR-0043](adr/0043-inprocess-raw-fanout-composition.md)/[ADR-0044](adr/0044-multi-mount-rtsp-virtual-devices.md)).** `PUT /api/config` accepts `sources[]` (pool, `PoolSource[]`) and `devices[]` (virtual devices, `VirtualDevice[]`) — **there is no per-entity write endpoint** (full-document only, ADR-0010). Singular `capture.video`/`capture.audio` **removed** (greenfield). The pool and devices are read read-only via `GET /api/sources` + `GET /api/devices` (see [§Sources & Devices](#sources--devices) below). RTSP no longer publishes a single `/live` mount — each virtual device gets its own mount `/devices/<name>` (passthrough IP camera keeps `cfg.Rtsp.MountPoint`). Shapes — [contracts.md §sources[]](contracts.md#sources-poolsource--phase-10-capture-pool) / [§devices[]](contracts.md#devices-virtualdevice--phase-10-virtual-devices).

**IP camera source (Phase 8, [ADR-0038](adr/0038-generalized-video-sourcetype-taxonomy.md)/[ADR-0039](adr/0039-ip-camera-ingest-dual-mode.md)).** In Phase 10 an IP camera is a `sources[]` entry with `kind=="ipcamera"` + `ipCamera` (`url`/`username?`/`password?`/`transport:"tcp"`/`mode:"passthrough"\|"decode"`); written via the same full-document `PUT /api/config` (no save-time validation, ADR-0010). Addressing is not validated at save: an unreachable URL / non-policy camera codec surfaces **at mount/probe**, not at save. Per-mode runtime behavior:
  - **`passthrough`** — Source relays the camera's already-encoded RTSP (video + audio) via a **dedicated RTSP-mount factory** (at `cfg.Rtsp.MountPoint`) bypassing the producer (`RtspServerHost.TryMountFactory` DESCRIBE-probes the camera → builds a re-payload launch → mounts). The producer **is not opened** → no raw frames → a passthrough source cannot participate in device composition, and therefore not in device-scoped preview/levels (`GET /api/devices/{name}/preview|levels` — see §Sources & Devices). Face-blur / overlay / voice-anon are also unavailable (no pre-tee pass). Codec facts come from the camera's `DESCRIBE`; the operator does not set them.
  - **`decode`** — `rtspsrc→depay→parse→decode→raw` in the producer head; preview / levels / face-blur / overlay / re-encode work **exactly as for local capture**. The Source does **not** require `videoFormat`: camera-native shape flows through the fan-out unconstrained (permissive `video/x-raw`), and resize is done by per-device composition → `device.output` — symmetric to desktop (ADR-0039 amend 2026-06-21). `encoder.video.element` — re-encode. Camera audio is ignored (audio = local mic / none).
  - **Error codes** `ip_camera_connect_failed` (camera unreachable / DESCRIBE timeout / auth-TLS fail) and `ip_camera_codec_unsupported` (video not H.264/AV1, or audio not AAC/Opus) — **log / soft-fail**, not a dedicated status-error field in the API response (see below). In **passthrough** they are logged by `RtspServerHost.TryMountFactory` with a structured `state:"ip_camera_*"` + the factory is NOT mounted → RTSP `DESCRIBE` 404 (host alive, **no reconnect-loop**, CLAUDE.md §Fail fast). In **decode** the connect/codec failure manifests as a producer-open failure (first-buffer probe timeout) on `AcquireAsync` — the same failed-runtime path as local capture (see [runtime-states.md](runtime-states.md)). This is the **same soft-fail-via-log pattern** as `encoder_unavailable` in `TryMountFactory` — IP camera introduces nothing new into the error-surfacing mechanics. Code details — [error-catalog.md](error-catalog.md#ip-camera).

## Sources & Devices

Phase 10 ([ADR-0042](adr/0042-multi-source-capture-pool.md)/[ADR-0044](adr/0044-multi-mount-rtsp-virtual-devices.md)). Read-only projections of the configured `sources[]` pool and `devices[]`. **Authoring is full-document via `PUT /api/config`** — there is **no** per-source / per-device write endpoint (ADR-0010). Both endpoints are passive (open no hardware).

### `GET /api/sources`
Returns the node-local source pool as `SourceListResponse` ([contracts.md §SourceListResponse](contracts.md#get-apisources--sourcelistresponse)). Projects the configured `sources[]` (pool) in declaration order — no derived fields.
```json
{ "sources": [ { "id": "cam1", "name": "Logitech BRIO", "kind": "local-capture", "deviceId": "mf:video:0", "videoFormat": { "width": 1920, "height": 1080, "frameRate": "30/1", "pixelFormat": "NV12", "bitDepth": 8 } } ] }
```
- **200** — `SourceListResponse`.

### `GET /api/sources/{sourceId}/preview` — MJPEG stream (raw source)
RAW per-video-source preview ([ADR-0069](adr/0069-source-and-catalog-raw-preview.md); multipart mechanics — [ADR-0021](adr/0021-preview-mjpeg-stream.md)). The source signal **before** device composition/processing (no blur/overlay/voice-anon) — diagnostic "is this camera alive / framed right". Implemented by synthesising an **ephemeral single-cell `VirtualDevice`** (the source as quadrant 0, no audio, no processing, fixed 640×360@15 canvas) and running it through the SAME `DevicePreviewHost` path as `GET /api/devices/{name}/preview`. Because that host acquires the source by `sourceId` through the shared refcount (ADR-0011/0042), the preview is just another `RawFanout` reader: a source **already mounted** by a device is NOT re-opened (no second hardware open, no RTSP rejection); an **idle** source opens on demand and releases to the 15 s grace on disconnect.
- **Response format** — identical to the device preview (`200`, `multipart/x-mixed-replace; boundary=rzc-preview-frame`, `Cache-Control: no-store`; `image/jpeg` parts). Frontend: `<img src="/api/sources/<id>/preview">` (SourceAdminClient Sources-tab Preview button).
- **404 `view_source_unresolved`** — no video source with that id. **409 `device_not_runnable`** (`details.missingFields`) — the source's capture config is incomplete (missing deviceId/format/url).

### `GET /api/devices`
Returns the configured virtual devices plus **derived** per-device fields as `DeviceListResponse` ([contracts.md §DeviceListResponse](contracts.md#get-apidevices--devicelistresponse)). Each entry carries the stored `device` (`VirtualDevice`) and three derived (never-persisted) fields:
- `mountPath` — the device's RTSP mount `/<prefix>/<name>/<suffix>` (default prefix `devices`, suffix omitted; configurable per device via `mountPrefix`/`mountSuffix`, [ADR-0063](adr/0063-configurable-device-mount-prefix-suffix.md)).
- `runnable` — `true` when every referenced pool source resolves and the device is runnable (`SourceConfig.CheckDeviceRunnability`; runnability is the runtime gate, not a save-time check, ADR-0010).
- `missingFields` — dotted reasons it is not runnable (empty when `runnable`) — e.g. `["video[1].sourceId=cam2","audio[mic9]"]` (token grammar — [error-catalog.md §Virtual devices](error-catalog.md#virtual-devices)).
- `computedLayout` — derived `ViewLayout` wire token (`1-up`/`2-up`/`2x2`) from `videoSourceIds.length` (1→`1-up`, 2→`2-up`, 3..4→`2x2`; ADR-0057 (e)). Always present (required enum). **For an audio-only device** (0 video, ≥1 audio — [ADR-0058](adr/0058-audio-only-virtual-device.md)) the endpoint emits a `1-up` placeholder (count<1 does not push `ComputedLayout` out of contract — `DeviceEndpoints.cs`), but it is **semantically meaningless** — such a device builds no video geometry, and the UI does not draw a layout badge for it.
```json
{ "devices": [ { "device": { "name": "studio", "videoSourceIds": ["cam1"], "audioSourceIds": ["mic1"], "video": { "codec": "h264", "bitrateKbps": 6000, "frameRateFps": 30, "gopSeconds": 1.6 }, "audio": { "codec": "opus", "bitrateKbps": 128 }, "output": { "width": 1920, "height": 1080 }, "processing": null }, "mountPath": "/devices/studio", "computedLayout": "1-up", "runnable": true, "missingFields": [] } ] }
```
Audio-only device (`videoSourceIds: []`, `audioSourceIds: ["mic1"]`) — `runnable: true` when the mic + audio encoder element are set; `computedLayout` is present with value `"1-up"` (placeholder, not derived from video count); the mount comes up audio-only (a single `m=audio` in the SDP).
- **200** — `DeviceListResponse`.

Unresolved/wrong-kind source references and structural violations surface as `view_source_unresolved` / `device_not_runnable`; a duplicate device `name` collides at mount as `device_mount_conflict` (these are loud runtime conditions, see [error-catalog.md §Virtual devices](error-catalog.md#virtual-devices)) — they do not block `GET /api/devices`, which still returns the entry with `runnable:false` + `missingFields`.

### `GET /api/devices/{name}/preview` — MJPEG stream

W10.9 I3 ([ADR-0057](adr/0057-split-source-pools-per-device-processing.md) (d); multipart mechanics — [ADR-0021](adr/0021-preview-mjpeg-stream.md)). **Replaced the per-source `GET /api/capture/preview`** (removed, no redirects — greenfield). MJPEG of the composited **PROCESSED** device output: compositor + face-blur + overlay are already applied (post-processing, pre-encode) — the operator sees exactly what is sent to this device's RTSP clients.

Opening the GET request builds a **separate managed preview pipeline** (`DeviceLaunchBuilder.BuildForPreview` → `jpegenc quality=70 → appsink`; rework-plan Assumption 7) and acquires one `"compose"` refcount per distinct source of the device — a source already opened by a live RTSP client is **not** opened a second time (refcount by sourceId, ADR-0011/0042). Closing the connection (tab close / `runtime/stop` / config change via `PreviewConnectionRegistry.CancelAllAsync`) → NULL → dispose → release (15 s grace per source). **HTTP request = pipeline lifecycle.**

**Known cost:** a preview next to a live RTSP mount runs a SECOND compositor+processing pass (encode is not duplicated — the preview graph does not encode, no encoder element is required). Preview is a diagnostic tool; the cost is documented, not optimized.

**Response format** — `200 OK`, `Content-Type: multipart/x-mixed-replace; boundary=rzc-preview-frame`, `Cache-Control: no-store`; an infinite sequence of `image/jpeg` parts (each part flushed immediately — part format as in ADR-0021). The frontend writes a single `<img src="/api/devices/<name>/preview">`.

**Errors:**
- **404 `device_not_found`** — no configured device with that `name`.
- **409 `device_video_absent`** — the device is **audio-only** (0 video sources, valid iff ≥1 audio — [ADR-0058](adr/0058-audio-only-virtual-device.md)): there is no video canvas, nothing to emit as MJPEG. Preview of such a device = a **levels-only** modal polling `/levels`; the UI does not hit this endpoint — the 409 is a defensive fail-fast for a stray call. Envelope `{ code, message, details: { device }, traceId }`. Use `/levels`.
- **409 `device_not_runnable`** — `CheckDeviceRunnability` failed; envelope `{ code, message, details: { device, missingFields: [...] }, traceId }` — the UI highlights the reason instead of spinning forever.
- **Post-acquire failures** (producer open timeout, hardware busy) → `503` plain-text (headers not yet written); post-stream-start errors close the connection.

### `GET /api/devices/{name}/levels`

W10.9 I3 ([ADR-0057](adr/0057-split-source-pools-per-device-processing.md) (d)). **Replaced the per-source `GET /api/capture/levels`** (removed). A passive read of the device-scoped levels snapshot store — it acquires nothing and opens nothing. Levels are measured by per-track `level` elements **POST-processing** (after voice-anon / burst, before the encoder feed) in **both** device-pipeline contexts: RTSP media (`DeviceMediaBinding`) and the preview pipeline — so levels are alive during plain RTSP playback without an open preview.

```json
{
  "generatedAt": "2026-06-11T10:00:00Z",
  "channels": [
    { "label": "ch1", "peak": -8.4, "rms": -18.1 },
    { "label": "ch2", "peak": -9.1, "rms": -19.0 }
  ]
}
```

- `channels[]` — in the device's track-concatenation order (add-order audio sources, sliced into ≤4-channel tracks, ADR-0043); length = sum of `audioSourceIds` channels. Labels are always neutral `ch1..chN` — the concatenation is unpositioned, there is no speaker geometry (`audio.layout` removed, ADR-0057 (i)).
- **Idle shape:** no live device pipeline (neither preview nor an RTSP client) or the snapshot TTL (300 ms) expired → `200` with `{ "generatedAt": null, "channels": [] }` — the UI renders "idle", not stale bars. There is no 5xx "not ready yet" status (the old `preview_unavailable` was removed).
- **Levels guidance (ADR-0065):** the UI gets levels via `subscribe-levels` on `/api/state/ws` (~10 Hz stream per device while the preview modal is open). REST `GET /api/devices/{name}/levels` stays functional (Receiver + integration tests). The server-side `level` tuning `interval=50ms peak-ttl=300ms peak-falloff=40dB/s` guarantees a 10 Hz poll does not miss a short clap.

**Errors:** **404 `device_not_found`**; **409 `device_not_runnable`** (the same envelope as preview — both diagnostic endpoints are gated on device runnability).

## Capture & Hardware

### `GET /api/capture/catalog`
**Passive.** Does not open hardware. Returns the Capture Catalog DTO ([contracts.md](contracts.md#capture-catalog-dto)).

### `GET /api/capture/monitors`
**Live.** Does not open hardware. Returns the current set of connected desktop monitors (`Source/Monitor` devices of `d3d11screencapturedeviceprovider`, ADR-0040) as `CaptureCatalogMonitors` ([contracts.md](contracts.md#desktop-monitors-dto)). Unlike `/catalog` it is **not cached** in the hardware map — the connected-display set changes at runtime (hotplug, resolution change), so enumeration is live on every request. `index` corresponds to the `d3d11screencapturesrc` monitor-index (what a desktop-kind pool source's `sources[].desktop.monitorIndex` stores). Best-effort: if the provider is unavailable / a monitor errors, it returns `500` with an empty `{ "devices": [] }` (it never throws to the client).

### `GET /api/capture/preview?deviceId=<id>` — MJPEG stream (raw catalog device)
RAW preview of a discovered catalog **video** device that is **not (yet) a pool source** ([ADR-0069](adr/0069-source-and-catalog-raw-preview.md); multipart mechanics — [ADR-0021](adr/0021-preview-mjpeg-stream.md)) — for vetting a camera before adding it to the pool. `deviceId` is a **query parameter** (not a path segment) because `mf:`/`ds:` ids carry backslashes and `#`. Resolves the device in the latest detection catalog, pins its first (highest-resolution) advertised format, and opens it **directly** via a standalone `CatalogPreviewHost` (`CaptureSourceFactory.CreateVideo → videoscale → jpegenc`, **no refcount/fan-out**) — hardware closes immediately on disconnect (nothing shared → no grace). **Local-capture only** (desktop/ipcamera are not catalog entries). A device that is already a live pool source fails to open a second time (device-busy → the GStreamer error surfaces in the dialog); by convention the add-picker hides already-pooled hardware, so this targets not-yet-added devices and `GET /api/sources/{id}/preview` covers configured ones.
- **Response format** — identical to the other previews (`200`, `multipart/x-mixed-replace; boundary=rzc-preview-frame`). Frontend: `<img src="/api/capture/preview?deviceId=<urlencoded id>">` (SourceAdminClient Hardware-tab Preview button).
- **400 `view_source_unresolved`** — `deviceId` missing. **404 `view_source_unresolved`** — no catalog video device with that id. **409 `device_not_runnable`** — device advertises no formats. **503** (text body) — hardware open failed (busy / unavailable) — the body reason is shown in the dialog.

### `POST /api/capture/reprobe`
Body: `{}` (optionally `{ "scope": "video" | "audio" | "all" }`, default `all`).
Incremental hardware probe + encoder availability check. Rebuilds the codec map.
- 202: `{ "detectionId": "det-...", "startedAt": "..." }` — fire and forget; status via `/api/capture/hardware-detection/status`.
- 409: `hardware_detection_busy` if a detection is already running.

### `GET /api/capture/hardware-detection/status`
```json
{
  "state": "idle" | "running",
  "lastDetectionId": "det-7a8b",
  "startedAt": "2026-05-13T10:00:00Z",
  "finishedAt": "2026-05-13T10:00:08Z",
  "progress": { "step": "probing-encoders", "percent": 60 },
  "lastError": null
}
```
`progress` is present only while `state == "running"`.

### `POST /api/capture/hardware-detection/rebuild`
Full rebuild of the hardware map + codec map (discards the persisted snapshot). Behavior and responses as for `reprobe`.

### `GET /api/capture/status`
Wire shape (W1b1/N3+):
```json
{
  "video": { "deviceId": "mf:video:0", "open": true },
  "audio": { "deviceId": "wasapi2:audio:in:0", "open": true },
  "lifecycle": {
    "pipeline": "open",
    "consumerCount": 3,
    "consumers": { "rtsp": 2, "preview": 1 },
    "graceUntil": null,
    "openedAt": "2026-05-13T10:00:00Z"
  }
}
```
`lifecycle` reflects the `ICaptureLifecycle` state (see [ADR-0011](adr/0011-shared-source-capture-refcount.md)). `pipeline` ∈ `"closed" | "open" | "grace"`. `video.open`/`audio.open` = `pipeline != "closed"` (true in `open` or `grace` — the device still holds the pipeline during the grace window). On cold-start with no consumer: `pipeline: "closed"`, `consumerCount: 0`, `consumers: {}`, `graceUntil`/`openedAt` both `null`, `video.open`/`audio.open` `false`.

### Per-source preview/levels — history

`GET /api/capture/preview` (no query) and `GET /api/capture/levels` were **removed** in W10.9 I3 ([ADR-0057](adr/0057-split-source-pools-per-device-processing.md) (d), no redirects — greenfield) in favor of device-scoped preview/levels — see [§Sources & Devices](#sources--devices) (`GET /api/devices/{name}/preview` / `GET /api/devices/{name}/levels`). Levels are streamed via `subscribe-levels` on `GET /api/state/ws` ([ADR-0065](adr/0065-single-state-websocket.md)).

**RAW preview is back** ([ADR-0069](adr/0069-source-and-catalog-raw-preview.md), additive): per-source `GET /api/sources/{id}/preview` (see above) and catalog-device `GET /api/capture/preview?deviceId=<id>` (with a query — distinct from the removed no-query variant). Per-source levels were NOT brought back — they remain device-scoped.

## Outputs

### `GET /api/outputs/status`
Phase 1b: Output Status DTO ([contracts.md](contracts.md#output-status-dto)). Not wired in Phase 1a (the RTSP server lifecycle is absent until Phase 1b; the endpoint returns 404).

### `POST /api/outputs/rtsp/credentials`
Phase 1a → 501 `runtime_not_implemented` (capture credentials mode `anonymous`, nothing to rotate). Phase 1b → rotation endpoint for basic credentials.

> **RTSP basic-auth is functional** ([ADR-0071](adr/0071-rtsp-basic-auth.md)). The credential pair lives in the config field `rtsp.credentials` (`mode: "anonymous" | "basic"`, `username`/`password`) — there is no separate enable endpoint. When `mode == "basic"` the Source builds a single per-server `GstRTSPAuth` basic token (role `rizocast-user`, no anonymous default token → unauthenticated clients get RTSP **401**); third-party clients connect with `rtsp://user:pass@host:port/devices/<name>`. `mode == "basic"` with an empty username/password fails fast at attach with `auth_credentials_missing`. Basic auth is orthogonal to TLS (works over plaintext RTSP or RTSPS). One pair for the whole Source — not per-mount/per-device.

## TLS

### `POST /api/tls/provision`
Phase 7 (W7.5, [ADR-0054](adr/0054-https-toggle-admin-app-generated-self-signed-cert.md)). Backs the admin Settings **HTTPS toggle** — the program generates its own self-signed cert instead of the operator hand-provisioning one. No request body.

- **200** → a [`TlsConfig`](contracts.md) (§tls) JSON block: `{ "certKind": "pem", "certificatePath": "data/certs/source-tls.pem", "keyPath": "data/certs/source-tls.key", "password": null }`. The endpoint writes a password-less PEM cert+key under `data/certs/` (relative to the host content root, i.e. `AppContext.BaseDirectory` — the same base `KestrelTlsConfigurator.Resolve` rebases boot-time cert paths against, NOT `--data-dir`) with SAN = `localhost` + loopback + the configured `listener.bindAddress`.
- **500** `tls_provision_failed` — RSA/cert generation or PEM file write failed (e.g. `data/certs/` not writable, disk full). Fail-fast, never a half-written cert.

**Does NOT persist config (ADR-0010 + ADR-0054).** The endpoint writes cert FILES and *returns* the `TlsConfig` block — it never mutates `source.config.json`. The SourceAdminClient merges the returned block into the full document and saves it via `PUT /api/config`; the new cert serves HTTPS only after the operator-triggered restart that `PUT` implies (Kestrel finalises its TLS endpoint at host build). The config store is read here only to source `listener.bindAddress` for the cert SAN.

## Runtime

### `GET /api/runtime/status`
Runtime Status DTO ([contracts.md](contracts.md#runtime-status-dto)).

### `GET /api/state/ws`

WebSocket. The single admin state feed (ADR-0065) — replaces `GET /api/runtime/status/ws` and
`GET /api/capture/feed/ws` (both removed). On every (re)connect the server immediately sends
the full `snapshot`; thereafter — targeted per-domain updates on any subsystem change.
The client may request a levels stream for a specific device.

**Envelope:** `{ "type": <string>, "data": <payload> }`.

**Server → client:**

| `type` | `data` | When |
| --- | --- | --- |
| `snapshot` | `StateSnapshot` — full slice of all slices | On every (re)connect, immediately. |
| `config` | `ConfigUpdate` — `{ config, sources, devices }` | On `ISourceConfigStore.ConfigChanged`. |
| `catalog` | `CaptureCatalog` | After reprobe/rebuild completes. |
| `monitors` | `CaptureCatalogMonitors` | Together with `catalog`. |
| `detection` | `HardwareDetectionStatus` | On detection state/progress change. |
| `runtime` | `RuntimeStatus` | On runtime state-machine change. |
| `capture` | `CaptureStatus` | On `ICaptureLifecycle.Changed`. |
| `levels` | `{ deviceName, levels }` | ~10 Hz, only while the connection has an active `subscribe-levels` for that device. |

**Client → server:**

| `type` | `data` | Effect |
| --- | --- | --- |
| `subscribe-levels` | `{ deviceName }` | Start the `levels` stream for that device on this connection. |
| `unsubscribe-levels` | `{ deviceName }` | Stop the stream. |

Reconnect/backoff — on the client side (0, 1, 2, 4, 10 s capped, as in the previous hooks).
REST GET endpoints are retained (the Receiver resolves device mounts via `GET /api/devices`, integration
tests probe over HTTP). Only the two admin WebSockets were removed. MJPEG preview
(`GET /api/devices/{name}/preview`) is a media-plane endpoint, it stays on HTTP.

Shapes — [contracts.md §StateSnapshot / ConfigUpdate / DeviceLevelsMessage](contracts.md#state-feed-dtos-adr-0065).

### `POST /api/runtime/start`
Body: `{}`.
- Phase 1a: 501 `runtime_not_implemented` — runtime/start is not implemented while there is no media plane (see Phase 1a plan §D3 / OQ1).
- Phase 1b:
  - 202: `{ "state": "starting" }` — async; the client watches via WS or polling.
  - 409: `runtime_invalid_transition`, `runtime_already_running`, `config_not_runnable`, `encoder_unavailable`, `capture_device_missing`, `hardware_detection_busy`.

### `POST /api/runtime/stop`
Body: `{}`.
- 409: `runtime_not_running` (in `idle`).
- 204: noop in `failed` (idempotent cleanup, no body).
- Phase 1a in any other states: 501 `runtime_not_implemented` (the runtime does not reach `starting/running/stopping` without Phase 1b).
- Phase 1b: 202 `{ "state": "stopping" }`.

### `POST /api/runtime/restart`
Body: `{}`. Phase 1a → 501 `runtime_not_implemented`. Phase 1b → equivalent stop+start; async.

## Endpoint mapping (implementation note)

All endpoints are mapped by a single extension method `RizoCast.Source.Api.SourceEndpointMapper.MapSourceApi(IEndpointRouteBuilder)` (see [solution-layout.md](solution-layout.md)). The host project calls only it.

## Phase 1a scope

Implemented in Phase 1a:
- Health (`/healthz`, `/readyz`), config (GET/PUT), capture catalog + hardware-detection (catalog/reprobe/rebuild/status), capture/status placeholder, runtime status + WS (snapshot only, no heartbeat). Media-dependent endpoints (`runtime/start`/`stop`/`restart`, `outputs/rtsp/credentials`, `capture/preview`, `capture/levels`) wired as 501/409 (see master tracker OQ1 → 501). `outputs/status` not wired (404) — the RTSP server lifecycle is absent.

In Phase 1b:
- Preview/levels, fully functional runtime start, RTSP server, `outputs/status`, credentials rotation, optional WS heartbeat.

# API — Receiver slice (Phase 2 W2.1+)

> The Receiver host listens by default on `http://127.0.0.1:5080`. The endpoint set below — W2.1 (health/config/status/source-proxy/WS) + W2.4 (runtime control verbs, recordings, dash/status, live). W2.2-only `/api/_debug/ingest/*` deleted by W2.4 D1.

## General rules — Receiver

- Listener: `http://127.0.0.1:5080` (configurable, see [contracts.md](contracts.md#receiverconfigjson)).
- Content-Type: `application/json; charset=utf-8`.
- The error shape is the same as Source's (`code`+`message`+`details?`+`traceId`); codes — [error-catalog.md §Receiver slice](error-catalog.md#catalog--receiver-slice-phase-2-w21).
- `PUT /api/config` atomically overwrites the Receiver config; ADR-0010 trust-the-operator.
- WebSocket envelope discriminator `"receiver-runtime-status"` (Source uses `"runtime-status"`).
- The WebClient (W2.5) lives under `/` and `/<spa-routes>` via SPA fallback; LL-DASH endpoints under `/dash/{session}/manifest.mpd` + `/dash/{session}/{rep}/{name}` per [ADR-0030](adr/0030-dash-per-session-sharded-storage.md) (routed by `DashStreamEndpoints`, not static files — the handler maps `<N>.m4s` to the sharded disk path `<bucket:D4>/<rep>/<N>.m4s`); recordings — static files under `/recordings/*` (W2.3).

## Health — Receiver

### `GET /healthz`
```json
{ "status": "ok" }
```

### `GET /readyz`
- 200: `{ "status": "ready" }` — config loaded.
- 503: `{ "status": "not_ready", "reason": "config_loading" }` — the startup hosted service has not finished `LoadAsync` yet.

(Receiver has no hardware-detection — no `hardware_detection_running` arm.)

## Config — Receiver

### `GET /api/config`
Response: the entire current `receiver.config.json` (see [contracts.md §receiver.config.json](contracts.md#receiverconfigjson)).

### `PUT /api/config`
Request body — the whole `ReceiverConfig` document. Atomic overwrite. No schema validation.
- 200: `{}`.
- 500: `internal_error` (malformed JSON / type mismatch / I/O fail).

## TLS — Receiver

### `POST /api/tls/provision`
Phase 7 (W7.6, [ADR-0055](adr/0055-unified-secure-mode-receiver-toggle-and-sourcelink-redesign.md) extends [ADR-0054](adr/0054-https-toggle-admin-app-generated-self-signed-cert.md)). **Symmetric to the Source's [§TLS `POST /api/tls/provision`](#tls)** — backs the WebClient Settings **Secure transport (TLS)** toggle. Generates the Receiver's **own** self-signed cert for its `:5080` Kestrel listener (the Receiver has no RTSP *server*, so the cert covers Kestrel only). No request body.

- **200** → a [`TlsConfig`](contracts.md#receiverconfigjson) JSON block (same shape as Source's), e.g. `{ "certKind": "pem", "certificatePath": "data/certs/receiver-tls.pem", "keyPath": "data/certs/receiver-tls.key", "password": null }`. Writes a password-less PEM cert+key under `data/certs/` (host content root) with SAN = `localhost` + loopback + the configured `listener.bindAddress`.
- **500** `tls_provision_failed` — RSA/cert generation or PEM write failed. Fail-fast, never a half-written cert.

Cert generation lives in shared `RizoCast.Hosting` — both hosts call the same generator and expose this identical endpoint. **Does NOT persist config** (ADR-0010 + ADR-0054): the WebClient merges the returned block into the full `ReceiverConfig` and saves it via `PUT /api/config`; secure transport takes effect only after the operator restart (boot-only, Kestrel finalises its TLS endpoint at host build). Enabling secure-mode here also flips the Source-link scheme to `https`/`rtsps` (one toggle = secure everything on the host + upstream, [ADR-0055](adr/0055-unified-secure-mode-receiver-toggle-and-sourcelink-redesign.md)).

## Runtime status — Receiver

### `GET /api/runtime/status`
Response — the entire `ReceiverRuntimeStatus` (see [contracts.md §ReceiverRuntimeStatus](contracts.md#receiverruntimestatus-wire)).

### `WS /api/runtime/status/ws`
WebSocket. On accept the current snapshot is sent; then each `StateChanged` event triggers a new frame.

Envelope:
```json
{ "type": "receiver-runtime-status", "data": <ReceiverRuntimeStatus> }
```

Bounded per-connection channel capacity 32; back-pressure → drop oldest. Cancellation linked to BOTH `RequestAborted` AND `ApplicationStopping` (avoids the 30s shutdown drain).

### `POST /api/runtime/start`
W2.4. Drives the Receiver via `ReceiverRuntimeOrchestrator` Idle → Starting → Running, walking 8 pipeline steps (validate-config → connect-source → start-source-runtime → rtsp-discover → derive-media-facts → start-branches → verify-branches → running). See [runtime-states.md §Receiver](runtime-states.md#receiver).

**Body** (`RuntimeStartRequest`, see [contracts.md](contracts.md#receiverconfigjson)):
```json
{ "deviceName": "<virtual device name>" }
```
`deviceName` required (non-blank). The Receiver resolves it **live** at start: it fetches `GET /api/devices` from Source, maps the name → the device's `/devices/<name>` RTSP mount ([ADR-0044](adr/0044-multi-mount-rtsp-virtual-devices.md)), and ingests that mount. The mount is **not stored** in config (`SourceLinkConfig` carries only host/apiPort/rtspPort) — this is a control-plane resolution at every start, never a persisted value. RTSP credentials are likewise **not stored** on the Receiver: when the Source uses basic auth they are resolved live from Source `GET /api/config` (`rtsp.credentials`) at connect and forwarded to `rtspsrc` server-side ([ADR-0071](adr/0071-rtsp-basic-auth.md)).

- **202** + `{"state":"running"}` — the orchestrator landed on Running.
- **400 `device_name_required`** — body missing or `deviceName` blank.
- **404 `device_not_found`** — no configured Source device matches `deviceName` in `GET /api/devices`.
- **409 `device_not_runnable`** — resolved device exists but is not runnable (unresolved/wrong-kind sources or empty bands). Standard Receiver error envelope `{ code, message, traceId }` — **no structured `details`** (like every other Receiver runtime error); the unresolved-source / not-runnable reasons are folded into the human-readable `message`. Same underlying condition the Source preview path reports (the Source preview/levels path additionally carries `details.missingFields`; the Receiver start path does not).
- **409 `runtime_already_running`** — concurrent /start while one is in flight (CAS slot held), OR the state machine was in Running.
- **409 `no_usable_branch`** — preflight: both `recording.enabled` + `dash.enabled` false.
- **409 `recording_root_missing`** — preflight: `wwwroot/<recording.root>/` is absent.
- **409 `dash_root_missing`** — preflight: `wwwroot/<dash.root>/` is absent.
- **409 `runtime_invalid_transition`** — state machine rejected (e.g. Stopping → Starting).
- **500 `branch_startup_timeout`** — verify-branches step: a branch is enabled but `IBranchManager` has no path for it (build race).
- **500 `pipeline_build_failed` / `rtsp_connect_failed` / `rtsp_describe_failed` / `rtsp_stream_timeout` / `rtsp_unexpected_eos` / `media_facts_unsupported`** — ingest layer fault (propagated from `IRtspIngestPipeline.LastFault`); the state machine lands in Failed with the same code in `lastError`.
- **502 `source_unreachable`** — Source HTTP unreachable during the connect-source/start-source-runtime step.
- **502 `source_runtime_failed`** — Source returned 4xx on the `/api/runtime/start` proxy call.
- **499** — client closed mid-start. The state machine stays at whatever step the orchestrator landed at; the operator's next `/status` shows the breadcrumb.

### `POST /api/runtime/stop`
W2.4. Walks Running/Starting/Failed → Stopping → Idle via 2 teardown steps (stop-branches → teardown-rtsp). Empty body. The Receiver does NOT call Source's `/api/runtime/stop` — the Source learns about the Receiver disconnect through the natural RTSP TCP close in the `teardown-rtsp` step (see [runtime-states.md §Stopping walk](runtime-states.md)).

- **202** + `{"state":"idle"}` — clean teardown.
- **202** + no-op — already Idle (idempotent).
- **409 `runtime_invalid_transition`** — state machine rejected (rare, e.g. Stopping at same time as another /stop).
- **499** — client closed mid-stop. The state machine stays in Stopping; the operator's next /stop or /restart retries.

Special path: when state is `failed`, Stop bypasses Stopping and lands directly in Idle (per the allowed-transitions table — Failed → Idle is direct).

### `POST /api/runtime/restart`
W2.4. Sequential Stop + 100 ms settle + Start. Settle window mirrors Source's RuntimeEndpointHandlers.Restart (rtspsrc teardown is async on the bus thread; immediate Start can race the still-finalising NULL transition).

- **202** + `{"state":"running"}` — clean restart.
- Same error vocabulary as `POST /api/runtime/start` (the Stop phase usually succeeds, errors surface from the Start phase).

## Recordings — Receiver

### `GET /api/recordings`
W2.4 D3. Filesystem-is-source-of-truth file list under `wwwroot/<recording.root>/`. Each call enumerates the directory at request time; there is no in-memory index.

- **200** — `RecordingFileInfo[]` in newest-first order (see [contracts.md §RecordingFileInfo](contracts.md#recordingfileinfo-wire)).
- **404 `recording_root_missing`** — the `<recording.root>` directory is absent (operator deleted it post-boot).

Active recording (file still open by the recording branch): `finalizedAt: null` heuristic — `LastWriteTimeUtc` within 1s of `CreationTimeUtc` is treated as in-progress. The UI joins against `/api/runtime/status.recording.activePath` for the authoritative active-recording signal.

Direct download via the Kestrel static handler: `/recordings/<filename>` under `wwwroot/recordings/`.

## DASH — Receiver

### `GET /api/dash/status`
W2.4 D4. Flat, browser-friendly projection of the `ReceiverRuntimeStatus.Dash` sub-status. The browser playback page polls at a higher frequency than the full `/api/runtime/status`.

- **200** — `DashStatusResponse` (see [contracts.md §DashStatusResponse](contracts.md#dashstatusresponse-wire)).

Shape:
```json
{
  "enabled": true,
  "state": "running",
  "manifestPath": "dash/runtime-2026-05-23-18-47-00/manifest.mpd",
  "lastSegmentAt": "2026-05-23T18:48:01.000Z"
}
```

`state` mirrors `ReceiverBranchStateValue` (`idle` | `running` | `failed`). `manifestPath` is wwwroot-relative and includes the session ID per [ADR-0030](adr/0030-dash-per-session-sharded-storage.md) — the browser hits `/dash/{session}/manifest.mpd` via the explicit `DashStreamEndpoints` route (Cache-Control: no-store), not the static handler.

## Live snapshot — Receiver

### `GET /api/live`
W2.4 D4. Single-shot bootstrap snapshot for the WebClient (W2.5). Combines: DASH availability + recording status. Audio shape (track / channel count) is **not included** in the snapshot — the WebClient derives it from the DASH MPD AdaptationSets via dash.js (`getTracksFor('audio')` + `AudioChannelConfiguration`), per ADR-0057 (i): media facts only from the media plane, not from Source config.

- **200** — `LiveSnapshot` (see [contracts.md §LiveSnapshot](contracts.md#livesnapshot-wire)).

Shape:
```json
{
  "dash":      { "mpd": "/dash/runtime-2026-05-23-18-47-00/manifest.mpd", "available": true },
  "recording": { "enabled": true, "currentFile": "recordings/recording-2026-05-18T16-34-13Z.mkv" }
}
```

Failure handling: pure local read (no Source call) — always populated regardless of Source state.

## Source proxy

Under `/api/source/*`. Typed forward to Source's `/api/*` via `SourceApiProxyClient` (see [contracts.md §SourceLinkConfig](contracts.md#receiverconfigjson)). The `HttpClient` BaseAddress is built from the structured `source.host` + `source.apiPort` — hot-reload without a host restart. **The scheme is not set by the operator**: the Receiver derives `http`/`https` from its unified secure-mode flag (`tls != null`, [ADR-0055](adr/0055-unified-secure-mode-receiver-toggle-and-sourcelink-redesign.md)); secure-mode on assumes Source likewise serves HTTPS — a mismatch surfaces loudly as `source_unreachable` (fail-fast, no silent downgrade). The RTSP ingest URL is built the same way (`rtsp`/`rtsps` from the same flag).

| Method + path | Source endpoint | Response |
| --- | --- | --- |
| `GET /api/source/config` | `GET /api/config` | `SourceConfig` |
| `PUT /api/source/config` | `PUT /api/config` | `{}` |
| `GET /api/source/runtime/status` | `GET /api/runtime/status` | `RuntimeStatus` (Source) |
| `GET /api/source/capture/catalog` | `GET /api/capture/catalog` | `CaptureCatalog` |
| `GET /api/source/devices` | `GET /api/devices` | `DeviceListResponse` |
| `POST /api/source/runtime/start` | `POST /api/runtime/start` | `{}` |
| `POST /api/source/runtime/stop` | `POST /api/runtime/stop` | `{}` |
| `POST /api/source/runtime/restart` | `POST /api/runtime/restart` | `{}` |
| `POST /api/source/capture/reprobe` | `POST /api/capture/reprobe` | `{}` |

`GET /api/source/devices` feeds the WebClient playback-device selector — it lists the configured virtual devices with their derived `/devices/<name>` mount + runnability ([ADR-0044](adr/0044-multi-mount-rtsp-virtual-devices.md)) so the operator picks a device by **name**; that name is sent as `RuntimeStartRequest.deviceName` to `POST /api/runtime/start`, which resolves the mount live at start (no stored mount). This is **control-plane selection metadata only**; per-track audio shape is still read exclusively from the DASH MPD AdaptationSets, never from this list (CLAUDE.md §Control vs media plane). Passive on Source (reads config; no runtime required) — populates even while Source runtime is idle.

Failure mapping:
- Source unreachable (TCP refused, DNS, timeout, 5xx, Polly `TimeoutRejectedException` / `BrokenCircuitException`) → **502 `source_unreachable`** via `ErrorResults`.
- Source returns 4xx → **same 4xx + `source_runtime_failed`**. The WebClient can query the proxied `/api/source/runtime/status` for the underlying cause.

## Endpoint mapping (implementation note) — Receiver

All Receiver endpoints are mapped by a single extension method `RizoCast.Receiver.Api.ReceiverEndpointMapper.MapReceiverApi(IEndpointRouteBuilder)`. The host project (`Receiver.Host/Program.cs`) calls only it.

## Phase 2 scope (Receiver) — what shipped per wave

- **W2.1** Health (`/healthz`, `/readyz`), config (GET/PUT), runtime status (`/api/runtime/status` + WS), source-proxy (`/api/source/*`), runtime control verbs as 501 placeholders.
- **W2.2** RTSP ingest pipeline + media-facts derivation populate the `mediaFacts` field in runtime status. (W2.2-only `/api/_debug/ingest/*` debug surface — replaced by full orchestrator in W2.4.)
- **W2.3** Recording + LL-DASH branches populate the `recording` / `dash` sub-statuses in runtime status.
- **W2.4** Real `POST /api/runtime/start|stop|restart` via `ReceiverRuntimeOrchestrator`; `GET /api/recordings`; `GET /api/dash/status`; `GET /api/live`. Debug `_debug/ingest` surface deleted in same wave.

To be wired in later waves:
- W2.5: WebClient under `/` (static SPA), Source-status mirror page, Settings page.

## See also

- [contracts.md](contracts.md)
- [error-catalog.md](error-catalog.md)
- [runtime-states.md](runtime-states.md)
- [hardware-detection.md](hardware-detection.md)
