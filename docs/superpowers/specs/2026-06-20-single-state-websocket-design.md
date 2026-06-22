# Design: Single state WebSocket for Source admin

**Date:** 2026-06-20
**Status:** Draft (awaiting operator review)
**Scope:** SourceAdminClient data/control plane + Source host status broadcasters. Receiver/WebClient untouched.

## 1. Problem / motivation

The SourceAdminClient today reads host state through **four** mechanisms:

1. `useRuntimeStatus` WebSocket → `/api/runtime/status/ws` (`RuntimeStatus`) — header badge.
2. `CaptureFeedProvider` WebSocket → `/api/capture/feed/ws` (`CaptureStatus`) — status bar.
3. React Query REST GETs — `config`, `sources`, `devices`, `catalog`, `monitors`, `hardware-detection`.
4. Per-device `setInterval` REST poll → `/api/devices/{name}/levels` (~5 Hz) while a preview is open.

Two of these (3 and 4) are **not refreshed on reconnect**, so after a Source host restart the
config/devices/catalog data goes stale until a manual reload. The two WebSockets also duplicate a
near-identical reconnect/backoff machine, and the capture broadcaster duplicates the REST
`GetStatus` builder (drift risk flagged in code).

**Goal:** collapse all of this to **one** connection. A single WebSocket is the sole source of every
data read and every live update. REST remains only for commands (PUT/POST) and the MJPEG preview
`<img>`.

## 2. Decisions locked with the operator

- **Scope of the channel:** the entire control/data plane — `config`, `sources`, `devices`,
  `catalog`, `monitors`, `detection`, `runtime` status, `capture` status, **and** device audio
  `levels`.
- **Initial load:** delivered by the WebSocket's first message (a full `snapshot`). No REST GET on
  page load.
- **Levels over the WS:** the per-device audio levels stream moves onto this socket (resurrected from
  the W10.9 removal — see ADR note in §8), gated by an explicit subscription.
- **Message protocol:** granular (snapshot + targeted per-domain updates + a separate `levels`
  type), not a single fat "everything" message on every change (that would push config/catalog at
  the 10 Hz levels cadence).
- **Multi-tab:** multiple browser tabs open at once must work correctly.
- **Edit-target identity:** editors address their target by a stable **`id`**, never by array
  index. Pool sources already carry `id`; `VirtualDevice` gains a new stable `id` (its `name` stays
  the mount segment / display label).
- **Concurrent-edit policy:** last-writer-wins, no guard (consistent with ADR-0010).
- **Viewers:** the status bar must show the current viewer (RTSP client) count, live.

## 3. Endpoint & wire protocol

Single socket: **`GET /api/state/ws`**. The two existing admin sockets
(`/api/runtime/status/ws`, `/api/capture/feed/ws`) and their broadcasters are **removed** — green
field, no backward-compat (CLAUDE.md §"Никакого backward-compatibility кода").

Envelope is unchanged: `{ "type": <string>, "data": <payload> }`.

### Server → client

| `type` | `data` | Emitted when |
| --- | --- | --- |
| `snapshot` | `{ config, sources, devices, catalog, monitors, detection, runtime, capture }` | On every (re)connect — full state, immediately. |
| `config` | `{ config, sources, devices }` | On `ISourceConfigStore.ConfigChanged` (raw config + its two derived projections always travel together). |
| `catalog` | `CaptureCatalog` | After reprobe/rebuild completes. |
| `monitors` | `CaptureCatalogMonitors` | Alongside `catalog` (re-enumerated together). |
| `detection` | `HardwareDetectionStatus` | On hardware-detection state change. |
| `runtime` | `RuntimeStatus` | On runtime state-machine change. |
| `capture` | `CaptureStatus` | On `ICaptureLifecycle.Changed`. |
| `levels` | `{ deviceName, levels }` | ~10 Hz, only while ≥1 subscription for that device exists on the connection. |

### Client → server

| `type` | `data` | Effect |
| --- | --- | --- |
| `subscribe-levels` | `{ deviceName }` | Start streaming `levels` for that device on this connection. |
| `unsubscribe-levels` | `{ deviceName }` | Stop streaming. |

DevicesPage shows at most one preview modal at a time, so a connection subscribes to at most one
device — but the server tracks subscription **per connection**, so the design is not coupled to that
UI constraint.

## 4. Server architecture

A new singleton **`StateFeedBroadcaster`** (in `RizoCast.Source`) replaces both
`RuntimeStatusBroadcaster` and `CaptureFeedBroadcaster`. It:

