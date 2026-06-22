# 0063. Configurable per-device RTSP mount prefix/suffix

- Date: 2026-06-18
- Status: Accepted (operator request 2026-06-18) (Amends [0044](0044-multi-mount-rtsp-virtual-devices.md))

## Context

[ADR-0044](0044-multi-mount-rtsp-virtual-devices.md) fixed each virtual device's RTSP mount at the
hard-coded path `/devices/<name>` — the leading `devices` segment was a literal and the name was the
only operator-controlled part. Operators integrating RizoCast with downstream ingest (NVRs, other
RTSP consumers) need each device to publish at its **own** path, e.g. `/cams/main-1/hd`, not a single
node-global `/devices/...` namespace.

The mount path is consumed in two places that MUST agree: the Source mount
(`RtspMountTable.MountPathFor`) and the `GET /api/devices` DTO (`DeviceListEntry.MountPath`) the
Receiver resolves a device to live (ADR-0044 control plane — no second source of truth). Both built
the literal independently.

## Decision

1. **`VirtualDevice` gains two optional scalar fields** `MountPrefix` / `MountSuffix` (`string?`).
   The full path is `/[<prefix>/]<name>[/<suffix>]`. The prefix distinguishes **absent** from
   **explicitly cleared**: `null` (never set) ⇒ the literal `devices` (preserves the historical
   `/devices/<name>` for configs that don't opt in — no existing config changes path); an explicit
   **empty string** ⇒ NO leading segment (path `/<name>`), so the operator can remove the prefix
   entirely. Blank suffix ⇒ omitted. The editor defaults a new (and coalesces a legacy-null) prefix
   to the literal `devices` so the field always shows the effective segment and is editable/clearable.
   Examples: `/devices/main-1` (prefix null/default), `/main-1` (prefix cleared), `/cams/main-1`
   (prefix `cams`), `/cams/main-1/hd` (both), `/devices/main-1/hd` (suffix only).

2. **One builder — `VirtualDeviceMount.Build(prefix, name, suffix)` in `RizoCast.Contracts`** —
   surfaced as `VirtualDevice.MountPath()`. Both `RtspMountTable.MountPathFor` and the
   `GET /api/devices` DTO delegate to it, so the Source mount and the DTO can never diverge. Each
   supplied segment is trimmed of surrounding whitespace and slashes (`/cams/` → `cams`); otherwise
   no validation ([ADR-0010](0010-no-config-validation-trust-operator.md)).

3. **Per-device recycle keys by the full path.** `RecycleChangedDevices` already buckets devices by
   `MountPathFor(d)`; a prefix/suffix edit changes the path → the old path unmounts (its clients
   kicked) and the new path mounts, exactly like a rename. Devices at unchanged paths are untouched
   (ADR-0044 §4 isolation holds). `DevicesEqual` needs no new field: two devices sharing a mount path
   necessarily share prefix/suffix/name.

4. **Duplicate FULL mount paths collide** → `device_mount_conflict` (unchanged loud failure; the
   collision key is now the path, not the bare name, so two devices may share a name under different
   prefixes/suffixes).

## Consequences

- **Invariant amended.** ADR-0044's "mount = `/devices/<name>`" becomes "mount =
   `/<prefix>/<name>/<suffix>`, default prefix `devices`, suffix omitted". CLAUDE.md §invariants +
   `docs/contracts.md` + `docs/api.md` updated in this change.
- **Receiver unaffected by construction** — it reads `deviceEntry.MountPath` from the DTO
   (ADR-0044), which now carries the composed path. No Receiver code change.
- **Backward-compatible paths, not backward-compatible code.** Devices without prefix/suffix keep
   `/devices/<name>`; this is the builder's default fall-back, not a legacy alias branch (no
   migration, no double-write — consistent with the no-backward-compat invariant).
- **No save-time validation** — an operator can set a prefix that collides or contains odd
   characters; failure is loud at mount (`device_mount_conflict`) or simply produces an unusual but
   working path (ADR-0010).
