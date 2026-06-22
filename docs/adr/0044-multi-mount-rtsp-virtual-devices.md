# 0044. Multi-mount RTSP (`/devices/<name>`) + virtual-device config & lifecycle

- Date: 2026-06-09
- Status: Accepted (Phase 10 — virtual devices; operator gate 2026-06-13) (Amended by 0058, 0063)

## Context

Phase 10 ([ADR-0042](0042-multi-source-capture-pool.md)/[ADR-0043](0043-inprocess-raw-fanout-composition.md), design spec [2026-06-09-phase10-virtual-devices-design.md](../superpowers/specs/2026-06-09-phase10-virtual-devices-design.md) §5) serves **≤8 virtual devices**, each = an independent RTSP endpoint `rtsp://<host>:8554/devices/<name>`. Before Phase 10 `RtspServerHost` mounted **exactly one** factory on the single `cfg.Rtsp.MountPoint` — the long-lived "ONE RTSP mount per Source" invariant.

`gst-rtsp-server` supports multi-factory natively: one `GstRTSPServer` → one `GstRTSPMountPoints` → many `(path→factory)`; one `attach` serves all. Multi-factory P/Invoke (`gst_rtsp_mount_points_add_factory`/`remove_factory`/`get_mount_points`) is **already bundled** (Phase 1b, [ADR-0016](0016-gst-rtsp-server-via-pinvoke.md)) — a managed refactor of `RtspServerHost` from single-factory to a `(mountPath→factory)` table is needed, not net-new interop.

Technical constraints:

- **Mount operations — on the GLib loop thread** ([ADR-0028](0028-receiver-glib-main-loop-for-finalizer-drain.md)); factory add/remove are atomic in one idle-handler. Phase 9 lesson (leak): no `DeviceMonitor`/blocking on the loop thread — mount operations are cheap.
- **Factory transfer-full ownership.** `gst_rtsp_mount_points_add_factory` takes the factory's ref (`RtspMediaFactorySafeHandle._transferred`).
- **TCP-only** ([ADR-0019](0019-config-change-orchestrator-and-tcp-only.md)) preserved for all device mounts; RTSPS ([ADR-0037](0037-tls-for-http-ws-rtsp-surfaces.md)) — `GstRTSPAuth` + anonymous default-token, also per-server, serving all mounts.

### Alternatives considered

- **One server per device** (N `GstRTSPServer`, each with its own port). Rejected — one `GstRTSPMountPoints` with N factories serves all `/devices/*` on a single port/`attach`; N servers = N ports + N attach + duplicated TLS/auth setup with no benefit.
- **Full-rebuild on each config-diff** (tear down and rebuild the whole mount table on any change). Rejected as the **default** — it recycles **all** devices (kicks all VLC clients) when one is edited (violates gate-criterion 4 — isolation). Kept as a documented **fallback** (§Consequences) if per-mount kick proves unreliable.
- **Mount by `viewId`/numeric index** instead of `/devices/<name>`. Rejected — the operator addresses a device by a human-readable `name` (validated `^[a-zA-Z0-9_-]{1,32}$`); the mount segment = `name` directly (§No hard-coding: a structured field, not an opaque index).

## Decision

1. **`RtspServerHost` holds a `(mountPath → factory)` table** (`RtspMountTable`: `Dictionary<string mountPath, MountEntry>`, where `MountEntry` = `{ deviceName, RtspMediaFactorySafeHandle, mediaConfigureDelegate (GC root), DeviceCompositionHost }`). One `GstRTSPServer` + one `GstRTSPMountPoints` (the same `_mounts`); one factory per device on `/devices/<name>`. **Invariant flip (sanctioned): "ONE RTSP mount per Source" → multi-mount.** The CLAUDE.md §invariant is updated at phase close (`Proposed → Accepted`).

2. **`MountDeviceFactory(device)`:** a factory whose launch = `DeviceLaunchBuilder.Build(device)` — the **full** composition+encode pipeline ([ADR-0043](0043-inprocess-raw-fanout-composition.md)): `appsrc`-from-fanout per cell → `compositor` grid → encode → `pay0`; mic-`appsrc` → `deinterleave`→`interleave` → ≤4ch tracks → encode → `pay1..N`. `SetShared(true)` (gst-rtsp-server builds the media once per mount, shares it between clients); `SetProtocols(Tcp)` ([ADR-0019](0019-config-change-orchestrator-and-tcp-only.md)); media-configure hook (the composition host registers appsrc in `RawFanout` + acquires source-refcount handles, [ADR-0042](0042-multi-source-capture-pool.md) §3 `AcquireAsync("compose", "device-<name>-src-<id>")`); `add_factory(_mounts, "/devices/<name>", factory)`. `gst_parse_launch` accepts `appsrc`+`compositor`+`interleave` in the factory-launch string (appsrc is fed by the managed fan-out at media-configure).

