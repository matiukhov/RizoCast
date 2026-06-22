# 0065. Single state WebSocket for Source admin (`/api/state/ws`)

- Date: 2026-06-20
- Status: Proposed

## Context

The SourceAdminClient previously read host state through **four** separate mechanisms:

1. `useRuntimeStatus` WebSocket → `/api/runtime/status/ws` — header runtime badge.
2. `CaptureFeedProvider` WebSocket → `/api/capture/feed/ws` — status bar capture state.
3. React Query REST GETs — `config`, `sources`, `devices`, `catalog`, `monitors`,
   `hardware-detection` — loaded on page mount, not refreshed on reconnect.
4. Per-device `setInterval` REST poll → `GET /api/devices/{name}/levels` (~5 Hz) while a preview
   modal is open.

Two structural problems: the REST reads (3) were not refreshed on a Source host restart, leaving the
UI stale until a manual page reload; and the two WebSockets duplicated near-identical
reconnect/backoff machines. An additional drift risk was documented in code: `CaptureFeedBroadcaster`
re-implemented `CaptureEndpoints.GetStatus` independently.

**Levels on a WebSocket had been considered before.** [ADR-0057](0057-split-source-pools-per-device-processing.md)
(d) removed the old per-source levels surface (`GET /api/capture/levels` and the levels messages from
`/api/capture/feed/ws`) because it was a wide fan-out — every source's levels were pushed
continuously to every connection at 10 Hz regardless of whether the client cared. The levels here are
different: they are *device-scoped* and gated by an explicit per-connection `subscribe-levels` message
(one device at a time in practice, matching the single-preview-modal UI constraint), so the fan-out
concern no longer applies. The control-vs-media-plane invariant is entirely unaffected — this is the
admin↔Source control plane, not Receiver↔RTSP media-fact sourcing.

## Decision

Replace the two admin WebSockets and their broadcasters with a single **`GET /api/state/ws`**
endpoint backed by a singleton **`StateFeedBroadcaster`**. The old sockets
(`/api/runtime/status/ws`, `/api/capture/feed/ws`) are removed outright — no aliases, no redirects
(greenfield, CLAUDE.md §"No backward-compatibility code").

### Message protocol

Envelope: `{ "type": <string>, "data": <payload> }` (unchanged from prior broadcasters).

**Server → client:**

| `type` | `data` | Emitted when |
| --- | --- | --- |
| `snapshot` | `StateSnapshot` — full slice set | On every (re)connect, immediately. |
| `config` | `ConfigUpdate` — config + sources + devices | On `ISourceConfigStore.ConfigChanged`. |
| `catalog` | `CaptureCatalog` | After reprobe/rebuild completes. |
| `monitors` | `CaptureCatalogMonitors` | Alongside `catalog` (re-enumerated together). |
| `detection` | `HardwareDetectionStatus` | On `IHardwareDetectionService.StatusChanged` (new event). |
| `runtime` | `RuntimeStatus` | On `IRuntimeStateProvider.StateChanged`. |
| `capture` | `CaptureStatus` | On `ICaptureLifecycle.Changed`. |
| `levels` | `DeviceLevelsMessage` — `{ deviceName, levels }` | ~10 Hz, only while ≥1 subscription for that device exists on this connection. |

**Client → server:**

| `type` | `data` | Effect |
| --- | --- | --- |
| `subscribe-levels` | `{ deviceName }` | Start streaming `levels` for that device on this connection. |
| `unsubscribe-levels` | `{ deviceName }` | Stop streaming. |

### Anti-drift

The snapshot and per-update builders call the **same** `StateProjections` functions that the REST GET
endpoints use. The old `CaptureFeedBroadcaster` duplicated `CaptureEndpoints.GetStatus` (the code
noted the drift risk); that divergence is eliminated.

### New wire DTOs (in `RizoCast.Contracts.Source`)

- **`StateSnapshot`** — one field per slice (`Config`, `Sources`, `Devices`, `Catalog`, `Monitors`,
  `Detection`, `Runtime`, `Capture`); reuses the same per-domain DTOs the REST endpoints return.
- **`ConfigUpdate`** — `Config + Sources + Devices` always travel together because both projections
  are derived from the same `ConfigChanged` event.
- **`DeviceLevelsMessage`** — `{ DeviceName, Levels }` thin wrapper around `DeviceLevelsResponse`.

All three are registered in `RizoCastJsonContext` for source-gen serialization.

