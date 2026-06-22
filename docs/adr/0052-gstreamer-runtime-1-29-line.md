# 0052. GStreamer runtime line — 1.29.x (removes the 1.24-LTS version pin)

- Date: 2026-06-01
- Status: Accepted
- Supersedes: the version-pin part of [ADR-0014](0014-gstreamer-1-24-lts-pin-rav1e-sw-av1.md) (the rav1e SW-AV1 substitution from 0014 **remains in force**)
- Related: [ADR-0022](0022-gstreamer-sharp-in-repo-fork.md) (in-repo gstreamer-sharp fork — built against 1.29.x), [ADR-0013](0013-portable-distribution-windows-x64.md) (portable bundle layout)

## Context

[ADR-0014](0014-gstreamer-1-24-lts-pin-rav1e-sw-av1.md) (2026-05-14) fixed GStreamer **1.24.x LTS** as the target runtime line with a hard version-gate in `build/publish-source.ps1` (`throw` when major.minor ≠ 1.24). Two motivations for that decision:

1. **ABI alignment with `GstSharpBundle 1.24.3-preview6`** (the managed binding of the time, [ADR-0012](0012-gstreamer-sharp-acquisition-via-nuget.md)).
2. **1.29.0/1.29.1 preview broke video capture** — `dshowdeviceprovider` enumerated zero devices.

Both motivations no longer hold:

- **ADR-0012 superseded by [ADR-0022](0022-gstreamer-sharp-in-repo-fork.md)** — the managed binding is now an in-repo fork, **built against 1.29.x**. ABI alignment requires exactly 1.29.x, not 1.24. Keeping the 1.24 pin directly conflicts with the binding.
- **The dshow regression is irrelevant** — Source capture goes through `mfvideosrc` (Media Foundation), not `dshowvideosrc`; `dshowdeviceprovider` is used only as a supplementary enumerator. The current runtime is **GStreamer 1.29.1**, video capture works (verified: live host log 2026-06-01, `mfvideosrc` opens the device, the media plane is healthy).
- The version-gate in `publish-source.ps1` was already removed (2026-05-16, during the move to the fork) — the formal pin in ADR-0014 remained the only "1.24 as an active decision" artifact.

## Decision

**The supported GStreamer runtime line is 1.29.x** (single line; the fork binding ADR-0022 and the portable bundle ADR-0013 both target it). The 1.24-LTS pin is removed.

- **No coarse version-gate** in the publish scripts: the full version is stamped into `BUILD-INFO.txt` for traceability; a broken plugin surfaces on the host's first load (manual gate step), not via a coarse major.minor check. This is already reflected in `build/publish-source.ps1`.
- **rav1e (`rav1enc`) remains the bundled SW AV1 encoder** — the decision from ADR-0014 §rav1e is not revisited (SVT-AV1 is still not in the upstream MSVC bundle).
- A patch bump within 1.29.x (1.29.x → 1.29.y) is allowed without a code change.

## Consequences

### What it gives
- **Single source of truth for the version** — code, docs, and bundle all say 1.29.x; no "1.24 in docs / 1.29 in reality" mismatch (this was a doc-as-contract bug).
- **Consistency with the fork binding** — the binding's ABI partner is exactly 1.29.x; the risk of a GObject vtable mismatch from mixing lines is removed.

### What it costs
- **No LTS stability** — 1.29.x has historically been a dev/preview series; plugin patch drift (especially gst-plugins-rs: `cmafmux`/`gstisobmff.dll`) is caught by manual bundle validation (running the application against the bundle), not by a version-gate. This is a deliberate trade-off (see ADR-0034 — fail-fast on the copy whitelist remains).

### Invariants
- The Source RTSP/capture flow is a contract; changing the runtime line does not change its behavior (same set of elements; names canonical per `CaptureSourceFactory`).

## References
- `build/publish-source.ps1` — no version-gate; version → `BUILD-INFO.txt`.
- [ADR-0022](0022-gstreamer-sharp-in-repo-fork.md) — fork built against 1.29.x.
- [ADR-0014](0014-gstreamer-1-24-lts-pin-rav1e-sw-av1.md) — the version pin (superseded here); rav1e SW-AV1 (in force).
- Live host log 2026-06-01: `GStreamer 1.29.1 · mode=portable`, media plane healthy.
