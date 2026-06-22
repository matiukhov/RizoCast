# 0007. Recording and LL-DASH — independent enable, synchronous lifecycle

- Date: 2026-05-13
- Status: Accepted

## Context

The Receiver has two branch categories: recording (local MKV / fragmented MP4 file) and LL-DASH (browser delivery). The open question: how to enable them and how to manage the lifecycle.

Options:
1. Per-branch start/stop API — flexible, but multiplies race conditions, conflicts with the shared `rtspsrc` (ADR-0003).
2. Single runtime, both branches always-on — simple, but no use case for "recording only" or "streaming only."
3. Independent enable in config, shared runtime start/stop — independent enabling, single lifecycle.

## Decision

- Config independently enables each branch (`recording.enabled`, `dash.enabled`). At least one must be `true` — otherwise the config is not-runnable.
- `POST /api/runtime/start` brings up all enabled branches atomically (subject to startup gates).
- `POST /api/runtime/stop` stops them synchronously and finalizes artifacts.
- A per-branch start/stop API does not exist.

## Consequences

- Both branches are independent consumers of one shared `rtspsrc` (via `tee` + `queue`). Neither opens a second RTSP session.
- The recording branch is critical for runtime integrity: overflow / buffer drop → fail runtime.
- The LL-DASH branch is degradation-capable: it can drop oldest live buffers under pressure without failing.
- If all enabled branches are unusable on startup → fail fast (`no_usable_branch`).
- A branch failure mid-run moves the runtime to degraded if at least one enabled branch is usable.

See TDD §RizoCast.Receiver, §RizoCast.MediaCore.Receiver, ADR-0003.
