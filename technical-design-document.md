# RizoCast Technical Design Document

## Executive summary

RizoCast is a local media system made of two independent processes: `Source.Host` and `Receiver.Host`. 
It is a distributed modular system, partitioned by ownership of hardware, the media plane, and the browser-facing API.

`Source.Host` owns the capture hardware, the Source config, the local admin UI, preview/levels, the encoder, and the RTSP output. 
`Receiver.Host` owns the Web Client, the Receiver config, the Source API proxy, RTSP ingest, server-side recording, and LL-DASH packaging.

Key boundary: the Receiver uses the Source API only as a control plane. 
All media-plane facts — codecs, RTP payload types, SDP `fmtp`/`rtpmap`, track count, channel count, timing, and stream shape — must be obtained by the Receiver through RTSP negotiation and the media flow.

The key technical decision is `gstreamer-sharp` as the single media-plane technology. 
.NET libraries own the GStreamer pipelines, the RTSP server/client, muxing, and DASH. 
The host processes are thin launchers with no media logic, which allows switching between console and Windows Service hosting without changes to the libraries.

## High-Level Design

### Topology

```text
SourceAdminClient
  -> Source.Host :5444
  -> Source API     :5444/api
  -> local admin UI :5444/admin
  -> RizoCast.Source (library)
  -> RizoCast.MediaCore.Source (library, gstreamer-sharp)
  -> GStreamer (capture / encode / RTSP server)

WebClient
  -> Receiver.Host :5080
  -> Receiver API + static UI + LL-DASH
  -> Source API proxy/control
  -> RizoCast.Receiver (library)
  -> RizoCast.MediaCore.Receiver (library, gstreamer-sharp)
  -> GStreamer (shared rtspsrc / recording / LL-DASH cmafmux per Representation)
```

### Architectural style

- Two independent host processes. By default — a console application; the same build under `UseWindowsService()` runs as a Windows Service with no changes to the libraries.
- **Library-first.** Host projects contain only: parsing of `--config`/`--data-dir`, `Host.CreateApplicationBuilder()`, `UseWindowsService()`, registration of `IHostedService` from the libraries, endpoint mapping, and `Run()`. All domain and media logic lives in the libraries.
- The layers are collapsed to: `Host → RizoCast.Source|Receiver → RizoCast.MediaCore.* → gstreamer-sharp → GStreamer`. The intermediate managed bridge and native C have been removed.
- `RizoCast.Contracts` remains the shared schema layer for Source, Receiver, UI, and MediaCore.
- The control plane is separated from the media plane. The control API manages runtime and reports status, but is not the source of truth for media shape.
- The browser-facing surface is centralized on the Receiver. The Source Admin UI is a separate local tool for the owner of capture/RTSP.

### Core architectural decisions

- Source and Receiver do not start or restart each other's processes.
- RTSP is the only Source → Receiver media transport.
- Receiver consumer branches run off a single shared RTSP media connection per runtime session.
- The Receiver does not transcode. It only remuxes/packages compatible input streams into LL-DASH.
- Browser delivery is LL-DASH only (CMAF, fMP4 chunks). Target end-to-end latency 2–4 s.
- Codecs: primary `AV1 + Opus`, fallback `H.264 + AAC`. The operator selects the set. Silent replacement is forbidden.
- Codec/encoder availability is determined when the hardware/codec map is built (`reprobe`/`rebuild`). A runtime start with a selected encoder that is absent from the current map fails fast.
- Config compatibility for old schemas is not supported; a stale/invalid config must fail fast.
- Auth/TLS are present as future placeholders, but are valid only as disabled HTTP localhost defaults.

### Likely rejected alternatives

- A single monolith: would mix hardware-side ownership and browser-facing operations.
- Cloud-native microservices: does not match the self-host goal.
- `Receiver.Host` as a supervisor of `Source.Host`: does not port cleanly to Windows Services and multi-machine.
- Browser → Source API directly: exposes hardware-level control and breaks the single-origin model.
- Native C GStreamer bridge: would add an MSVC/CMake toolchain, a separate DLL, and an extra ABI layer with no functional gain.
- `gstreamer-sharp` only on the client side (Receiver), Source RTSP on native C: a mixed stack with no operational gain.
- WebRTC delivery: per-viewer signaling/ICE/SDP munging adds surface with no operational demand; LL-DASH 2–4 s covers the initial use cases.
- DASH via `dashsink2`: rejected per [ADR-0025](docs/adr/0025-cmafmux-with-managed-mpd-writer.md) — 3 hard gaps (no `availabilityTimeOffset`, single audio AdaptationSet collapsed across tracks, no tunable `chunk-duration`). Replaced by `cmafmux` per Representation + managed `MpdWriter`.
- Receiver-side transcoding: increases latency, load, and the number of failure modes.

## Stack & Dependencies

### Backend

- `.NET 10`, C#, nullable enabled, implicit usings.
- `ASP.NET Core` / `Microsoft.NET.Sdk.Web` for the Source and Receiver hosts.
- `Microsoft.Extensions.Hosting.WindowsServices` (`UseWindowsService()`) — a toggle for service hosting; the same binary content runs console-style.
- Kestrel listeners, static files, WebSockets, hosted services, DI, logging.
- File-based JSON config with atomic writes. Schema validation and revision check have been removed — see [ADR-0010](docs/adr/0010-no-config-validation-trust-operator.md).
- JSON Lines logs to files (`logs/logs-*.log` per process start, `logs/rtsp/runtime-*.log` per RTSP session); a short terminal subset for important moments. The `ILogger` provider works identically in console and Service.

