# 0070. Device id carries the stable hardware handle, not a positional index

- Date: 2026-06-22
- Status: Accepted (operator request 2026-06-22)

## Context

A capture source's `deviceId` (e.g. `mf:video:0`, `wasapi2:audio:in:1`) was built by the enumerator
as `<prefix>:<channel>:<index>`, where `<index>` is a **per-kind running counter assigned by alphabetical
sort of `displayName`** (`GstDeviceEnumerator.EmitSortedPerKind`). At capture time
`CaptureSourceFactory.ResolveVideoElement` parsed that index, looked the device up in the catalog by id to
read its `discoveryFields`, and targeted the capture element by the stable `device.path` when present,
**falling back to the index** (`device-index`/`device-number`) when the lookup missed.

`docs/hardware-detection.md` documented the instability as an explicit "acceptable tradeoff — Phase 1a
doesn't use the id as a cross-session identifier." That assumption no longer holds: since Phase 10 a
`VirtualDevice` references pool sources, and a source persists its `deviceId` in `source.config.json`
across runs. So the id IS a cross-session hardware identifier now.

The break surfaced in the field (operator host-smoke, 2026-06-22): after `Reprobe`/`Full rebuild` the MF
device set changed (5 → 4 devices), every higher index shifted, and a source pinned to `mf:video:4`:
- no longer resolved in the catalog → fell back to `device-index=4` → `mfvideosrc` with an out-of-range
  index → `gst_base_src_start () failed` → the producer never reached PLAYING → both the RTSP mount and
  the new raw preview (ADR-0069) failed (VLC couldn't connect).

The silent failure mode is worse: a reorder (rename/add) makes a stored id resolve to a **different**
physical device (wrong camera, no error). The contract on `VideoDevice.Id` already claimed stability
("stable across detection runs as long as DiscoveryFields stay the same") — the implementation violated it.

A unique stable handle was already present in the discovery fields (`device.path` for MediaFoundation,
the endpoint id for WASAPI) but was used only as a resolution *fallback target*, never as the id itself.

## Decision

**The device id's trailing segment IS the device's stable hardware handle. The positional index is
removed. Resolution is self-contained — it never consults the catalog.**

A source binds 100% to its hardware by the handle; the catalog is only a discovery/display aid for the UI
add-picker.

- **Enumerator** (`GstDeviceEnumerator`) builds the id from the stable handle per driver:
  - `mediafoundation` → `device.path` (the COM Activate / USB path; unique, stable across reboots & probes).
  - `wasapi2` → the CONCRETE endpoint id (`device.actual-id` behind the system-default sentinel, else
    `device.id`) — frozen at add time, so a source pins a specific endpoint, not "whatever is default now".
  - `asio` → `device.id`.
  - `directshow`/`decklink` → keep the per-kind slot index (`device-index`/`device-number`): these have no
    stable string handle, and the numeric slot IS their native hardware addressing (see §Known limitation).
- **Resolver** (`CaptureSourceFactory`) parses `<prefix>:<channel>:<handle>` and uses the handle DIRECTLY
  as the element's targeting property (`device-path` / `device` / `device-clsid` for string handles;
  `device-index` / `device-number` for the numeric-slot drivers). No catalog lookup, no
  `ICaptureCatalogReader` dependency. `ParseDeviceId` takes the handle VERBATIM as everything after the
  channel segment — it must NOT split on the last colon, because a MediaFoundation `device.path`
  (`@device:sw:{…}\{…}`) contains colons.
- **wasapi2 default-endpoint follow** is dropped (the old resolver re-read the catalog each open to follow
  the current OS default). A source now binds to the endpoint chosen at add time. Binding to a moving
  "system default" was never compatible with persisted hardware identity; the concrete endpoint is the
  intent. The reopen-stall safety of ADR-0053 is preserved (the stored handle is the concrete `actual-id`).

No save-time validation (ADR-0010). A stale/hand-edited id whose handle no longer names real hardware
fails LOUDLY at `runtime/start` (the element rejects the path/slot) instead of silently opening the wrong
device.

## Consequences

### What it gives
- A source survives `Reprobe`/`Full rebuild` and device add/remove: the same physical device keeps the
  same id, so config references stay valid and bind to the SAME hardware.
- Removes the silent wrong-device failure mode (reorder no longer remaps an id to another device).
- The resolver no longer depends on the catalog — capture is self-sufficient (one less failure surface;
  `ICaptureCatalogReader` dropped from `CaptureSourceFactory`).
- The add-picker's "hide already-pooled hardware" dedup (by id) stays correct across probes.

### What it costs
- **Existing configs break once** (no migration — greenfield, no backward-compat per CLAUDE.md): the old
  positional ids don't match the new handle ids, so the operator re-adds affected sources from the
  (now correct) catalog. Net positive — the old ids were already breaking on every reprobe.
- Device ids are now long and contain path characters (`\`, `#`, `:`) for MF. They are internal keys, not
  operator-typed and not the display label (the source's `name` from the hardware map is shown), so the
  cosmetics are acceptable.
- The `device.path` strings appear verbatim in `source.config.json` and the catalog DTO.

### Known limitation
- **directshow / decklink stay positional** (slot index): their providers expose no stable string handle
  in discovery, and the numeric slot is the driver's own addressing. A second identical decklink card or a
  dshow reorder can still shift these. Single-device setups (the common case) are unaffected. A future ADR
  can adopt a decklink persistent-id/serial if the provider exposes one.

### Invariants
- **New invariant:** *A capture source's `deviceId` is `<driver>:<channel>:<stable-hardware-handle>` and is
  resolved without the catalog. The handle is the element's targeting value (path/endpoint id for
  mf/wasapi2/asio; numeric slot for ds/dlb).* Supersedes the `docs/hardware-detection.md` "positional index
  is an acceptable tradeoff" note (Phase 1a assumption, void since Phase 10 cross-session source persistence).
- Reinforces CLAUDE.md §"Hard-coding forbidden" — binding is by the structured discovery handle, never a
  positional ordinal.

## References
- `src/RizoCast.Source/Capture/GstDeviceEnumerator.cs` — `VideoIdHandle`/`AudioIdHandle` (id from handle).
- `src/RizoCast.MediaCore.Source/Pipeline/CaptureSourceFactory.cs` — `ParseDeviceId` (verbatim handle),
  `ResolveVideoElement`/`ResolveAudioElement`/`StringTarget`/`IntTarget` (self-contained resolution; catalog
  dependency removed).
- `docs/hardware-detection.md` §7 — id-from-handle (supersedes the positional-index note).
- [ADR-0053](0053-source-native-audio-capture-working-rate.md) — wasapi2 concrete-endpoint reopen safety (preserved).
- [ADR-0017](0017-hardware-map-schema-versioning.md) — hardware-map schema (id format change → schema bump).
- [ADR-0010](0010-no-config-validation-trust-operator.md) — fail-fast at runtime, not save-time validation.
- [ADR-0069](0069-source-and-catalog-raw-preview.md) — the preview that surfaced the break.
