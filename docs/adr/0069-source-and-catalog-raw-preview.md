# 0069. Per-source and catalog-device raw MJPEG preview

- Date: 2026-06-22
- Status: Accepted (operator request 2026-06-22) (Amends [0057](0057-split-source-pools-per-device-processing.md) (d))

## Context

[ADR-0057](0057-split-source-pools-per-device-processing.md) (d) **deleted** the per-source preview
endpoint (`GET /api/capture/preview`) and replaced it with a device-scoped one
(`GET /api/devices/{name}/preview`), reasoning that with processing moved to the device output there is
"no meaningful per-source picture to show — what the operator needs to verify is the device output that
RTSP clients receive."

That rationale holds for *processed* output, but it left two operator workflows unsupported:

1. **Verify a configured video source in isolation** — is this camera alive / framed correctly? —
   without first composing it into a device and reading the blurred/overlaid composite.
2. **Verify a discovered hardware device BEFORE adding it to the pool** — preview a catalog camera from
   the Hardware tab to decide whether to add it.

The operator requested a Preview button in both places (Sources tab per video source, Hardware tab per
catalog video device), and asked that previewing an **already-running** source not disrupt its RTSP
mounts.

## Decision

**Re-introduce a RAW preview (the source signal before device composition/processing), via two
endpoints, additive to the device-scoped processed preview which is unchanged.**

### Per-source preview — `GET /api/sources/{sourceId}/preview`
Synthesises an **ephemeral single-cell `VirtualDevice`** (the one source as quadrant 0, no audio, no
processing, fixed 640×360@15 canvas) and runs it through the EXISTING `DevicePreviewHost` path. Because
that host acquires the source by `sourceId` through the shared refcount (ADR-0011/0042), the preview is
just another `RawFanout` reader:

- source already mounted by a device → preview attaches to the open producer (**no second hardware open,
  no RTSP rejection**);
- source idle → preview opens the producer on demand (released to the 15 s grace on disconnect).

This makes "preview works whether or not the source is already playing" fall out of the existing
demand-driven multi-reader design — no mutual-exclusion or RTSP-blocking logic (an explicitly rejected
alternative: it would fight the architecture and be strictly worse). The preview shows the **raw** source
(no blur/overlay/voice-anon); the device-scoped endpoint still covers the processed composite.

### Catalog-device preview — `GET /api/capture/preview?deviceId=<id>`
For a discovered hardware device that is **not (yet) a pool source**, the refcount/fan-out path cannot
resolve it. A standalone `CatalogPreviewHost` builds an independent
`<capture element> → videoconvert → capsfilter(native) → videoscale → capsfilter(640×360) → videoconvert
→ jpegenc → appsink` pipeline via `CaptureSourceFactory.CreateVideo` (the SAME element + caps the real
producer would build), pinned to the device's first (highest-resolution) advertised format. It bypasses
the refcount entirely and opens the hardware directly; on dispose the hardware closes immediately
(nothing is shared → no grace). `deviceId` is a **query parameter**, not a path segment, because
`mf:`/`ds:` ids carry backslashes and `#`.

**Scope: local-capture only** — the catalog lists local hardware; desktop (monitor picker) and ipcamera
(free-form URL) are not catalog entries. A device that is *already* a live pool source fails to open a
second time (device-busy); by convention the add-picker hides already-pooled hardware, so Hardware-preview
targets not-yet-added devices and Sources-preview (shared fan-out) covers configured ones. This UX
convention — not a lock — keeps the two paths from colliding.

### Shared wire format + error surfacing
Both endpoints, plus the device-scoped one, share one `multipart/x-mixed-replace; boundary=rzc-preview-frame`
writer (`MjpegPreview`, ADR-0021 mechanics). The React `PreviewImage` component is the single client for
all three (the device wrapper delegates to it). Because `<img>.onError` exposes no response body, on a
**startup** failure (an `onError` before any frame rendered) the component issues a one-shot `fetch` to read
the server's error envelope (`{code, message}` JSON, or the 503 plain-text body) and shows it in the dialog
("Preview failed: <reason>") — so a device-busy / unavailable failure is visible, not a generic stall.

## Consequences

### What it gives
- Per-source raw preview on the Sources tab, working on idle AND already-mounted sources via shared fan-out.
- Catalog-device preview on the Hardware tab to vet a camera before adding it.
- Specific failure reasons surfaced in the preview dialog for all three preview endpoints.

### What it costs
- A per-source preview next to a live RTSP mount runs a second one-cell compositor pass (same known cost
  as device preview; no second encode — the preview graph has no encoder).
- The catalog preview opens the hardware directly, so it cannot preview a device already captured as a pool
  source (device-busy, surfaced to the dialog) — intentional, matched by the add-picker hiding such devices.
- The startup-failure reason probe issues a brief second request to the endpoint; for the catalog path that
  can momentarily re-open the hardware. Gated to *first failure only* (no frame ever rendered).

### Invariants
- Per-source/catalog preview is **raw** (pre-composition); device-scoped preview stays **processed**
  (post blur/overlay/voice-anon/burst). Both are diagnostic; neither touches sync/latency of the media plane.
- The shared-fan-out source preview adds no new mutual exclusion: a source feeds any number of RTSP mounts
  and previews concurrently (ADR-0011/0042/0043 unchanged).

## References
- `src/RizoCast.Source/Api/DeviceEndpoints.cs` — `GET /api/sources/{sourceId}/preview` (ephemeral device).
- `src/RizoCast.Source/Api/CaptureEndpoints.cs` — `GET /api/capture/preview?deviceId=` (catalog).
- `src/RizoCast.Source/Api/MjpegPreview.cs` — shared multipart writer.
- `src/RizoCast.MediaCore.Source/Pipeline/CatalogPreviewHost.cs` — standalone capture→jpeg pipeline.
- `src/RizoCast.MediaCore.Source/Pipeline/DevicePreviewHost.cs` — reused for per-source preview.
- `clients/SourceAdminClient/src/components/PreviewImage.tsx` — shared MJPEG `<img>` + error-reason probe.
- `clients/SourceAdminClient/src/pages/Sources/SourcesPage.tsx` / `pages/Hardware/HardwarePage.tsx` — buttons + modals.
- [ADR-0057](0057-split-source-pools-per-device-processing.md) (d) — the device-scoped preview this amends.
- [ADR-0021](0021-preview-mjpeg-stream.md) — MJPEG multipart mechanics.
- [ADR-0011](0011-shared-source-capture-refcount.md)/[ADR-0042](0042-multi-source-capture-pool.md)/[ADR-0043](0043-inprocess-raw-fanout-composition.md) — shared refcount + raw fan-out the source preview rides on.
- [ADR-0010](0010-no-config-validation-trust-operator.md) — runtime fail-fast, not save-time validation.
