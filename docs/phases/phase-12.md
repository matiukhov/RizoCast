# Phase 12 — Source / Receiver as Windows services

> Phase log: *what* and *why*. Status — in this phase log (closed phases — `CHANGELOG.md`) §Phase 12 ledger. Detailed plan (*how*): [phase-12-plan.md](phase-12-plan.md).
> Created: 2026-06-18 (carved out of the Phase 3 "Operational hardening" task "Windows Service verify" into a standalone phase at the operator's request).

## Scope

Move the terminal hosts `Source.Host.exe` / `Receiver.Host.exe` from console mode to a full-fledged run as Windows services under the SCM. Both hosts **already** call `AddWindowsService()` (context-aware), so the phase is not domain code but the closing of operational gaps that console mode concealed:

1. The working directory under the SCM = `C:\Windows\System32` breaks the relative path defaults (`./data/...`) → config/logs drift into System32.
2. Account and Session-0 isolation: for Source, hardware capture (camera/mic/desktop) in Session 0 is at risk; Receiver is safe.
3. Install/uninstall scaffolding (`build/install-service.ps1` + recovery + ACL) — absent.
4. Recovery / restart policy.
5. Graceful stop within the SCM timeout (GLib loops, native teardown, recording finalization).

Architectural decisions are captured in **ADR-0064** (Proposed → Accepted at the gate).

## Out of scope

- MSI installer — a separate **[Phase 13](phase-13.md)** (depends on this one; Phase 12 provides `install-service.ps1` as a dev/fallback, Phase 13 — a production MSI `ServiceInstall`).
- Desktop-source under a service (Session-0 limitation — document, not solve).
- Auth/TLS changes (TLS is already a file-based cert, works under any account).
- Domain media-plane changes.

## Open questions

All closed in the plan (§Assumptions). Key resolutions: abs paths via the install script + a fail-fast guard; LocalSystem by default; Receiver does not depend on Source under the SCM (mount resolved live, ADR-0044); file-based cert only.

## Gate criteria

Operator host-smoke under the SCM (details — plan W3S.4):
1. `install-service.ps1 -Role {source,receiver}` installs the service with abs paths, auto-start, recovery; the service starts, `/admin` (Source) / WebClient (Receiver) respond.
2. Source capture-under-Session-0 matrix: webcam/mic work OR the limitation + recommended account is documented; desktop-source documented as console-only.
3. `sc.exe stop` during an active `runtime/start`: recording is finalized (ffprobe `probe_score=100`), GLib threads joined, no REFCOUNT>0 CRITICAL, Event Log clean (no 1053/7031).
4. `dotnet build` 0/0; IT default suite green (console-mode regression).
5. ADR-0064 → Accepted; CLAUDE.md §Build/publish + TDD §deployment synchronized.

## Dependencies / relationships

- **Owner history:** carved out of Phase 3 (deferred) "Operational hardening" — Windows Service verify was an item there without detail.
- **Blocks:** [Phase 13](phase-13.md) (the MSI implements the install part of ADR-0064).
- **ADR:** 0064 (new, service-hosting).