### Media / managed GStreamer

- `gstreamer-sharp` (bindings to GStreamer 1.29+).
- `gst-rtsp-server-sharp` for the Source RTSP server.
- GStreamer runtime/plugins:
  - Source: capture (`mediafoundationsrc`, `wasapisrc`, `decklinkvideosrc`/`decklinkaudiosrc` optionally), encode (`nvav1enc` | `qsvav1enc` | `amfav1enc` | `rav1enc` for AV1 — SW fallback in bundled GStreamer, see [ADR-0014](docs/adr/0014-gstreamer-1-24-lts-pin-rav1e-sw-av1.md); AMD AMF — [ADR-0067](docs/adr/0067-amd-amf-hardware-encoder-support.md); `nvh264enc` | `qsvh264enc` | `mfh264enc` | `amfh264enc` | `x264enc` for H.264; `opusenc`; `fdkaacenc` / `avenc_aac`), RTP payloading (`rtpav1pay`, `rtph264pay`, `rtpopuspay`, `rtpmp4apay`), `gst-rtsp-server`, preview/levels (`level`).
  - Receiver: `rtspsrc`, depay/parsers (`rtpav1depay`/`av1parse`, `rtph264depay`/`h264parse`, `rtpopusdepay`/`opusparse`, `rtpmp4adepay`/`aacparse`), `tee`+`queue` fan-out, `cmafmux` per Representation (CMAF / LL-DASH chunked fMP4 per [ADR-0025](docs/adr/0025-cmafmux-with-managed-mpd-writer.md)), `matroskamux` or `mp4mux fragment-duration` for recording.
- Windows media APIs/plugins: Media Foundation, WASAPI, ASIO (where applicable via a plugin), optional DeckLink.

Rationale: GStreamer covers the RTSP/RTP/LL-DASH/media-graph needs in a single media stack. `gstreamer-sharp` reduces the integration to managed-only code and enables packaging without MSVC/CMake.

### Frontend

- `React 19`, `ReactDOM 19`, `TypeScript`, `Vite 7`.
- `dash.js 5.1` in LL-DASH mode (`lowLatencyEnabled: true`, `liveCatchup`, CMAF profile).
- Browser Web Audio API for per-channel mixing (the visible player + hidden `<audio>` elements for the additional audio AdaptationSets).

WebRTC browser APIs are no longer used.

### Storage

- Config files: `source.config.json`, `receiver.config.json`.
- Receiver outputs under `wwwroot`: `recordings`, `dash`.
- No database.

### Build / toolchain

- .NET SDK (`net10.0`).
- Node.js / npm for the React/Vite builds.
- GStreamer SDK / runtime (1.29+) for development and packaging.
- **MSVC and CMake are no longer required** — the native C bridge has been removed.

## Component Deep Dive

### Source.Host (thin)

**Problem:** stand up the Source process boundary with no media logic, so that the same build artifact runs both as a console app and as a Windows Service.

**Behavior:**

- Parses `--config`, `--data-dir`.
- `Host.CreateApplicationBuilder()` + `UseWindowsService()` + registration of services from `RizoCast.Source`.
- Configures the Kestrel listener: the Source API and the local admin UI.
- Maps the Source endpoints and the WebSocket runtime status (delegates to the library).
- Does not open the capture device and does not start RTSP at process start.
- Shutdown is graceful via `IHostApplicationLifetime`; identical in console and Service mode.

**Likely rejected alternatives:**

- Any media logic directly in the Host project: breaks library-first and Service portability.
- Automatic media start at boot: hides hardware failures and breaks the fail-fast/operator-driven runtime.

### RizoCast.Source (library)

**Problem:** implement Source-owned configuration, the capture/codec catalog, hardware detection, runtime state, output metadata, and Source API mapping.

**Behavior:**

- `SourceConfigStore` — atomic writes (`.tmp → File.Replace + .bak`); save with no schema validation and no revision (see [ADR-0010](docs/adr/0010-no-config-validation-trust-operator.md)).
- `SourceRuntimeState` manages Source runtime states and the startup timeline.
- `SourceCaptureCatalogStore` holds the passive catalog, the strict hardware/codec map, and the selected runtime recipes. The codec map includes the encoder element, codec, profile constraints, the hw/sw flag, and availability on the current system.
- `SourceHardwareDetectionService` performs startup/manual hardware detection and blocks conflicting API operations.
- `SourceEndpointMapper` (extension method) maps the Source API, runtime commands, preview, levels, output status, and the RTSP credentials endpoint. The endpoints are wired by the Host project with the single method `app.MapSourceApi()`.

**Important nuances:**

- First-run placeholders are valid-for-save but invalid-for-runtime-start.
- Runtime config writes are forbidden in `starting`, `running`, `stopping`.
- `GET /api/capture/catalog` is passive and does not open hardware.
- `POST /api/capture/reprobe` and rebuild are explicit hardware actions and rebuild the codec map.
- A selected encoder that is absent from the current codec map → fail-fast at runtime start with an explicit error code (`encoder_unavailable`).

