# Runtime States — Source + Receiver

> Tier 2 reference. Parent TDD §RizoCast.Source + §Data Flow & Logic. **Source section** — Phase 1a/1b authoritative (lifecycle-driven via [ADR-0011](adr/0011-shared-source-capture-refcount.md)). **Receiver section** at bottom — Phase 2 W2.4, orchestrator-driven via `ReceiverRuntimeOrchestrator`.

## States

| State | Description |
| --- | --- |
| `idle` | Process started, config loaded, RTSP server **port bound**. Mount factory **mounted** if config is runnable per [contracts.md §Runnability gate](contracts.md#runnability-gate); otherwise the server listens on the port but `DESCRIBE` returns 404 (no factory). Capture pipeline in `NULL`, hardware **not open**. Default after boot. |
| `starting` | Pipeline in the process of coming up: hardware open → pipeline build → `PLAYING`. Triggered by the **first consumer** via [ADR-0011](adr/0011-shared-source-capture-refcount.md) `ICaptureLifecycle`, not by an endpoint directly. |
| `running` | Capture pipeline in `PLAYING`, hardware open, tee fanout active. One or more consumers (preview viewers + RTSP sessions). Phase 1b. |
| `stopping` | Pipeline in teardown: either after the grace timer expired (last consumer left 15 s ago), or an emergency stop. Phase 1b. |
| `failed` | Terminal-ish state after an error. Pipeline in `NULL`, hardware closed. Recovery — the next `Acquire` brings the pipeline up again. |

Parallel sub-states:
- **hardware detection** (`idle | running`). Detection is orthogonal to runtime state but blocks some operations (see below).
- **capture lifecycle** (`closed | open | grace`). Managed by `ICaptureLifecycle` (ADR-0011): open on the first consumer (preview viewer or RTSP session), grace for 15 s after the last one leaves, closed after grace expiry. Mapping to runtime state: `closed` ↔ `idle`/`failed`, `open` and `grace` ↔ `running`. Details — [ADR-0011](adr/0011-shared-source-capture-refcount.md).

## Transitions

```mermaid
stateDiagram-v2
    [*] --> idle
    idle --> starting: POST /runtime/start
    starting --> running: pipeline up + RTSP listening
    starting --> failed: any startup step error
    running --> stopping: POST /runtime/stop
    running --> failed: pipeline bus error / capture lost
    stopping --> idle: teardown ok
    stopping --> failed: teardown error
    failed --> starting: POST /runtime/start (retry)
    failed --> idle: POST /runtime/stop (no-op cleanup)
```

`POST /api/runtime/restart` = `stop` then `start`, atomic from the client's point of view; the intermediate state is `stopping` → `starting`.

## Pipeline steps (for the `pipelineStep` field)

`starting` walks the steps in order. Each step is a value of the `pipelineStep` field in `GET /api/runtime/status`:

1. `validate-config` — config valid-for-runtime-start? encoder in codec map?
2. `resolve-hardware` — capture device IDs resolve in the hardware map.
3. `open-capture` — physical device open (mediafoundationsrc/wasapisrc/test source).
4. `build-pipeline` — gstreamer-sharp creates elements, links, sets caps.
5. `start-rtsp-server` — `gst-rtsp-server-sharp` binds the mount point.
6. `pipeline-playing` — pipeline moved to `PLAYING`, RTSP factory ready.
7. `rtsp-output` — terminal step for `running` (informational, not transient).

`stopping` steps:

1. `stop-rtsp-server` — disconnect clients, unbind mount.
2. `teardown-pipeline` — pipeline → `NULL`, release.
3. `close-capture` — physical device release.

If a step fails, the state transitions to `failed`, `pipelineStep` stays at the last reached step, and `lastError.pipelineStep` duplicates this for audit.

## Allowed operations per state

| Operation | idle | starting | running | stopping | failed |
| --- | :-: | :-: | :-: | :-: | :-: |
| `GET /api/config` | ✓ | ✓ | ✓ | ✓ | ✓ |
| `PUT /api/config` | ✓ | ✗ `config_write_locked` | ✗ `config_write_locked` | ✗ `config_write_locked` | ✓ |
| `GET /api/capture/catalog` | ✓ | ✓ | ✓ | ✓ | ✓ |
| `POST /api/capture/reprobe` | ✓ | ✗ `hardware_detection_busy` if detection running, otherwise ✗ `runtime_invalid_transition` | ✗ | ✗ | ✓ |
| `POST /api/capture/hardware-detection/rebuild` | ✓ | ✗ | ✗ | ✗ | ✓ |
| `GET /api/capture/preview` | ✗ `preview_unavailable` (until Phase 1b) | ✗ | ✓ | ✗ | ✗ |
| `POST /api/runtime/start` | ✓ | ✗ `runtime_invalid_transition` | ✗ `runtime_already_running` | ✗ | ✓ |
| `POST /api/runtime/stop` | ✗ `runtime_not_running` | ✗ (queued after starting?) → rejected | ✓ | ✗ idempotent return current | ✓ no-op |
| `POST /api/runtime/restart` | like `start` | ✗ | ✓ | ✗ | ✓ |

Phase 1a has no preview/levels (only Phase 1b); in Phase 1a `/api/capture/preview` always returns `preview_unavailable`.

## Hardware detection sub-state

Independent state machine for the hardware detection service:

```mermaid
stateDiagram-v2
    [*] --> hw_idle
    hw_idle --> hw_running: POST /api/capture/hardware-detection/rebuild
    hw_idle --> hw_running: POST /api/capture/reprobe (incremental)
    hw_running --> hw_idle: completed
    hw_running --> hw_idle: failed (status reports last error)
```

While `hw_running`:
- `PUT /api/config` → `hardware_detection_busy`.
- `POST /api/runtime/start` → `hardware_detection_busy`.
- `GET /api/capture/catalog` → ✓, but returns the previous snapshot until completion.

## Startup detection on boot

On process start:
- If there is a persisted hardware map with the current schema → fast detection (verify presence, does not recreate the codec map). State: `hw_running` → `hw_idle`.
- If the map is absent or incompatible → full detection. State: `hw_running` (may take seconds/tens of seconds).
- Conflicting API requests during startup detection return `hardware_detection_busy`.

Algorithm details — [hardware-detection.md](hardware-detection.md).

## Invariants

- Hardware is not opened in `idle`, `starting/validate-config`, `starting/resolve-hardware`. Only starting from `starting/open-capture`.
- Process exit (graceful or SIGTERM): if the state is `running`/`starting`/`stopping`, pipeline teardown to `NULL` and capture device close are performed. SCM stop in Windows Service mode triggers the same path via `IHostApplicationLifetime`.
- `failed` does NOT mean a process crash — the host keeps serving the API. This is a business runtime failure, not a fatal error.
- **Hot-reload on config save** ([ADR-0019](adr/0019-config-change-orchestrator-and-tcp-only.md)). Any successful `PUT /api/config` (as well as the first-boot auto-seed) fires `ISourceConfigStore.ConfigChanged`. `RtspServerHost.OnConfigChanged` — the only subscriber — orchestrates a full recycle along two parallel paths:
  - **GLib main loop:** `gst_rtsp_client_close` for each RTSP client → tear down mount points + server → rebuild server + remount factory with the new launch string.
  - **Threadpool:** `ICaptureLifecycle.RecycleAsync` — cancel the grace timer, call `CapturePipelineHost.CloseAsync` (closes producer pipeline + branches), reset state to `Closed`.
  Hardware is closed; a new consumer (preview poll or RTSP connect) reopens the producer. `CaptureLifecycle` itself is not subscribed to `ConfigChanged` — field diffing was removed, the orchestrator always does a full teardown. The 15-second grace timer ([ADR-0011](adr/0011-shared-source-capture-refcount.md)) is active only for the normal 1→0 refcount transition; on `ConfigChanged` it is cancelled explicitly.
- **RTSP transport — TCP only.** `RtspMediaFactory.SetProtocols(GstRtspLowerTrans.Tcp)` ([ADR-0019](adr/0019-config-change-orchestrator-and-tcp-only.md)). UDP/UDP_MCAST are not advertised in SDP; RTP+RTCP are interleaved over RTSP TCP. Clients (VLC, ffplay) negotiate TCP transport themselves if their default is UDP.
- **TLS fail-fast** ([ADR-0037](adr/0037-tls-for-http-ws-rtsp-surfaces.md)). When `tls` is set, a broken/expired/unreadable cert or wrong `password` → **host boot fails** (Source + Receiver Kestrel + Source RTSP cert load, `tls_cert_load_failed`); on the Receiver side a TLS problem against the Source surfaces as an ingest fault (`rtsps_handshake_failed`) or a proxy fault (`tls_trust_failed`). **Never** a silent plaintext fallback — parity with the `encoder_unavailable` posture (see [error-catalog.md §TLS slice](error-catalog.md#catalog--tls-slice-phase-7-w74)).
- **TLS — boot-only.** The cert is read once at startup (Kestrel finalizes the TLS endpoint on `WebApplication.Build`), so toggling the HTTPS switch in Settings ([ux/source-admin.md §Settings tab](ux/source-admin.md)) applies **only** after restarting `Source.Host` — `PUT /api/config` by itself does not change the transport (the UI shows a persistent "restart Source" hint; no hot-reload, no auto-restart). [ADR-0037](adr/0037-tls-for-http-ws-rtsp-surfaces.md) Decision 4 + [ADR-0054](adr/0054-https-toggle-admin-app-generated-self-signed-cert.md) Decision 4.
- **IP camera — soft-fail, host alive** (Phase 8, [ADR-0038](adr/0038-generalized-video-sourcetype-taxonomy.md)/[ADR-0039](adr/0039-ip-camera-ingest-dual-mode.md)). Behavior on a camera failure branches by mode, but **no path crashes the host or starts a reconnect loop** (CLAUDE.md §Fail fast):
  - **Passthrough** — `RtspServerHost.TryMountFactory` DESCRIBE-probes the camera at mount time (idle). A probe failure (unreachable / codec outside policy) → the factory is **NOT mounted**, a log with a structured `state:"ip_camera_connect_failed"`/`"ip_camera_codec_unsupported"`, the server stays in `idle` (port bound, `DESCRIBE` → **404**) — the same soft-fail posture as `encoder_unavailable` in `TryMountFactory`. The state machine does not transition to `failed`; `ConfigChanged` re-probes on the next save. The producer is **not opened** (passthrough bypasses producer/consumer/inter-channels).
  - **Decode** — `CaptureSourceFactory.BuildIpCameraDecodeSource` builds `rtspsrc→depay→parse→decode→raw` in the producer head. A DESCRIBE/connect failure or an unsupported codec → no first buffer → **producer first-buffer probe timeout** on `AcquireAsync` → **the same failed-runtime path as local capture** (`running → failed` on pipeline bus error / capture lost; recovery — the next `Acquire`). Code mapping — [error-catalog.md §IP camera](error-catalog.md#ip-camera).

## Phase 10 — virtual devices: per-source producer + per-device composition

Phase 10 ([ADR-0042](adr/0042-multi-source-capture-pool.md)/[ADR-0043](adr/0043-inprocess-raw-fanout-composition.md)/[ADR-0044](adr/0044-multi-mount-rtsp-virtual-devices.md)) generalizes the single-producer lifecycle into a **per-pool-source producer + per-device composition pipeline**, without changing the 5-state machine described above (one state per host) — these are runtime-topology invariants underneath it.

- **One producer per pool source** (invariant flip: "one producer owns hardware" → "one producer per pool source", ADR-0042). Each `sources[]` entry builds its own capture→raw chain (reuse `CaptureSourceFactory` per kind: local/ip-decode/desktop video → raw `video/x-raw`; mic → raw PCM at the working rate, ADR-0053). **One hardware open per source**, keyed by `sourceId` via the existing refcount ([ADR-0011](adr/0011-shared-source-capture-refcount.md)) + 15 s grace. A source used by M devices holds M handles; the first acquire opens hardware, the last release → 15 s grace → close (returning the device cancels the grace). One producer survives any failure of a dependent device pipeline.
- **`compose` raw fan-out path** (ADR-0043, extends [ADR-0031](adr/0031-per-consumer-kind-inter-channels.md)). ADR-0031 inter pairs stay 1-writer-1-reader for `{preview, rtsp}`. Composition requires **multi-reader** raw delivery, so the per-source raw chain terminates in an `appsink` → managed **zero-copy fan-out**: each `Gst.Buffer` is **ref'd (not copied)** and pushed into N `appsrc` — one per device consuming this source. PTS verbatim; **no in-place mutation** (ADR-0035/0036 buffer discipline).
- **Per-device composition pipeline** (ADR-0043) — a managed `Gst.Pipeline`, lifecycle-anchored as a consumer branch, **independent** of other device pipelines (a device edit/delete recycles only it; a crash of one does not affect the others). Video: `appsrc` per cell (fed by the fan-out) → `videorate` (device output fps) → `videoscale`/`videoconvert` (quadrant size) → `compositor` (cell geometry from the layout preset) → pinned `video/x-raw,width=W,height=H,framerate=fps/1` → per-device encoder → `pay0`. Audio: per-mic `appsrc` → `deinterleave` → channels in add-order into `interleave` → chunk into `1×C` tracks (≤4 ch/track) → per-track encoder → `pay<videoPayBase>..` (straight concatenation, no `audiomixer`/cyclic-fill). Output framerate pinned → encoder GOP derivation (1.6 s, ADR-0029) is deterministic. **Audio-only device** (0 video, ≥1 audio — [ADR-0058](adr/0058-audio-only-virtual-device.md)): the video lane (compositor/encode/`pay0`) is **not built at all**, the audio payloaders occupy `pay0..payN-1` (`videoPayBase=0`); gst-rtsp-server serves a valid audio-only SDP (one `m=audio`). Mixed/video-only — `videoPayBase=1` (video `pay0`, audio `pay1..`). Symmetrically, video-only (≥1 video, 0 audio) does not build the audio lane.
- **Multi-mount RTSP** (invariant flip: single-mount → multi-mount, ADR-0044). One `gst_rtsp_server` + one `GstRTSPMountPoints`; **one media factory per device** at `/devices/<name>` (managed `RtspMountTable` — `(mountPath→factory)`). The device's composition pipeline lives **inside** the factory media (the launch builds it, the fan-out feeds its `appsrc` on media-configure). The legacy single `/live` local-capture mount is **removed**; the IP-camera passthrough mount stays at `cfg.Rtsp.MountPoint`. A duplicate device name → `device_mount_conflict` (fail-fast, no last-writer-wins).
- **Lifecycle: media-configure acquire / media-unprepared release.** A device mount acquires **one** refcount handle per distinct `sourceId` it uses (`AcquireAsync("compose", "device-<name>-src-<id>")`), on media-configure; held by the device's lifecycle-anchor; releases all handles on media-unprepared (unmount/recycle). M devices on source S → M handles → one open + grace.
- **Per-device recycle.** A config write → the [ADR-0019](adr/0019-config-change-orchestrator-and-tcp-only.md) orchestrator diffs `sources[]` and `devices[]`: per-device add/remove/recycle (`remove_factory(path)`+`add_factory(path)` only for the affected device; kick only the clients of that mount, the other device mounts are untouched). A source-affecting change recycles only the producer of the affected source + the devices depending on it.
- **Failure cascade.** When a source's hardware/producer faults, its `appsink` EOS/errors → each dependent device pipeline faults → **RTSP clients of those devices are kicked**. Sources/devices **outside** the dependency set are not affected. An unresolved source reference (`videoSourceIds[]` / `audioSourceIds[]` does not resolve in its pool, ADR-0057 (a)) → `view_source_unresolved` (loud, not silent); resolves-but-not-runnable / a structural violation (`device.no-sources` when both lanes are empty, `videoSources.count` > 4, an encoder element of a carried lane is empty) → `device_not_runnable` ([error-catalog.md §Virtual devices](error-catalog.md#virtual-devices)). MJPEG preview of an audio-only device → 409 `device_video_absent` (ADR-0058 — levels-only).

---

# Runtime States — Receiver

> Phase 2 W2.4. `ReceiverRuntimeOrchestrator` (`src/RizoCast.Receiver/Runtime/ReceiverRuntimeOrchestrator.cs`) — the only driver of transitions; called from `POST /api/runtime/start|stop|restart` (`RuntimeEndpoints.cs`). State stored in `ReceiverRuntimeState`, transitions go through the `AllowedTransitions` table (mirror of Source's pattern).

## States (Receiver)

The same 5 states as Source: `idle | starting | running | stopping | failed`. Semantics identical. Closed enum — changing an existing value = a breaking wire change.

## Transitions (Receiver)

Mirror Source's 5-state diagram. Authoritative source: the `AllowedTransitions` dictionary in `ReceiverRuntimeState.cs`.

| from \ to | idle | starting | running | stopping | failed |
| --- | :-: | :-: | :-: | :-: | :-: |
| **idle** | — | ✓ | ✗ | ✗ | ✗ |
| **starting** | ✗ | — | ✓ | ✗ | ✓ |
| **running** | ✗ | ✗ (`runtime_already_running`) | — | ✓ | ✓ |
| **stopping** | ✓ | ✗ | ✗ | — | ✓ |
| **failed** | ✓ | ✓ | ✗ | ✗ | — |

`MarkFailed` bypasses the table (faults can land from any state, including Stopping where the table would otherwise reject Failed). The `Failed → Running` shortcut is forbidden — after a fault the operator still goes through Starting's full pipeline-step walk.

## Pipeline steps (Receiver — for the `pipelineStep` field)

8 sub-steps inside `starting`, 3 sub-steps inside `stopping`. Closed enum, ordered:

**Starting walk:**
1. `validate-config` — preflight: at least one branch enabled, `wwwroot/<recording.root>/` and `wwwroot/<dash.root>/` exist if enabled. Surfaces `no_usable_branch` / `recording_root_missing` / `dash_root_missing` (409).
2. `connect-source` — `GET /api/source/runtime/status` via `SourceApiProxyClient`. Surfaces `source_unreachable` (502). Connection scheme (`http`/`https`) derives from the Receiver's unified secure-mode flag (`tls != null`, [ADR-0055](adr/0055-unified-secure-mode-receiver-toggle-and-sourcelink-redesign.md)) — boot-only like the Source's TLS toggle (restart to apply). Secure-mode ON assumes Source is likewise TLS; a secure-mode/Source-scheme mismatch surfaces here (and at `rtsp-discover` for `rtsps`) as `source_unreachable` / `rtsp_connect_failed` — fail-fast, no silent downgrade.
3. `start-source-runtime` — `POST /api/source/runtime/start` if Source is not already `running` (best-effort hint per ADR-0011 — Source's consumer-demand-driven lifecycle activates when rtspsrc connects at step 4 anyway).
4. `rtsp-discover` — `IRtspIngestPipeline.StartAsync` builds the pipeline, `rtspsrc` DESCRIBE/SETUP/PLAY, waits for `no-more-pads`. Surfaces `rtsp_connect_failed` / `rtsp_describe_failed` / `rtsp_stream_timeout` / `rtsp_unexpected_eos` (500).
5. `derive-media-facts` — `MediaFactsSnapshot` populated via `MediaPlaneBridgeHostedService` when ingest fires `MediaFactsResolved`. Defensive check on `CurrentFacts is null`. Surfaces `media_facts_unsupported` (500).
6. `start-branches` — `IBranchManager.StartBranchesAsync` (no-op in W2.3+ — branches attach eagerly in pad-added handlers). Publishes `Recording.ActivePath` + `Dash.ManifestPath` to the snapshot.
7. `verify-branches` — defensive check on a rebuild race. Surfaces `branch_startup_timeout` (500).
8. `running` — terminal step. Outer state flips Idle → Running (via `TryTransitionTo`).

**Stopping walk:**
1. `stop-branches` — `IBranchManager.StopBranchesAsync` (EOS-then-NULL for recording + dash atomically, 5s drain budget).
2. `teardown-rtsp` — `IRtspIngestPipeline.StopAsync` (`rtspsrc` → NULL). RTSP TCP socket closes → Source's gst-rtsp-server fires the `closed` signal → Source decrements its `rtsp`-kind refcount per ADR-0011 → if Source has no other consumers, its own 15s grace timer closes the producer. If Source has an active preview MJPEG consumer (a separate `SourceAdminClient → Preview` tab), its lifecycle handle is preserved — the Receiver's stop must NOT hit unrelated operator surfaces.

The Receiver does NOT call Source's `/api/runtime/stop` in teardown: that endpoint is operator-intent "kill everything" (kicks BOTH RTSP AND preview MJPEG via `PreviewConnectionRegistry.CancelAllAsync`). The Receiver's `_ingest.StopAsync` already correctly signals Source through a natural RTSP disconnect; an explicit POST would add collateral damage with no new information.

After `teardown-rtsp`: `TryTransitionTo(Idle)` + `ClearBranchStatuses` (Recording/Dash sub-statuses → idle, ActivePath/ManifestPath → null).

## Allowed operations per state (Receiver)

| Operation | idle | starting | running | stopping | failed |
| --- | :-: | :-: | :-: | :-: | :-: |
| `GET /api/config` | ✓ | ✓ | ✓ | ✓ | ✓ |
| `PUT /api/config` | ✓ | (ADR-0019) | (ADR-0019) | (ADR-0019) | ✓ |
| `GET /api/runtime/status` | ✓ | ✓ | ✓ | ✓ | ✓ |
| `WS /api/runtime/status/ws` | ✓ | ✓ | ✓ | ✓ | ✓ |
| `POST /api/runtime/start` | ✓ | ✗ `runtime_already_running` (CAS) | ✗ `runtime_already_running` | ✗ `runtime_invalid_transition` | ✓ |
| `POST /api/runtime/stop` | ∅ no-op (202 idle) | ✗ `runtime_invalid_transition` | ✓ | ∅ idempotent | ∅ Failed → Idle direct |
| `POST /api/runtime/restart` | ≡ start | ✗ | ≡ stop + start | ✗ | ≡ start |
| `GET /api/recordings` | ✓ | ✓ | ✓ | ✓ | ✓ |
| `GET /api/dash/status` | ✓ | ✓ | ✓ | ✓ | ✓ |
| `GET /api/live` | ✓ | ✓ | ✓ | ✓ | ✓ |
| `* /api/source/*` (proxy) | ✓ | ✓ | ✓ | ✓ | ✓ |

CAS guard (`_startInFlight` interlocked slot) — two concurrent `POST /start` racing while state is still Idle: the first reservation wins, the second gets 409. Held sticky for the duration of the `StartAsync` invocation (released in `finally`).

## Concurrency (Receiver)

- Transitions serialised through a `SemaphoreSlim` inside `ReceiverRuntimeState`. Lock contention with `PublishMediaFacts`/`PublishFault` (MediaPlaneBridge fires on the ingest bus thread) is bounded to microseconds — same lock, FIFO.
- `_startInFlight` CAS — an independent guard from the state machine lock; prevents two `StartAsync` invocations from racing through the same pipeline-step walk simultaneously even if the outer state is acceptable.
- WebSocket broadcaster — per-connection bounded channel (capacity 32), `DropOldest` under back-pressure. A slow client does not block transition publishes.

## Invariants (Receiver)

- **Receiver `failed` does NOT mean a process crash** — the host keeps serving the API (parity with Source). Recovery: `POST /api/runtime/start` (Failed → Starting allowed) or `POST /api/runtime/stop` (Failed → Idle direct).
- **Control vs media plane** ([CLAUDE.md](../CLAUDE.md)). `connect-source` + `start-source-runtime` — control plane (HTTP). `rtsp-discover` + `derive-media-facts` + `start-branches` + recording/dash writes — media plane (RTSP + GStreamer). `teardown-rtsp` signals Source through the media plane (RTSP TCP close), not the control plane: the Receiver's teardown MUST not affect unrelated operator surfaces (SourceAdminClient preview), whereas Source's `/api/runtime/stop` kicks preview by design.
- **Pipeline-step breadcrumb sticks through MarkFailed.** The step at time-of-fault is preserved in `LastError.PipelineStep`; a secondary teardown failure does NOT overwrite the root cause (`MarkFailed` is a no-op when already in the Failed state).
- **Restoration of branch sub-statuses on teardown.** `ClearBranchStatuses` runs in both paths (clean stop + failed-start cleanup) — Recording/Dash → idle, ActivePath/ManifestPath → null.

## See also

- [api.md](api.md) — endpoint shapes and which codes transition blocks return.
- [error-catalog.md](error-catalog.md) — codes `runtime_invalid_transition`, `config_write_locked`, etc.
- [hardware-detection.md](hardware-detection.md) — details of the detection sub-state (Source-only).
- [ADR-0011](adr/0011-shared-source-capture-refcount.md) — Source lifecycle is consumer-demand-driven, Receiver lifecycle is orchestrator-driven. Two different paradigms by design.
- TDD §Edge Cases & Nuances — startup gates on the Receiver branch consumer side (H.264 IDR / AV1 sequence header / audio-waits-for-video).