- Subscribes once (construction) to the existing change events: `ISourceConfigStore.ConfigChanged`,
  `ICaptureLifecycle.Changed`, the runtime-state change event, and the hardware-detection change
  event. **Where a subsystem has no change event today** (to be confirmed during implementation —
  detection state in particular), add a minimal change notification rather than server-side polling.
- On a new connection: builds and sends `snapshot`, then keeps the connection's bounded channel
  pumped (reuse the existing per-connection `Channel<byte[]>` `DropOldest` pattern from
  `CaptureFeedBroadcaster`).
- On each subsystem event: builds and broadcasts the one targeted message to **all** connections.
- Tracks a per-connection set of subscribed device names; a levels pump samples each subscribed
  device's meter at ~10 Hz and sends `levels` messages on that connection only.

**Anti-drift:** the snapshot/update builders reuse the **same** functions the REST GET endpoints use.
Today `CaptureFeedBroadcaster.BuildStatusEnvelope` re-implements `CaptureEndpoints.GetStatus` (the
code comments the drift risk). The shared builders are extracted so REST GET and the WS call one
implementation.

**REST GET endpoints stay.** `GET /api/config`, `/api/sources`, `/api/devices`,
`/api/capture/catalog`, `/api/capture/monitors`, `/api/capture/hardware-detection/status`,
`/api/runtime/status`, `/api/capture/status`, `/api/devices/{name}/levels` are still served — the
Receiver resolves device mounts live from `GET /api/devices` on runtime start (ADR-0044) and the
integration tests probe over HTTP. Only the two admin **WebSockets** are removed. The
SourceAdminClient simply stops calling the REST GETs for reads.

## 5. Client architecture

A new **`StateProvider`** React context at the `App` level replaces `CaptureFeedProvider`. It owns
the single WebSocket and holds every state slice. Reader hooks pull from context:

- `useStateConfig()`, `useStateSources()`, `useStateDevices()`, `useStateCatalog()`,
  `useStateMonitors()`, `useStateDetection()`, `useRuntimeStatus()`, `useCaptureStatus()`.
- `useDeviceLevels(deviceName)` — sends `subscribe-levels` on mount, `unsubscribe-levels` on unmount,
  returns the latest `levels` for that device.
- `useConnection()` — `connecting | open | closed` for the header badge and the status-bar
  disconnect banner.

Behaviour:

- **Reads:** every `useQuery` is deleted; data comes only from the context. On reconnect a fresh
  `snapshot` atomically replaces all slices — this is exactly the "re-read all data on reconnect"
  requirement, solved for free.
- **Writes (commands):** PUT/POST stay as `fetch`. React Query is kept **only** for `useMutation`
  (button pending/error state) — this is command submission, not a second read mechanism. After a
  successful write the server's `ConfigChanged` push delivers the new state to every tab; no manual
  invalidation, no optimistic local mutation of the read slices.
- **Levels:** `DeviceLevelsPoll` switches from REST `setInterval` to the `useDeviceLevels`
  subscription.
- **MJPEG preview:** unchanged — `<img src="/api/devices/{name}/preview">` (media plane).
- **Loading:** until the first `snapshot`, pages show "Connecting…". The reconnect/backoff schedule
  (0, 1, 2, 4, capped 10 s) is preserved from the current hooks.

## 6. Multi-tab correctness

- Each tab opens its own `/api/state/ws`. The broadcaster already fans out to all connections, so any
  change in one tab (config PUT, start/stop, reprobe) pushes to **all** tabs — every list/badge stays
  in sync live, with no per-tab cache to go stale. This is strictly better than the old per-tab React
  Query cache.
- **Levels subscriptions are per-connection.** Tab A previewing device X and tab B previewing device
  Y get independent `levels` streams; subscriptions never cross connections.