**Likely rejected alternatives:**

- Receiver-owned Source config cache: config drift.
- Hardware polling on passive status calls: would open devices unexpectedly.
- Hard-coded device/profile identity matching: forbidden; structured discovery fields and recipes are used.
- Silent encoder substitution when the selected one is unavailable: contradicts fail-fast.

### RizoCast.MediaCore.Source (library, gstreamer-sharp)

**Problem:** turn the Source config into capture/encode/RTSP operations via managed GStreamer with no native layer.

**Behavior:**

- `SourceCaptureMediaService` builds and owns the GStreamer pipeline and the RTSP server via `gstreamer-sharp` + `gst-rtsp-server-sharp`.
- **One shared capture pipeline**, demand-driven, ref-counted. The tee fanout feeds the preview (JPEG snapshot + audio levels) and the RTSP encoder/RTP-pay branches. Hardware is opened by the first consumer (preview viewer or RTSP session) and closed 15 s after the last one leaves. Re-entry into an active pipeline does not re-open the hardware. See [ADR-0011](docs/adr/0011-shared-source-capture-refcount.md).
- Physical hardware is never opened twice.
- Test mode (`videotestsrc`/`audiotestsrc`) does not touch hardware and generates deterministic video/audio.
- The RTSP output uses deterministic payload mapping: `pay0` video, `pay1..payN` audio tracks.
- Encoder elements are selected solely from the codec map entry (`source.config.encoder.video.element`, `...audio.element`); there is no "try another" fallback logic.

**Important nuances:**

- Source preview levels are computed on the raw PCM near capture, before AudioLayout fill / encode.
- Capture audio (S channels) is split into the target `N*C` channels by the rule `target[i] = source[i mod S]`; no silent downgrade. See [ADR-0009](docs/adr/0009-audio-layout-enum-with-cyclic-fill.md).
- The lifetime of GStreamer objects is tied to the service's `IAsyncDisposable` wrapper; the pipeline goes to `NULL` state on shutdown and resources are released deterministically.
- AV1 RTP packetization is performed via `rtpav1pay`. If the plugin is absent from the runtime, the codec map reflects this and AV1 cannot be selected.

**Likely rejected alternatives:**

- Source-side DASH output: only the Receiver emits browser outputs.
- Returning to native C for "finer control": a deployment loss.
- Multiple competing encoder paths in a single runtime: only one enabled encoder per modality.

### Receiver.Host (thin)

**Problem:** provide a single browser-facing host for the WebClient, the Receiver API, and LL-DASH files with no media logic in the Host project.

**Behavior:**

- Supports `--config <path>` and `--data-dir <path>`.
- Configures a single Kestrel listener.
- Serves WebClient static files from `wwwroot`.
- `app.MapReceiverApi()` from the library — maps the Receiver API, the Source proxy, and the LL-DASH static-style endpoints.
- `UseWindowsService()` toggle — same as for Source.

**Likely rejected alternatives:**

- A separate WebClientHost: an extra process/origin and CORS.
- Direct browser access to Source: violates the Receiver-only browser boundary.
- WebRTC signaling endpoints: browser delivery is LL-DASH only.

### RizoCast.Receiver (library)

**Problem:** orchestrate Source control, RTSP ingest, branch startup, live availability, and shutdown.

**Behavior:**

- `ReceiverConfigStore` validates the Receiver config and safe paths under `wwwroot`.
- `SourceApiProxyClient` calls the Source API with bounded timeouts and preserves the Source blackbox boundary.
- `ReceiverRuntimeState` implements startup:
  1. validate config;
  2. connect Source API;
  3. attach to existing Source RTSP or start Source runtime;
  4. wait Source output;
  5. get credentials if required;
  6. RTSP discovery via managed `rtspsrc`/SDP;
  7. start enabled branches (recording, LL-DASH);
  8. verify usable branches.
- Stop stops the branches, disconnects RTSP, finalizes recording artifacts, and best-effort sends a Source stop.

**Important nuances:**

- The Receiver may attach to an already running Source, but stop/shutdown still attempts to stop the Source runtime.
- Branch failures (recording / LL-DASH) may be availability errors as long as there is at least one usable enabled branch.
- A recording failure is critical for runtime integrity.
- There are only two branch categories: `recording` and `dash`. Both are independent consumers of the same RTSP connection (shared `rtspsrc` + `tee`). Neither branch opens a second RTSP session.
- Each branch is enabled/disabled in config independently: you can run only recording, only LL-DASH, or both. A configuration with all branches disabled is invalid for runtime start.
- The branch lifecycle is **synchronous**: a single runtime start brings up all enabled branches atomically (subject to startup gates); a single stop stops them together and finalizes the artifacts. There is no separate per-branch start/stop API.

**Likely rejected alternatives:**

- Receiver reconnect loop: fail-fast instead of hidden recovery.
- Branch-specific RTSP sessions: forbidden due to resource contention and inconsistent media state.
- A static browser codec matrix: the Receiver verifies the real no-transcoding path.

### RizoCast.MediaCore.Receiver (library, gstreamer-sharp)

**Problem:** managed RTSP discovery, ingest, and fan-out into recording/LL-DASH.