### `VirtualDevice.Id` — stable edit-target identity

A stable identifier field **`Id`** (`dev-` + 4 lowercase hex) is added to `VirtualDevice`. The UI
previously addressed edit/delete targets by array index; because the config now updates live across
all tabs, an open editor holding a stale index could write to the wrong row if another tab reordered
the array concurrently. Editors now resolve their target by `id` at Save/Delete time.

- **`name` stays the RTSP mount segment and display label** — unaffected. `Id` is the internal UI
  identity only and is **not** part of any mount path (Receiver still resolves by name/mount,
  [ADR-0044](0044-multi-mount-rtsp-virtual-devices.md)).
- **Minting is server-authoritative.** The `SourceConfigStore` mints any missing `id` on load and on
  every `WriteAsync`; every snapshot/config push the UI receives carries populated ids, so all tabs
  agree on the same identity. The client `newVirtualDevice` function mints one for a brand-new
  device it creates locally (it is the store's backstop for anything still missing on the wire).
- `Id` is nullable (`string?`) on the C# side so legacy `source.config.json` files without an `id`
  field still deserialize; the store normalizes `Current` to always carry one before any push or
  projection.
- Concurrent-edit policy: **last-writer-wins** (unchanged, [ADR-0010](0010-no-config-validation-trust-operator.md)).

### REST GET endpoints stay

`GET /api/config`, `/api/sources`, `/api/devices`, `/api/capture/catalog`, `/api/capture/monitors`,
`/api/capture/hardware-detection/status`, `/api/runtime/status`, `/api/capture/status`,
`/api/devices/{name}/levels` are retained. The Receiver resolves device mounts live from
`GET /api/devices` on runtime start ([ADR-0044](0044-multi-mount-rtsp-virtual-devices.md)) and the
integration tests probe over HTTP. Only the two admin WebSockets are removed.

### Client side

A new `StateProvider` React context at the App level owns the single WebSocket and holds every state
slice. Reader hooks (`useStateConfig`, `useStateSources`, `useStateDevices`, `useStateCatalog`,
`useStateMonitors`, `useStateDetection`, `useRuntimeStatus`, `useCaptureStatus`,
`useDeviceLevels(deviceName)`, `useConnection`) pull from context. All `useQuery` reads are deleted;
data arrives only from the WebSocket. Writes (commands) remain as `fetch`/`useMutation`; after a
successful PUT the server's `ConfigChanged` push delivers the new state to every tab — no manual
cache invalidation, no optimistic read-slice mutation.

On reconnect the fresh `snapshot` atomically replaces all slices — this is the "re-read all data on
reconnect" requirement, solved for free. The reconnect/backoff schedule (0, 1, 2, 4, 10 s capped) is
preserved from the prior hooks.

### Viewers count in the status bar

`CaptureStatusBar` gains a live **"Viewers: N"** element showing the current RTSP client count,
derived from `RuntimeRtspInfo.Clients` (or the equivalent aggregate across multi-mount device mounts
in the Phase 10 model), updated via the `runtime`/`capture` push.

## Consequences

- A single reconnect atomically re-reads the entire admin state; no stale config after Source host
  restart.
- Multiple browser tabs stay in sync live: any write in one tab (config PUT, start/stop, reprobe)
  broadcasts to all tabs via the fan-out.
- The levels stream returns to a WebSocket — but scoped narrowly (per-device, per-connection, gated
  by explicit subscription) and free of the fan-out concern that drove the ADR-0057 (d) removal.
- `VirtualDevice.Id` is an additive nullable field on the wire; legacy configs without it still
  deserialize, and the store normalizes ids before pushing.
- The `IHardwareDetectionService` gains a new `StatusChanged` event (detection subsystem previously
  had no change notification); this is additive, not a breaking change.
- `CaptureFeedBroadcaster` and `RuntimeStatusBroadcaster` are deleted; `StateFeedBroadcaster`
  replaces them with a single bounded-channel per-connection pump pattern (reused from
  `CaptureFeedBroadcaster`).
- The admin data plane is now exclusively the single WebSocket (`/api/state/ws`). REST GETs remain
  for the Receiver (device-mount resolution, typed source-proxy) and integration tests; MJPEG
  preview (`/api/devices/{name}/preview`) remains on HTTP (media plane, not control).
- Spec: `docs/superpowers/specs/2026-06-20-single-state-websocket-design.md`.