- **Stable-`id` edit targets (correctness fix).** Because the config now updates live, an open editor
  must not address its target by array index. `DevicesPage` currently uses
  `editor: { mode: 'edit', index }` and `onCommit` does `next[index] = device`; if another tab (or a
  background event) reorders the array while the modal is open, the index points at the wrong row.
  Editors resolve their target by **`id`** at Save/Delete time, not by index:
  - **Pool sources** already have a stable `id` (`vs-`/`as-` + hex). Editor state holds the `id`;
    commit = `sources.map(s => s.id === editor.id ? next : s)`, delete = `filter(s => s.id !== id)`.
    (`id` is required because two sources can share a `name`, e.g. "Test video 1".)
  - **Devices** get a **new stable `id`** field (see below). Editor state holds the device `id`;
    commit maps by `id` (so a rename — which changes `name` — still hits the right slot), delete
    filters by `id`.
  - The open modal's draft is already insulated from live array changes (`DeviceEditor`/`SourceEditor`
    seed their draft via `useState(() => initial)`, which runs once), so only the Save/Delete target
    lookup needs the `id`.
  - **If the target `id` is gone at Save** (deleted in another tab): append the committed entry
    (operator intent to save wins — consistent with last-writer-wins).

  **New field — `VirtualDevice.id`.** A stable identifier (`dev-` + 4 hex) added to the
  `VirtualDevice` contract (C# + TS). `name` remains the RTSP mount segment and display label; `id`
  is the internal identity for the UI/config only and is **not** part of any mount path (Receiver
  still resolves by name/mount, ADR-0044 — unaffected).

  **Minting is server-authoritative, not per-client.** If two browser tabs each minted a random id
  for the same legacy device they would disagree and break multi-tab identity. So the **Source config
  store** mints any missing device `id` when it loads/persists the config (in-memory `Current` always
  has ids; persisted on the next write). All tabs read the same `Current` via the snapshot, so they
  agree. The client `newVirtualDevice` mints an id for a brand-new device it creates (sent in the
  PUT); the server normalizer is the backstop for anything still missing one. On the C# side `Id` is
  **nullable** (`string?`) so legacy `source.config.json` files and the test fixture still
  deserialize; the store guarantees it is populated in `Current` and every projection, so the TS
  contract treats `id` as always present.
- **Concurrent writes:** last-writer-wins (ADR-0010 — no revision/concurrency control). The push
  design *reduces* clobbering because each PUT is assembled from the page's now-always-fresh config,
  so a single-device edit lands on the latest document rather than a stale cache. No warning dialog is
  added.

## 7. Viewers in the status bar

`CaptureStatusBar` gains an explicit **"Viewers: N"** element showing the current count of RTSP
clients watching the host, updated live via the `runtime`/`capture` push. The authoritative count is
the RTSP client total (`RuntimeRtspInfo.Clients`, or the RTSP-kind entry of
`CaptureLifecycleStatus.consumers` for the multi-mount Phase 10 model — the implementation confirms
which is the correct aggregate across device mounts and uses that). The existing consumer breakdown
stays; "Viewers" is the operator-facing headline number.

## 8. ADR & documentation (doc protocol — one PR)

- **New ADR-0065 "Single state WebSocket for Source admin."** Records the consolidation and explains
  why the device levels stream returns to a WebSocket: ADR-0057 (d) removed the *per-source* levels
  surface (a wide fan-out at 10 Hz across every source); the levels here are *device-scoped*, gated by
  an explicit per-connection subscription (one device at a time in practice), so the fan-out concern
  no longer applies. The control-vs-media-plane invariant is unaffected — this is admin↔Source, not
  Receiver↔RTSP.
- `docs/api.md` + `technical-design-document.md` §API — add `/api/state/ws` and its message catalog;
  remove the two old WebSockets.
- `docs/contracts.md` — the snapshot/update envelope payload shapes **and** the new
  `VirtualDevice.id` field.
- `docs/ux/source-admin.md` — the single-channel data flow + the Viewers element.
- `CLAUDE.md` §Архитектурные инварианты — a line establishing the single state WebSocket as the
  admin read/update channel.

## 9. Out of scope

- **Two follow-on UI tweaks** from the original request, independent of this work, done as separate
  mechanical edits afterward:
  1. Device create — show only the **Name** input; move mount **prefix/suffix** into a Gear sub-dialog.
  2. **Enter = Save / Esc = close** in editor and confirm dialogs.
  (The "re-read on reconnect" item is subsumed by this design.)
- Receiver / WebClient status plumbing — they have their own analogous pair
  (`ReceiverRuntimeStatusBroadcaster` + `useReceiverRuntimeStatus`); consolidating those is a possible
  later symmetry pass, not part of this spec.
- Any concurrency/revision control on config writes (explicitly last-writer-wins per ADR-0010).

## 10. Open items to confirm during implementation

- Whether the runtime-state and hardware-detection subsystems already expose change events; if not,
  add minimal notifications (no server-side polling).
- The authoritative aggregate viewer count field for the multi-mount model (§7).
- Whether `@tanstack/react-query` stays in `package.json` for `useMutation` only, or mutations are
  rewritten as plain `fetch` wrappers and the dependency dropped. Default: keep it for `useMutation`.