**Behavior:**

- One managed consumer pipeline per Receiver runtime, built via `gstreamer-sharp`.
- A single `rtspsrc name=src`.
- `DESCRIBE`/SDP determine the media facts (codec, payload type, channel count, AV1/H.264 profile, Opus channel mapping, AAC config).
- RTP depay/parser stages before the fan-out.
- `tee` + per-branch `queue` for isolation. Recording and LL-DASH are two independent consumers of a single `rtspsrc` connection; neither branch opens a second RTSP session.
- The recording branch writes a local file in one of the containers: MKV (`matroskamux`) or fragmented MP4 (`mp4mux fragment-duration=...`). The container is chosen from the Receiver config; there is no silent fallback between them.
- The LL-DASH branch uses `cmafmux` per Representation + managed `MpdWriter` with CMAF segments, chunked fMP4, target latency 2–4 s ([ADR-0025](docs/adr/0025-cmafmux-with-managed-mpd-writer.md)). The MPD is written to disk under `wwwroot/dash/manifest.mpd` and served by Kestrel directly.
- Branches are enabled independently in config (recording on/off, dash on/off; at least one must be enabled), but the runtime lifecycle is shared: one `start` brings up all enabled branches, one `stop` stops them synchronously and finalizes the artifacts. There is no per-branch start/stop API.

**Important nuances:**

- Video branch waits for first keyframe/non-delta buffer.
- Audio waits for video gate when video exists.
- AAC waits for plausible raw AAC AU boundary.
- AV1 waits for first OBU sequence header + key frame.
- Accepted buffers rebased to zero-based PTS/DTS.
- LL-DASH chunk duration and segment duration are config-driven (defaults: segment 2 s, chunk 200 ms). The Source latency budget is documented.

**Likely rejected alternatives:**

- Separate per-viewer ingest: forbidden.
- Receiver transcoding for browser compatibility: forbidden.
- Trusting Source API descriptors for codec parameters: forbidden.
- A custom managed MPD writer instead of `dashsink2`: **chosen** in the W2.3 pre-work, see [ADR-0025](docs/adr/0025-cmafmux-with-managed-mpd-writer.md). Three blocking gaps in `dashsink2` (no `availabilityTimeOffset`, single audio AdaptationSet, no tunable `chunk-duration`) make the managed `MpdWriter` effectively mandatory.

### RizoCast.Contracts

**Problem:** a single contract boundary for hosts, libraries, and UI.

**Contains:**

- Config contracts and validators.
- Error codes/catalog (including `encoder_unavailable`, `dash_branch_failed`, `recording_overflow`, etc.).
- Runtime status, pipeline steps, media diagnostics.
- Source outputs, capture/codec catalog, status.
- `AudioLayout` (closed enum `NxC` — see [ADR-0009](docs/adr/0009-audio-layout-enum-with-cyclic-fill.md)).
- Live playback availability.
- LL-DASH and recording DTOs. WebRTC DTOs have been removed.

**Likely rejected alternatives:**

- Duplicated per-project DTOs.
- Loose JSON contracts.
- Backward compatibility aliases for stale artifacts.

### WebClient

**Problem:** the primary browser UI via the Receiver.

**Behavior:**

- Tabs: Settings, Player (LL-DASH), Logs/Diagnostics.
- Receiver config edits and Source config edits go through the Receiver API.
- A Settings refresh does not call the Source proxy if the Source API is unreachable.
- Playback uses `dash.js` in LL-DASH mode: a visible `<video>` element for the primary video+audio track and hidden `<audio>` elements for the additional audio AdaptationSets.
- The Web Audio graph assembles the per-channel mix locally in the session. Only the first track/channel is enabled by default.
- The WebRTC UI / transport have been removed.

**Likely rejected alternatives:**

- Source API calls directly from the WebClient.
- Server-side per-user preferences.
- Recording from the browser instead of the Receiver.

### SourceAdminClient

**Problem:** the local Source operations UI.

**Behavior:**

- Tabs: Settings, Preview, Logs.
- Hardware detection progress overlay.
- Fast detect / rebuild map actions.
- Source RTSP start/stop controls.
- Preview image and audio levels polling only while Preview is active.
- Full Source config writes via the Source API; codec selection from the current codec map.

**Likely rejected alternatives:**

- Full hardware admin through Receiver only.
- Always-on preview polling.
- UI-side hardware assumptions by device names.

## API & Contracts

### Source API

- `GET /healthz`
- `GET /readyz`
- `GET /api/config`
- `PUT /api/config`
- `GET /api/capture/catalog`        — includes the codec map
- `POST /api/capture/reprobe`
- `GET /api/capture/hardware-detection/status`
- `POST /api/capture/hardware-detection/rebuild`
- `GET /api/capture/status`
- `GET /api/capture/preview`
- `GET /api/capture/levels`
- `GET /api/outputs/status`
- `POST /api/outputs/rtsp/credentials`
- `GET /api/runtime/status`
- `GET /api/state/ws`                  — the single admin state feed (snapshot + targeted updates + levels; [ADR-0065](docs/adr/0065-single-state-websocket.md))
- `POST /api/runtime/start`
- `POST /api/runtime/stop`
- `POST /api/runtime/restart`

### Receiver API

