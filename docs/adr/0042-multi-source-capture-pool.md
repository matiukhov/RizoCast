# 0042. Multi-source capture pool — `sources[]` replaces singular `capture`

- Date: 2026-06-09
- Status: Accepted (Phase 10 — virtual devices; operator gate 2026-06-13)

## Context

Phase 10 introduces **virtual devices** (CLAUDE.md §Phasing; [docs/phases/phase-10.md](../phases/phase-10.md); design spec [2026-06-09-phase10-virtual-devices-design.md](../superpowers/specs/2026-06-09-phase10-virtual-devices-design.md)). The operator defines a **pool of physical sources** reused by several composite devices; the same hardware feeds multiple devices with a **single** open.

Before Phase 10 the source config carried **singular `capture.video` + `capture.audio`** — exactly one video source and exactly one microphone per node. The producer pipeline ([ADR-0011](0011-shared-source-capture-refcount.md), [ADR-0031](0031-per-consumer-kind-inter-channels.md)) was built around this assumption: **one producer owns the hardware**, refcount keyed by consumer kind (`preview`/`rtsp`), 0→1 opens the hardware, N→0 starts a 15-second grace timer.

The virtual-device model requires **N independent physical sources open simultaneously**, each reused by M devices. This directly contradicts the singular-`capture` assumption and the "one producer owns the hardware" invariant.

### Alternatives considered

- **Keep singular `capture`, multiplex devices over a single source.** Impossible — a device composites up to 4 **different** physical sources (USB + IP + desktop mix, gate-criterion 1). One source per node does not cover the requirement.
- **Per-device hardware capture (the source is opened anew in each device).** Rejected — violates "single hardware open" (gate-criterion 2): a source in 4 devices would open the camera 4 times (exclusive device-access conflict + 4× load). Refcount-reuse ([ADR-0011](0011-shared-source-capture-refcount.md)) exists precisely to avoid this.
- **Backward-compat: `capture` stays, `sources[]` optional on top.** Rejected — §No backward-compatibility code (CLAUDE.md). Greenfield; a dual source model = a permanent double-read. `capture` is removed entirely.
- **Refcount keyed by `(sourceId, consumerKind)`.** Redundant for the compose path: a device holds **one** compose handle per distinct `sourceId` (several cells of one device on one source — one handle). Keying by `sourceId` is sufficient; see Decision 3.

## Decision

1. **`sources[]` (top-level pool) fully replaces singular `capture`.** Greenfield removal: `SourceConfig.Capture` disappears, **without** migration/alias/fallback parser (§No backward-compatibility code). Each `PoolSource` entry = `{ id, name, kind, <addressing per kind>, captureFormat }`, addressed by a stable `id` (`^[a-zA-Z0-9_-]{1,32}$`). Video `kind` reuses `SourceType` addressing ([ADR-0038](0038-generalized-video-sourcetype-taxonomy.md) local-capture/ipcamera, [ADR-0040](0040-windows-screen-capture-element-and-addressing.md) desktop); audio `kind`=`mic` is addressed by audio `deviceId` + `captureFormat` (native capture + working-rate, [ADR-0053](0053-source-native-audio-capture-working-rate.md)).

2. **One producer per pool source.** Each pool source builds its **own** capture→raw chain through the existing `CaptureSourceFactory` (kind-dispatch already exists: local/ip-decode/desktop video → raw `video/x-raw`; mic → raw PCM at working-rate). Producer chains are structurally identical to today's single producer — the only change is that there are **N** of them, keyed by `sourceId`, rather than one. **Invariant flip (sanctioned): "one producer owns hardware" → "one producer per pool source."** The CLAUDE.md §capture-pipeline invariant note is updated at phase close (precedent ADR-0035/0036/0038/0040: `Proposed → Accepted` + CLAUDE.md flip at close).

3. **Refcount keyed by `sourceId`** ([ADR-0011](0011-shared-source-capture-refcount.md) verbatim, just a different key). On mount a device calls `AcquireAsync("compose", "device-<name>-src-<id>")` for **each distinct `sourceId`** it uses. **What "keyed by `sourceId`" means:** the hardware open/close cycle is bound to `sourceId` — all `compose` acquires of one `sourceId` (across M devices) share **one** producer; the consumer-kind `"compose"` is invariant for all composition consumers, while `"device-<name>-src-<id>"` is the anchor (not part of the open/close key). The first acquire of a `sourceId` (0→1 across all anchors sharing the `sourceId`) opens that source's hardware; the last release (N→0 across all anchors) starts a 15-second grace timer (a returning consumer cancels it). **M devices on source S → M acquires → one open + grace.** Grace semantics, demand-driven lifecycle, and "hardware does not open on process-start" are preserved verbatim.