3. **Per-device recycle.** On a config-diff of `cfg.Devices` ([ADR-0019](0019-config-change-orchestrator-and-tcp-only.md) orchestrator): added → `MountDeviceFactory`; removed → `remove_factory(path)` + kick **only that mount's clients**; changed → recycle (on the loop thread, in **one** idle-handler: kick the mount's clients → `remove_factory(path)` → `MountDeviceFactory` again). A source-pool change recycles the affected sources + dependent devices. **Clients of other mounts are unaffected.**

4. **Client→mount affinity for per-mount kick:** tracked lazily by session media-path. **Fallback:** if per-mount kick proves unreliable — full-rebuild of the whole mount table (documented here; recycles all devices). Atomic remove-then-add — in **one** loop-thread idle, not two.

5. **`devices[]` config (≤8) + per-device runnability + lifecycle.** On mount a device acquires one refcount handle per distinct `sourceId` ([ADR-0042](0042-multi-source-capture-pool.md) §3), held by the device lifecycle-anchor; unmount/recycle releases all handles. Per-device runnability ([ADR-0043](0043-inprocess-raw-fanout-composition.md)/[ADR-0042](0042-multi-source-capture-pool.md)): all `cell.sourceId` + `audio.mics[]` resolve in the pool **and** are runnable; distinct quadrants; 1–4 video cells; quadrant within the layout range. Not validated at save ([ADR-0010](0010-no-config-validation-trust-operator.md)); unresolved → `view_source_unresolved`, non-runnable → `device_not_runnable`, a duplicate mount `name` → `device_mount_conflict` (loud).

## Consequences

- **A managed refactor, not net-new interop** — multi-factory P/Invoke already exists (Phase 1b). `BindAndAttach` splits: server-create+attach **once**; then `foreach device: MountDeviceFactory`. `DetachAndTearDown`/`StopAsync` iterate the table.
- **The composition pipeline lives INSIDE the gst-rtsp-server factory media** (shared per mount). The encoded ES does not cross a separate inter — it is born inside the factory-launch. This simplifies the encode→mount wiring (no separate encode→mount inter-channel; everything is in one factory media).
- **Per-mount delegates — GC roots in `MountEntry`** (media-configure callbacks are pinned, otherwise the finalizer collects the delegate under a native pointer — the ADR-0028 class of bugs).
- **Per-device isolation** ([ADR-0043](0043-inprocess-raw-fanout-composition.md)): editing one device recycles only its mount; logs show the absence of `rtsp-client-closed` for sessions of other devices (gate-criterion 4).
- **TLS/RTSPS** ([ADR-0037](0037-tls-for-http-ws-rtsp-surfaces.md)) — per-server, serves all `/devices/*` mounts uniformly; the `GstRTSPAuth` anonymous default-token does not change.
- **`cfg.Rtsp.MountPoint` single-mount semantics are removed** (greenfield, §No backward-compatibility code) — RTSP serves `/devices/*`.
- **Docs sync (in the implementation PRs):** [docs/contracts.md](../contracts.md) (`devices[]` + mount URL derivation), [docs/api.md](../api.md) (`GET /api/devices` + per-device mount URL, devices via `PUT /api/config` full-document), [docs/runtime-states.md](../runtime-states.md) (per-device mount lifecycle + recycle), [docs/error-catalog.md](../error-catalog.md) (`device_not_runnable`/`device_mount_conflict`/`view_source_unresolved`). CLAUDE.md §invariant single-mount→multi-mount flip — at phase close.

## References

- [docs/phases/phase-10.md](../phases/phase-10.md) + [phase-10-plan.md](../phases/phase-10-plan.md); design spec [2026-06-09-phase10-virtual-devices-design.md](../superpowers/specs/2026-06-09-phase10-virtual-devices-design.md) §5.
- [ADR-0016](0016-gst-rtsp-server-via-pinvoke.md) — gst-rtsp-server via P/Invoke; multi-factory (`add_factory`/`remove_factory`/`get_mount_points`) already bundled (Phase 1b).
- [ADR-0019](0019-config-change-orchestrator-and-tcp-only.md) — single config-change orchestrator (`RtspServerHost`) + TCP-only; diffing of `cfg.Devices` goes through it; per-device recycle on the loop thread.
- [ADR-0028](0028-receiver-glib-main-loop-for-finalizer-drain.md) — GLib loop thread for mount operations + GC-root delegates; Phase 9 lesson (no blocking on the loop thread).
- [ADR-0037](0037-tls-for-http-ws-rtsp-surfaces.md) — RTSPS via `GstRTSPAuth`; per-server, serves all device mounts.
- [ADR-0042](0042-multi-source-capture-pool.md) — source-refcount handles acquired by the device at media-configure. [ADR-0043](0043-inprocess-raw-fanout-composition.md) — composition pipeline (`DeviceLaunchBuilder.Build`), which is the factory-launch.
- [ADR-0010](0010-no-config-validation-trust-operator.md) — no save-time validation; runnability is a runtime gate.
- GstRTSPMountPoints multi-factory — <https://gstreamer.freedesktop.org/documentation/gst-rtsp-server/rtsp-mount-points.html> (fetched 2026-05-30).