- `GET /healthz`
- `GET /readyz`
- `GET /api/config`
- `PUT /api/config`
- `GET /api/auth/me`
- `GET /api/runtime/status`
- `GET /api/runtime/status/ws`
- `POST /api/runtime/start`
- `POST /api/runtime/stop`
- `POST /api/runtime/restart`
- `GET /api/live`
- `GET /api/live/dash`               — LL-DASH MPD URL + availability
- `GET /api/recordings`
- recording metadata/file endpoints
- `/api/source/*` typed Source proxy endpoints
- LL-DASH segments/MPD are served under `/dash/*` by Kestrel from `wwwroot/dash`.

WebRTC endpoints (`/api/webrtc/*`) have been removed.

### Contract rules

- Config writes are full-document writes; revision/validation have been removed (see [ADR-0010](docs/adr/0010-no-config-validation-trust-operator.md)).
- Existing invalid config fails fast.
- Missing config creates default config.
- `auth.mode` (HTTP/admin) valid only as `disabled`.
- TLS is operator-provisioned or app-generated per [ADR-0037](docs/adr/0037-tls-for-http-ws-rtsp-surfaces.md)/[ADR-0055](docs/adr/0055-unified-secure-mode-receiver-toggle-and-sourcelink-redesign.md); `null` ⇒ plaintext.
- **RTSP basic-auth** ([ADR-0071](docs/adr/0071-rtsp-basic-auth.md)): `rtsp.credentials.mode = "basic"` enforces a single per-server `GstRTSPAuth` basic token (one credential pair for the whole Source, role `rizocast-user`, no anonymous default token → unauthenticated clients get RTSP 401), orthogonal to TLS (plaintext RTSP or RTSPS). Matrix: {none → no auth}, {TLS-only → cert + anonymous token}, {basic → basic token, 401 otherwise}, {basic+TLS → cert + basic}. Empty username/password with `mode == "basic"` → fail-fast `auth_credentials_missing` at attach. Third-party clients connect via `rtsp://user:pass@host:port/devices/<name>`. The Receiver forwards basic via `rtspsrc` `user-id`/`user-pw` element properties (never in the URL).
- Receiver `recording.root` and `dash.root` must be relative safe paths under `wwwroot`.
- A Receiver config with all branches disabled is invalid for runtime start.
- `AudioLayout` (closed enum `NxC`, see [ADR-0009](docs/adr/0009-audio-layout-enum-with-cyclic-fill.md)) is immutable for a runtime session.
- Receiver `runtimeArtifactId` derives from `rx-*` by replacing prefix with `runtime-*`.
- `maxViewers` is interpreted as an advisory cap on concurrent LL-DASH HTTP connections; hard limits are at the Kestrel level.

## Data Flow & Logic

### Source startup and hardware detection

```text
Source.Host starts
  -> load/create config
  -> configure API/admin listeners
  -> register services from RizoCast.Source
  -> hardware detection service runs startup detection
  -> codec map built (encoder availability included)
  -> UI/API can report detection status
```

Startup hardware detection may be full or fast depending on whether a hardware map exists. While detection is running, conflicting config/capture/runtime operations are rejected with an explicit service unavailable/conflict status.

### Source RTSP runtime

```text
POST /api/runtime/start
  -> validate Source config and selected recipes (encoder must be in codec map)
  -> mark runtime starting
  -> build managed GStreamer pipeline (gstreamer-sharp)
  -> start gst-rtsp-server-sharp factory/output
  -> RTSP client connects
  -> open/reuse shared capture producer
  -> encode and RTP payload (AV1+Opus or H.264+AAC depending on config)
  -> RTSP output running
```

Important: process start and passive status calls do not open hardware. Hardware is opened by the first consumer (the Preview tab or an RTSP session) via `ICaptureLifecycle.AcquireAsync`; concurrent consumers share a single pipeline through `tee`; the pipeline is closed after a 15 s grace once the last consumer leaves. See [ADR-0011](docs/adr/0011-shared-source-capture-refcount.md).

### Receiver runtime start

```text
POST /api/runtime/start
  -> validate Receiver config
  -> Source API status
  -> attach or start Source runtime
  -> wait Source output status
  -> get RTSP credentials if required
  -> managed RTSP DESCRIBE/SETUP/PLAY via gstreamer-sharp rtspsrc
  -> derive media shape from RTSP
  -> start shared consumer pipeline (tee + queues)
  -> start enabled branches (recording, dash)
  -> verify at least one usable branch
  -> mark Receiver running
```

### Recording pipeline

```text
shared RTSP ingest
  -> depay/parser
  -> startup gate (keyframe / AAC AU / AV1 sequence header)
  -> timestamp zero-point normalization
  -> matroskamux or fragmented mp4mux
  -> recording file
  -> metadata.json + index.json
```

Recording is not per-viewer. It belongs to Receiver runtime session.

### LL-DASH pipeline

Implementation per [ADR-0025](docs/adr/0025-cmafmux-with-managed-mpd-writer.md): `cmafmux` per Representation + managed `MpdWriter` in `RizoCast.MediaCore.Receiver.Dash`. `dashsink2` rejected (no `availabilityTimeOffset`, single audio AdaptationSet, no tunable `chunk-duration`).