4. **Failure cascade.** A failure of a source's hardware/producer cascades to the **dependent** devices: its raw chain (appsink fan-out, [ADR-0043](0043-inprocess-raw-fanout-composition.md)) EOS/errors → all device pipelines using this source fault → their RTSP clients are kicked. Sources/devices **outside** the dependency set are unaffected (per-device isolation, [ADR-0043](0043-inprocess-raw-fanout-composition.md) §composition). Fail-fast (§Fail fast): no source reconnect loop.

5. **Per-source runnability** ([ADR-0026](0026-optional-substream-chains-and-per-substream-runnability.md), generalized by [ADR-0038](0038-generalized-video-sourcetype-taxonomy.md)): `CheckSourceRunnability(PoolSource)` branches by `kind` (video → reuse local/ip/desktop runnability; mic → audio runnability). A device is runnable iff all of its `cell.sourceId` + `audio.mics[]` resolve in the pool **and** are runnable (per-device gate — [ADR-0044](0044-multi-mount-rtsp-virtual-devices.md)). Not validated at save ([ADR-0010](0010-no-config-validation-trust-operator.md)); unresolved → `view_source_unresolved` (loud).

## Consequences

- **`CapturePipelineHost` becomes multi-source.** Today it builds one producer from `cfg.Capture`; now it holds a **map of producers keyed by `sourceId`**, each built from a `PoolSource` via `CaptureSourceFactory`. The heaviest Phase 10 refactor (B1) — but the per-source producer is structurally = today's single producer instantiated N times; the distribution head is the fan-out ([ADR-0043](0043-inprocess-raw-fanout-composition.md)) rather than the per-kind inter-tee.
- **Removing `capture` touches every reader** (producer / RTSP consumer / preview / levels / endpoints / runnability / UI). Greenfield — all migrate to pool-source resolution via `SourcePoolRegistry`. The widest contract ripple (A4) — readers are enumerated before the edit.
- **Demand-driven lifecycle preserved per source.** A source, as before, opens when ≥1 active consumer (now compose-kind) and closes after a 15 s grace ([ADR-0011](0011-shared-source-capture-refcount.md)). The per-source producer survives any failure of a consumer pipeline (device composition pipeline) of the same class that the producer survived a preview/rtsp failure.
- **GLib MainLoop invariant** ([ADR-0028](0028-receiver-glib-main-loop-for-finalizer-drain.md)) — unchanged; Source.Host gets the loop through `RtspServerHost`. Per-source producers and device pipelines iterate the same default GMainContext.
- **Runnability branches by `PoolSource.Kind`**, not by singular-capture fields; the preview/levels endpoints now resolve a source by `sourceId` (query param) rather than reading the single `cfg.Capture`.
- **Docs sync (in the implementation PRs):** [docs/contracts.md](../contracts.md) (`sources[]`/`PoolSource` shape, removal of `capture`), [docs/runtime-states.md](../runtime-states.md) (per-source producer lifecycle), [docs/hardware-detection.md](../hardware-detection.md) (pool enumerates addressable inputs), [docs/api.md](../api.md) (`GET /api/sources`), [docs/error-catalog.md](../error-catalog.md) (`view_source_unresolved`). CLAUDE.md §capture-pipeline invariant flip — at phase close together with `Status: Proposed → Accepted`.

## References

- [docs/phases/phase-10.md](../phases/phase-10.md) + [phase-10-plan.md](../phases/phase-10-plan.md) — phase log (scope/gate) and detailed plan (how-to). Design spec: [2026-06-09-phase10-virtual-devices-design.md](../superpowers/specs/2026-06-09-phase10-virtual-devices-design.md) §2.
- [ADR-0011](0011-shared-source-capture-refcount.md) — shared capture refcount + 15 s grace; this ADR changes only the **key** of the refcount (consumer-kind → sourceId) and preserves the semantics.
- [ADR-0031](0031-per-consumer-kind-inter-channels.md) — per-consumer-kind inter-channels; `{preview,rtsp}` 1-writer-1-reader pairs are not touched. The new compose path is [ADR-0043](0043-inprocess-raw-fanout-composition.md).
- [ADR-0038](0038-generalized-video-sourcetype-taxonomy.md) / [ADR-0040](0040-windows-screen-capture-element-and-addressing.md) — video `SourceType` addressing, reused by `PoolSource` video kinds.
- [ADR-0053](0053-source-native-audio-capture-working-rate.md) — native audio capture + working-rate; `PoolSource` mic-kind inherits it.
- [ADR-0043](0043-inprocess-raw-fanout-composition.md) — raw fan-out + per-device composition (how sources are distributed to devices). [ADR-0044](0044-multi-mount-rtsp-virtual-devices.md) — multi-mount RTSP + virtual-device config/lifecycle (how devices acquire source handles).
- [ADR-0026](0026-optional-substream-chains-and-per-substream-runnability.md) — per-substream runnability, generalized to per-source.
