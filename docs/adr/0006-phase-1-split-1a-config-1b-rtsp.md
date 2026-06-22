# 0006. Phase 1 split into 1a (config via web UI) and 1b (RTSP + VLC)

- Date: 2026-05-13
- Status: Accepted

## Context

The original Phase 1 described: Contracts → Host + RizoCast.Source → MediaCore.Source → VLC gate. This lumped two independent problems into one phase:
1. Configuration UX and hardware discovery without a media plane.
2. Media pipeline + RTSP + codec validation.

By mixing them, we:
- Defer UX feedback until the end of the phase.
- Make diagnosis more expensive (config bug vs pipeline bug).
- Violate the invariant "hardware is not opened on passive calls" under the pressure of "it's almost done."

## Decision

Phase 1 is split into two sub-stages with independent gates:

- **Phase 1a — Discovery & config via web UI.** Contracts (Source slice), thin Source.Host, RizoCast.Source (config, runtime state, hardware detection, codec map, API without media plane), SourceAdminClient slice (Settings + detection + Logs). Gate: the operator runs detection via the UI, sees the catalog/codec map, saves a valid config.
- **Phase 1b — RTSP media plane.** RizoCast.MediaCore.Source (gstreamer-sharp + gst-rtsp-server-sharp, AV1+Opus and H.264+AAC, RTSP server), Preview tab and RTSP controls in SourceAdminClient. Gate: VLC plays both presets and test mode.

## Consequences

- Config bugs are caught before the pipeline starts masking them.
- Hardware detection lives on its own from the very start — the invariant holds naturally.
- Media endpoints in Phase 1a return `preview_unavailable`/501; this is documented in [api.md](../api.md).
- TDD §Phasing, §Replication Guide, CLAUDE.md §Phasing updated for 1a/1b. The memory project_phase1_sequencing is recorded.

See TDD §Phasing / Implementation Priority.