```text
shared RTSP ingest
  -> depay/parser/gates
  -> [video tee] -> cmafmux (video)  -> appsink -> wwwroot/dash/v0/init.mp4 + N.m4s
  -> [audio[i] tee] -> cmafmux (a[i]) -> appsink -> wwwroot/dash/a<i>/init.mp4 + N.m4s    (one chain per AudioLayout NxC track)
  -> managed MpdWriter rewrites wwwroot/dash/manifest.mpd on every fragment boundary
  -> Kestrel serves /dash/* directly
  -> WebClient dash.js LL-DASH playback (target latency 2-4 s, lowLatencyEnabled engaged via ServiceDescription)
```

Each `cmafmux` instance is one per Representation (1 video + N audio per AudioLayout `NxC`). `appsink emit-signals=true sync=false max-buffers=1 drop=false` delivers the init segment + media chunks to a managed sink, which writes to disk atomically (`.tmp → File.Replace` for init, append + close-on-fragment-boundary for media). The managed `MpdWriter` holds the per-Representation segment timeline and writes the LL-DASH MPD with `availabilityTimeOffset`/`<ServiceDescription><Latency target/min/max>`/per-track AdaptationSets, which dash.js needs to engage `lowLatencyEnabled` catch-up.

### Browser audio layout flow

The `AudioLayout` enum (`NxC`) is published in `/api/live` and the DASH metadata. The browser knows `N` audio tracks and `C` channels in each from the enum, splits the audio via Web Audio, and applies session-local gain/enable controls. The server does not persist viewer mix settings. See [ADR-0009](docs/adr/0009-audio-layout-enum-with-cyclic-fill.md).

## Edge Cases & Nuances

- The Receiver must not obtain media-flow metadata from Source API side channels.
- The Receiver must use the RTSP SDP/media flow as the truth for codec and RTP shape.
- Recording and LL-DASH must start/stop from one shared managed consumer pipeline.
- A branch-local `rtspsrc` is forbidden.
- After successful VLC validation the Source RTSP flow is frozen; further changes require explicit permission.
- Preview and RTSP share a single shared capture pipeline through `tee`; a second hardware path is forbidden (see [ADR-0011](docs/adr/0011-shared-source-capture-refcount.md)).
- Source local preview levels are measured before AudioLayout fill / encode.
- Capture audio (S channels) is split into the `N*C` AudioLayout channels cyclically (`target[i] = source[i mod S]`); silent downgrade is forbidden.
- Source/Receiver runtime failures must surface the failed step and error code in runtime status.
- The LL-DASH branch may be unavailable while recording is usable — the runtime stays in degraded availability.
- If all enabled branches are unusable, the Receiver fails fast.
- The AAC Receiver path needs an SDP codec config; a missing usable AAC SDP config is a startup failure for that path.
- The AV1 Receiver path requires a sequence header / key frame gate.
- Initial AAC fragments from a live join may be partial and must be gated.
- Initial video delta frames must be dropped until the keyframe gate opens.
- The recording branch cannot silently drop buffers; overflow → fail runtime.
- LL-DASH may drop the oldest live buffers under pressure and report diagnostics.
- A selected encoder absent from the current codec map → `encoder_unavailable` fail-fast.
- `maxViewers = null` means no configured cap; resource exhaustion may still fail explicitly.
- Recording/DASH retention and repair are the operator's responsibility.
- gstreamer-sharp / gst-rtsp-server-sharp lifecycle: all pipeline objects are owned by managed wrappers; shutdown moves the pipeline to `NULL` state before process exit to avoid resource leaks in the GStreamer runtime.

## Phasing / Implementation Priority

Implementation proceeds in strict order. Each phase has an explicit acceptance criterion before the next one starts.

**Phase 1 — Source up to VLC.** The priority phase. Split into two sub-stages with independent acceptance gates.

**Phase 1a — Discovery & configuration via web UI.** Hardware detection and the Source config are available without the media plane.
1. `RizoCast.Contracts`: the minimally sufficient set — config schema (Source), error codes, runtime status, capture/codec catalog DTOs, `AudioLayout`.
2. `Source.Host` (thin) + `RizoCast.Source` library: config store, runtime state machine, hardware detection, codec map, Source API endpoints (without runtime start/stop media), local admin listener split.
3. SourceAdminClient slice for configuration: Settings tab + hardware detection / rebuild controls + Logs. Media plane endpoints (`runtime/start`, preview, levels) may be stubbed or return `not_ready`.
4. **Acceptance 1a:** the operator opens SourceAdminClient, runs hardware detection, sees the capture catalog and codec map, and saves a valid Source config with the selected encoder set. Hardware is not opened on process start or passive status calls.

**Phase 1b — RTSP media plane and VLC validation.** The media flow is built on top of a stable Phase 1a.
5. `RizoCast.MediaCore.Source` via `gstreamer-sharp` + `gst-rtsp-server-sharp`: **a shared capture pipeline with ref-counted lifecycle and 15 s grace close** ([ADR-0011](docs/adr/0011-shared-source-capture-refcount.md)). Tee fanout: RTSP encoder/RTP-pay branch + preview branches (JPEG snapshot + `level` audio levels). Encoder presets AV1+Opus primary, H.264+AAC fallback.
6. SourceAdminClient gains a Preview tab (JPEG image + audio levels, 10 Hz polling) and runtime force-open / stop controls (if decided in the Phase 1b plan).
7. **Acceptance 1b:** an external VLC client connects to the Source RTSP endpoint and plays the selected preset (AV1+Opus and H.264+AAC) without artifacts. Test mode also plays in VLC. Once this gate passes, the Source RTSP/capture flow is frozen as a contract.

