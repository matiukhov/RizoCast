# Phase 13 — MSI installers (WiX) for Source / Receiver

> Phase log: *what* and *why*. Status — in this phase log (closed phases — `CHANGELOG.md`) §Phase 13 ledger. Detailed plan (*how*): [phase-13-plan.md](phase-13-plan.md).
> Created: 2026-06-18 (operator request). **Depends on [Phase 12](phase-12.md)** — does not start until it is closed.

## Scope

Provide a production-grade installation of both hosts as Windows services via native **WiX/MSI** installers. Implements the install part of ADR-0064 (Phase 12) through an industrial channel instead of manual `sc.exe`.

Operator-ratified decisions (2026-06-18):

| Question | Decision |
| --- | --- |
| Technology | **WiX v5 / MSI** (`WixToolset.Sdk`, `dotnet build`) |
| Packaging | **Two separate MSIs** (`RizoCast.Source.msi`, `RizoCast.Receiver.msi`) — hosts are often on different machines |
| Mode | **Service only** (`ServiceInstall`/`ServiceControl`); portable zip (ADR-0013) remains in parallel |
| .NET runtime | **Self-contained** (embedded) — .NET is not a prerequisite; changes the publish scripts |

Each MSI: self-contained publish tree + GStreamer `runtime/` + wwwroot + seed config + models + CUDA redist → Program Files; registers a same-named service with absolute `--config`/`--data-dir` from `[INSTALLFOLDER]` (resolves CWD=System32), recovery, ACL; preserves operator data on upgrade/uninstall.

Architectural decisions — **ADR-0065** (Proposed → Accepted at gate).

## Out of scope

- Switching the hosts to service mode as such — that is **[Phase 12](phase-12.md)** (a prerequisite).
- Code signing the MSI (Phase 3 "Operational hardening" as a separate task; in the plan — a placeholder `signtool` hook).
- Portable zip channel (ADR-0013) — kept unchanged, not part of the MSI.
- Bootstrapper for installing .NET (not needed — self-contained).

## Open questions

Closed in the plan (§Assumptions). Key ones: per-machine/x64; data-dir inside the install directory; seed config `NeverOverwrite`; recordings created by the runtime (outside the MSI harvest) → upgrade preserves them; LocalSystem default + `SERVICEACCOUNT` property; MajorUpgrade with stable UpgradeCodes.

## Gate criteria

Operator install→use→upgrade→uninstall on a clean VM (details — plan W3I.4):
1. Install Source.msi on clean Windows x64 **without .NET 10** → service starts → `/admin` responds → post-install `--check-runtime` OK → capture host-smoke (accounting for the Session-0 caveat from Phase 12).
2. Receiver.msi → WebClient responds → ingest + recording (follow-on workstream).
3. Upgrade vN→vN+1: operator config + recordings preserved, service recreated, version updated.
4. Uninstall: service removed (`sc.exe qc` empty), binaries/runtime deleted, operator data per policy (`PURGEDATA`).
5. Event Log clean on upgrade-stop (no 1053/7031); `dotnet build` of both `.wixproj` 0/0.
6. ADR-0065 → Accepted; CLAUDE.md §Build/publish + TDD §deployment + ADR-0013 (self-contained amend) synchronized.

## Dependencies / relationships

- **Depends on:** [Phase 12](phase-12.md) (service-hosting + ADR-0064). MSI = the production channel for the install part.
- **ADR:** 0065 (new, MSI installers); amends ADR-0013 (self-contained).