**Phase 2 — Receiver up to LL-DASH in the browser.**
6. Receiver contracts, `Receiver.Host` (thin) + `RizoCast.Receiver` library.
7. `RizoCast.MediaCore.Receiver`: shared `rtspsrc` consumer, recording branch with keyframe/AAC/AV1/timestamp gates and metadata/index artifacts.
8. LL-DASH branch via `cmafmux` + managed `MpdWriter` ([ADR-0025](docs/adr/0025-cmafmux-with-managed-mpd-writer.md)), Kestrel serving `/dash/*`.
9. WebClient: dash.js LL-DASH playback + Web Audio graph + Settings tab.
10. **Acceptance:** Chrome plays LL-DASH with target latency 2–4 s from Source capture to browser, recording files are valid, and on stop the runtime artifacts finalize correctly.

**Phase 3 — Operational hardening.**
11. Publish packaging for frontend, host, GStreamer runtime, launcher.
12. Windows Service hosting verification (the same build under `sc.exe create`).
13. Failure-mode coverage: encoder lost mid-run, RTSP drop, recording disk pressure, LL-DASH stall.

Multi-source, multi-machine, real auth, TLS, ICE/TURN are future phases outside the current scope.

## Infrastructure Requirements

### Development machine

- Windows x64.
- A .NET SDK compatible with `net10.0`.
- Node.js/npm for React/Vite builds.
- GStreamer SDK/runtime 1.29+ (msvc-compatible build) for development and packaging.
- `gstreamer-sharp` and `gst-rtsp-server-sharp` NuGet packages pinned to a fixed version.
- Capture hardware drivers/plugins as needed.
- Chrome for AV1 / LL-DASH playback validation (a current version with AV1 software decode).
- VLC for Source RTSP validation.

MSVC and CMake are no longer required.

### Runtime / test artifact

- Compatible .NET runtime.
- Chrome for WebClient playback testing.
- Published Source/Receiver artifacts include:
  - the host executable (single binary; .NET);
  - the packaged `gstreamer` runtime/plugins (including `nvav1enc`/`qsvav1enc`/`rav1enc`, the `nvh264enc` family, `opusenc`, `avenc_aac`, `cmafmux` from `gstisobmff`, `gst-rtsp-server`);
  - the managed `gstreamer-sharp` assemblies;
  - the `run.bat` launcher, which prepends the packaged GStreamer paths.

### CI/CD and publish

The current repo contains no active workflows.

Expected publish path:

```text
publish-source.bat
  -> build SourceAdminClient (vite)
  -> dotnet publish Source.Host (-> includes RizoCast.Source, RizoCast.MediaCore.Source, gstreamer-sharp)
  -> package Source GStreamer manifest
  -> emit run.bat

publish-receiver.bat
  -> build WebClient (vite)
  -> dotnet publish Receiver.Host (-> includes RizoCast.Receiver, RizoCast.MediaCore.Receiver, gstreamer-sharp)
  -> package Receiver GStreamer manifest
  -> emit run.bat
```

Publish must fail-fast if required GStreamer plugins or runtime inputs are missing.

### Hosting modes

- Console: `run.bat` launches the host directly.
- Windows Service (Source): the portable bundle emits `install-service.bat` / `uninstall-service.bat` (require admin) — wrappers over `sc.exe create RizoCast.Source binPath= "\"<path>\Source.Host.exe\" --config <...>" start= demand obj= LocalSystem` / `sc.exe delete`. The service name matches `options.ServiceName` in `Source.Host/Program.cs`. No changes to the libraries are required — `UseWindowsService()` detects the SCM context. `Main` anchors `Environment.CurrentDirectory` to the EXE directory (`AppContext.BaseDirectory`) before resolving paths, otherwise the service (CWD = `System32`) would resolve the relative `./data/` outside the bundle. **Caveat:** services run in Session 0, where local capture hardware (camera/microphone) may be unavailable — hence the default `start= demand`; the operator enables auto-start after verifying capture in service mode (Phase 3 operational hardening). Receiver is the same via `sc.exe` manually (the bat wrappers are Source-only for now).

### Scaling model

- Multiple Receiver instances can manage a single Source.
- Multiple Web Clients can use the same Receiver runtime.
- LL-DASH output is shared between viewers (HTTP).
- Multi-source, multi-machine, real auth, TLS, and service supervision are future phases.

## Replication Guide

1. Create the shared contracts (Source-first slice): config schemas, validators, error catalog, runtime status, audio layout, Source DTOs including the codec map. Receiver DTOs are added in Phase 2.
2. Create a thin `Source.Host` on ASP.NET Core with `--config`, `--data-dir`, and the `UseWindowsService()` toggle. Move all non-infrastructure logic into `RizoCast.Source`.
3. Implement the atomic config store (`.tmp → File.Replace + .bak`) and runtime write gates. Schema validation and revision check have been removed (see [ADR-0010](docs/adr/0010-no-config-validation-trust-operator.md)).
4. Implement the Source API mapping (extension method from the library), the local admin listener split, and the Source runtime state machine.
5. Implement the capture catalog, the strict hardware map, the codec map with encoder availability, passive catalog reads, and explicit reprobe/rebuild.
6. SourceAdminClient slice for Phase 1a: Settings + hardware detection / rebuild + Logs.
7. **Validation gate 1a:** the operator runs detection via the web UI, sees the catalog/codec map, and saves a valid Source config. Hardware is not opened on passive calls.
8. Implement `RizoCast.MediaCore.Source` via `gstreamer-sharp`: shared capture pipeline + tee + `ICaptureLifecycle` (ref-count + 15 s grace), preview branches (JPEG + level), encoder bus (AV1+Opus and H.264+AAC), RTSP server via `gst-rtsp-server-sharp`. Add the SourceAdminClient Preview tab. See [ADR-0011](docs/adr/0011-shared-source-capture-refcount.md).
9. **Validation gate 1b:** VLC to Source RTSP in both codec presets and test mode.
10. Create a thin `Receiver.Host` + `RizoCast.Receiver`: Source API client, typed Source proxy endpoints, Receiver runtime orchestration.
11. Implement `RizoCast.MediaCore.Receiver` via `gstreamer-sharp`: shared `rtspsrc` consumer pipeline, recording branch (keyframe/AAC/AV1/timestamp gates), LL-DASH branch via `cmafmux` per Representation + managed `MpdWriter` ([ADR-0025](docs/adr/0025-cmafmux-with-managed-mpd-writer.md)).
12. WebClient via the Receiver-only API, dash.js LL-DASH playback, Web Audio graph.
13. **Validation gate:** Chrome LL-DASH playback from Source to browser, 2–4 s latency, recording finalization.
14. Publish packaging for frontend, host, and GStreamer runtime. Verify Windows Service hosting on the same build.

## Contextual Instructions for AI Generator

- Respect the Source/Receiver ownership boundaries.
- **Library-first.** Host projects contain only bootstrap; all domain and media logic is in the libraries. The same applies to endpoint mapping — exposed as an extension method from the library.
- Do not add fallback behavior without an explicit request. In particular: silent codec/encoder substitution is forbidden.
- Fail fast on invalid config, a missing media dependency, an unsupported codec, a bad path, or an unusable branch.
- The Receiver must not take media facts from the Source API, config, descriptors, sidecars, or cache.
- Receiver media truth: RTSP `DESCRIBE`, `SETUP`, `PLAY`, RTP/caps/buffers.
- Recording and LL-DASH must use a single shared `rtspsrc`.
- Receiver-side transcoding is forbidden.
- Do not hard-code hardware names, device names, VID/PID, GUID fragments, profile IDs, or opaque identity values.
- The Source RTSP/capture/media flow is built within Phase 1; after VLC validation it becomes a frozen contract — changes only with explicit permission.
- The browser-facing API stays on the Receiver.
- SourceAdminClient stays the local Source UI.
- LL-DASH channel mix settings stay browser-session-local.
- Auth/TLS stay disabled placeholders.
- The native C bridge and `RizoCast.GstBridge` must not be mentioned in the new implementation.
- **No backward-compatibility code during development.** The project is at the green-field stage: "old versions" do not exist. Legacy/deprecated/v1-alias fields in DTOs, config migrations from non-existent previous formats, double-writes for compatibility, conditional branches for "if old schema", and fallback parsers for stale names are forbidden. There is always one contract — the current one. When the contract changes, the old code is deleted, not marked obsolete.
- The publish artifact must include the host executable, the managed `gstreamer-sharp` assemblies, the packaged GStreamer runtime/plugins, and the launcher.

## Open Issues

These questions do not block Phase 1 but must be closed during implementation.

1. **AV1 in Safari.** Safari supports AV1 only on newer Apple Silicon with hw-decode. Policy: the Source publishes a single selected codec set, no-transcoding. Clients without support for the selected codec are the client's responsibility. Confirm or decide on a documented browser support matrix.
2. **`dashsink2` multi-audio AdaptationSet.** Closed by [ADR-0025](docs/adr/0025-cmafmux-with-managed-mpd-writer.md) 2026-05-18 — `dashsink2` replaced by `cmafmux` per Representation + managed `MpdWriter`. Multi-track audio is published as a separate `<AdaptationSet>` per AudioLayout track.
3. **`gstreamer-sharp` version.** Pin a specific `(GStreamer runtime, gstreamer-sharp NuGet)` pair after choosing the target GStreamer 1.29.x release line. This pair determines the presence of `cmafmux` (gst-plugins-rs `gstisobmff.dll`), `rtpav1pay`/`depay`, and the stability of `gst-rtsp-server-sharp`.
4. **AV1 RTP packetization stability.** `rtpav1pay`/`rtpav1depay` were historically draft. Before closing Phase 1, verify that the VLC scenario is actually stable on the chosen GStreamer branch; otherwise switch to H.264+AAC as the default and keep AV1+Opus as opt-in.
5. **LL-DASH cap enforcement.** `maxViewers` is advisory — should it be hard-limited via Kestrel connection limits or kept purely informational? Decided based on the Phase 2 load-test results.
