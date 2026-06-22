# Phase 12 — Detailed Plan — Migrating the Source / Receiver hosts to Windows services

> Authoritative how-to for Phase 12. Status and progress live in this phase log (closed phases — `CHANGELOG.md`) §Phase 12 ledger.
> Execute via `rizocast-phase-implementation` (on top of superpowers:subagent-driven-development / executing-plans).
> Created: 2026-06-18. Phase log: [phase-12.md](phase-12.md). Paired phase: [Phase 13 — MSI installer](phase-13-plan.md) (depends on this one).
> **No unit tests are written** (operator directive, memory `no-unit-tests-source-feature-work`) — verification = `dotnet build` 0/0 + host-smoke under SCM + operator gate.
> ⚠ Line-refs are approximate — search by symbol.

## Engineering charter

> Each block is executed as a Superpowers AI Engineer; the applicable rules are in the block header.
- **Resource efficiency.** Under a service the GLib MainLoop invariant (ADR-0028) is mandatory — both hosts already have a loop (`RtspServerHost`, `GLibMainLoopHostedService`); graceful-stop MUST transition the pipeline to NULL and join the loop threads before the SCM timeout. The phase does not touch the media path → no new per-buffer allocations.
- **Streaming correctness.** Stop-under-SCM MUST finalize the recording (ffprobe `probe_score=100`) and not leave REFCOUNT>0 (cf. dormant-defect D2).
- **Commentary contract.** The new guard (`service_relative_datadir`) is commented with WHY referencing ADR-0064 (CWD=System32 under SCM), not WHAT.

## Reference / research (official sources)

- **.NET Windows Service hosting** — learn.microsoft.com/dotnet/core/extensions/windows-service (fetched 2026-06-18). `AddWindowsService(o => o.ServiceName=…)` is context-aware (no-op outside SCM) — already present in both hosts. Arguments are passed straight into `binpath=`:
  ```powershell
  sc.exe create "RizoCast.Source" binpath= "C:\...\Source.Host.exe --config C:\...\data\source.config.json --data-dir C:\...\data" start= auto
  sc.exe failure "RizoCast.Source" reset= 86400 actions= restart/5000/restart/5000/restart/30000
  ```
  `sc.exe failure` sets recovery (`reset=` seconds, `actions=` `type/delayMs` pairs); `sc.exe qfailure` reads it. The same page recommends self-contained publish — implemented in Phase 13.
- **`WindowsServiceHelpers.IsWindowsService()`** (`Microsoft.Extensions.Hosting.WindowsServices`) — detects SCM context for the fail-fast guard W3S.1/B2.

## TL;DR

Both hosts are **already architecturally ready** for Service mode: the `Program.Main` of each calls
`builder.Services.AddWindowsService(o => o.ServiceName = "RizoCast.{Source|Receiver}")`
([`src/Source.Host/Program.cs:64`](../../src/Source.Host/Program.cs), [`src/Receiver.Host/Program.cs:69`](../../src/Receiver.Host/Program.cs)).
`AddWindowsService()` is context-aware: no-op in console, active under SCM; **the same binary**, with no separate service entrypoint.

Therefore the "migration" is **not domain code**, but five operational problems that console mode was hiding:

1. **Working directory.** SCM starts the process with `CWD = C:\Windows\System32`. The path defaults are relative (`./data/...`) → config/logs/data would land in `System32\data`. **This is the central problem.**
2. **Account and Session 0.** Services are `LocalSystem` by default, non-interactive Session 0. For **Source** this breaks hardware capture (camera/mic/desktop `d3d11screencapturesrc`) — the main feasibility risk. **Receiver** does no capture → safe.
3. **Install / uninstall scaffolding** — absent (the operator manually runs `sc.exe create` from the CLAUDE.md example). Scripts + emission from publish are needed.
4. **Recovery / restart policy** — not set.
5. **Graceful stop within the SCM timeout** — verify that the GLib loops and native teardown fit.

Domain code does not need changing (except, possibly, a fail-fast on a relative data-dir under SCM — see W3S.1/B2). The decisions are recorded in **ADR-0064** (draft — §ADR below).

## Assumptions / closed open questions

- **OQ — is a separate service binary / `sc.exe`-only needed?** → **No.** `AddWindowsService()` is already in both hosts; we install the same `*.Host.exe`. Special modes (`--check-runtime`, `--probe-codecs`) are never passed by SCM — they are tooling/diagnostic-only.
- **OQ — how to resolve the working directory?** → **Absolute paths in `binPath` + `AppDirectory` in the service registry.** `sc.exe create` does NOT set a working directory; relative `./data/` under `CWD=System32` will break. The install script MUST pass `--config <abs>` and `--data-dir <abs>` **and** set the `HKLM\SYSTEM\CurrentControlSet\Services\<svc>\Parameters` / `AppDirectory` equivalent via the `ImagePath` directory. The simplest reliable path is **absolute `--config`/`--data-dir` only** (BaseDirectory-relative artifacts — `wwwroot`, cert, models — already resolve from `AppContext.BaseDirectory`, see below, they are unaffected).
- **OQ — account for Source?** → **Operator decision; by default we document the risk.** Hardware capture in Session 0 under `LocalSystem` may not see user-session devices. Options in §Risks/W3S.3. Receiver — `LocalSystem`/`NetworkService` is safe.
- **OQ — Receiver→Source dependency in SCM?** → **No hard depend.** Receiver resolves the device-mount **live** on `runtime/start` from Source `GET /api/devices` (ADR-0044), not at boot. SCM `depend=` is optional (cosmetic for autostart order), not a contract.
- **OQ — where do logs live under the service?** → JSON-Lines in `<data-dir>/logs/` (host-agnostic provider, [`RizoCast.Hosting/Logging/RizoCastLoggerProvider.cs`](../../src/RizoCast.Hosting/Logging/RizoCastLoggerProvider.cs)). Under a service there is no terminal → the terminal sink is harmless (writes nowhere), the file sink with 3-tier durability (WriteThrough + per-write flush + 30s timer) works as is. Requirement: data-dir **writable by the service account**.
- **OQ — TLS cert under the service?** → File-based (`certificatePath`, BaseDirectory-relative) works under any account. Store-based (`CurrentUser`) breaks under `LocalSystem` — **do not use store mode for the service** (it is file-based already, ADR-0037).

## What already works (do not touch)

| Aspect | State | File |
| --- | --- | --- |
| SCM toggle | `AddWindowsService()` in both | `Source.Host/Program.cs:64`, `Receiver.Host/Program.cs:69` |
| BaseDirectory-relative artifacts | `wwwroot`, cert, models resolve from `AppContext.BaseDirectory` — **not** from CWD → OK under the service | `Receiver.Host/Program.cs:58`, `KestrelTlsConfigurator.LoadCertificate(tls, AppContext.BaseDirectory)` |
| Graceful shutdown wiring | `IHostApplicationLifetime.ApplicationStopping` → all `StopAsync`; GLib loops `Quit()`+join 2s | `RtspServerHost`, `GLibMainLoopHostedService` |
| Native cleanup on stop | Source `GstRuntime.Deinit()` in `finally` around `app.Run()` | `Source.Host/Program.cs:181` |
| Logs without a console | File sink durable, terminal sink harmless without a TTY | `RizoCastLoggerProvider.cs` |
| Codec-probe under the service | `--probe-codecs` — the child is spawned from Source, inherits the service account; crash-isolation preserved (ADR-0048) | `CodecProbeChild` |

## The working-directory problem (in detail — this is the core of the spec)

Console mode: the operator runs `run.bat` from the install directory → `CWD = install-dir` → `./data/source.config.json` resolves to `install-dir\data\...`. Works.

Service mode: SCM starts the process with **`CWD = C:\Windows\System32`**. Defaults:
- `DefaultConfigPath = "./data/source.config.json"` ([`Program.cs:21`](../../src/Source.Host/Program.cs))
- `DefaultDataDir = "./data/"` ([`Program.cs:24`](../../src/Source.Host/Program.cs))

→ under the service without explicit arguments the config is looked up in `C:\Windows\System32\data\source.config.json` (doesn't exist → first-run defaults), logs are written to `System32\data\logs\` (no permissions for a non-System account → crash or log loss). **Receiver `wwwroot` is unaffected** — it is from `AppContext.BaseDirectory` (`Program.cs:58`), but its `--config`/`--data-dir` have the same relative ailment.

**Solution (ADR-0064):** the install script builds `binPath` with **absolute** `--config` and `--data-dir` pointing inside the install directory. The domain code optionally gets a fail-fast guard: if under SCM (`WindowsServiceHelpers.IsWindowsService()`) the data-dir is still relative — throw `service_relative_datadir` at boot, so it does not silently write to System32 (W3S.1/B2).

## Wave W3S.1: Domain guard + path resolution

**Acceptance:** `dotnet build` 0/0; launching under SCM with a relative `--data-dir` → loud fail `service_relative_datadir` (not a silent System32); launching with absolute paths → fine.
**Blocks:** B1, B2.

### Block B1: Confirm SCM invariants (no-code)
- **Inputs:** `Source.Host/Program.cs`, `Receiver.Host/Program.cs`, `RizoCastLoggerProvider.cs`.
- **Steps:**
  1. Verify that ALL disk-write paths (logs, data, recordings, dash, hardware-map.json, cert) are either BaseDirectory-relative or arrive via `--data-dir`/`--config`. Build a table "artifact → root".
  2. Confirm that no path is CWD-relative except the two defaults (`DefaultConfigPath`/`DefaultDataDir`).
- **Acceptance:** the table in this spec (see §Artifacts below) — closed.
- **Risk:** a hidden CWD-relative path in media-core (recording root). Check `RecordingConfig.Root` resolution (ADR: relative safe path under `wwwroot` → BaseDirectory, OK).

### Block B2: Fail-fast guard on a relative data-dir under the service
- **Inputs:** both `Program.cs`; package `Microsoft.Extensions.Hosting.WindowsServices` (already referenced — `WindowsServiceHelpers.IsWindowsService()`).
- **Steps:**
  1. After `ParseArgs`, before `WebApplication.CreateBuilder`: `if (WindowsServiceHelpers.IsWindowsService() && !Path.IsPathFullyQualified(dataDir)) throw` with code `service_relative_datadir` (stderr + non-zero exit → SCM marks a start error, the operator sees it in the Event Log).
  2. Symmetrically for `configPath`.
  3. XML-doc on the guard: WHY (CWD=System32 under SCM, ADR-0064).
- **Acceptance:** unit-free — console mode unaffected (`IsWindowsService()==false`), service mode with relative fails loudly.
- **Risk:** false positive if the operator deliberately passed relative in console — OK, the guard is only under SCM.
- **ADR:** new invariant → ADR-0064 §Consequences.

## Wave W3S.2: Install / uninstall tooling + publish emission

**Acceptance:** `install-service.ps1 -Role source|receiver` creates the service with absolute paths, a recovery policy, and auto-start; `uninstall-service.ps1` removes it; publish emits both scripts into the bundle.
**Blocks:** B1, B2, B3.

### Block B1: `build/install-service.ps1`
- **Inputs:** `sc.exe create` examples from CLAUDE.md:138 / TDD:575; publish layout (`publish/source/Source.Host.exe` + sibling `data/`, `runtime/`).
- **Steps:**
  1. Parameters: `-Role {source|receiver}`, `-InstallDir <abs>` (default = script directory), `-ServiceAccount` (default `LocalSystem`), `-StartMode {auto|demand}` (default `auto`), `-Password` (for a domain/gMSA account).
  2. Resolve absolutes: `$exe = Join-Path $InstallDir '<Role>.Host.exe'`; `$cfg = Join-Path $InstallDir 'data\<role>.config.json'`; `$dataDir = Join-Path $InstallDir 'data'`.
  3. `sc.exe create RizoCast.<Role> binPath= "`"$exe`" --config `"$cfg`" --data-dir `"$dataDir`"" start= $StartMode DisplayName= "RizoCast <Role>" obj= $ServiceAccount` (escaping the quotes inside `binPath=` is critical — spaces in paths).
  4. Description: `sc.exe description RizoCast.<Role> "<...>"`.
  5. Recovery: `sc.exe failure RizoCast.<Role> reset= 86400 actions= restart/5000/restart/5000/restart/30000` (restart after 5s twice, then 30s; counter reset — one day). See §Risks — for Source with hardware capture consider `restart` carefully (infinite restart with missing hardware = log spam).
  6. ACL: if `-ServiceAccount` is not `LocalSystem` — `icacls "$dataDir" /grant "<account>:(OI)(CI)M"` (data-dir + logs writable).
  7. Idempotent: if the service exists — `sc.exe stop` + `delete` + recreate (no backward-compat aliasing — clean recreation).
- **Acceptance:** `sc.exe qc RizoCast.Source` shows the absolute `binPath`, `START_TYPE=AUTO_START`, recovery actions.
- **Risk:** escaping `binPath=` is the most common `sc.exe` mistake; test an install-dir with a space (`C:\Program Files\RizoCast\`).

### Block B2: `build/uninstall-service.ps1`
- **Steps:** `-Role` → `sc.exe stop RizoCast.<Role>` (wait for `STOPPED` with a timeout), then `sc.exe delete`. Tolerant if the service is absent. Optional `-PurgeData` (NOT by default — operator data).
- **Acceptance:** the service is removed; a repeat run errors out cleanly (no error).

### Block B3: Emission into publish
- **Inputs:** [`build/publish-source.ps1`](../../build/publish-source.ps1) (run.bat is emitted ~1099–1119), `build/publish-receiver.ps1`.
- **Steps:**
  1. Copy `install-service.ps1`/`uninstall-service.ps1` into `publish/<role>/`.
  2. In `BUILD-INFO.txt` / the bundle README line add an example install command.
  3. `run.bat` stays for console mode (do not remove — dev/diagnostics).
- **Acceptance:** `publish/source/` and `publish/receiver/` contain both scripts; `pwsh install-service.ps1 -Role source` from the unpacked bundle brings up the service.
- **Doc-maintenance:** update CLAUDE.md §Build/publish (Windows Service line), TDD §deployment, ADR-0013 reference.

## Wave W3S.3: Account / Session 0 — feasibility for Source

**Acceptance:** operator host-smoke: Source as a service under the chosen account actually opens webcam/mic/desktop capture OR the limitation + recommended account is documented.
**Blocks:** B1.

### Block B1: Capture-under-Session-0 check
- **Context:** Services in Session 0 have no interactive desktop. Risks for Source:
  - `ksvideosrc`/`wasapi2src` (USB cam/mic) — usually available to device classes in Session 0 under `LocalSystem`, but **not guaranteed** for devices forwarded into a user session.
  - `d3d11screencapturesrc` (desktop, ADR-0040) — screen capture from Session 0 is **problematic** (no user desktop to capture; it would capture the Session-0 winlogon desktop, not the user's). High risk.
- **Steps:**
  1. Host-smoke matrix: {LocalSystem, dedicated user-account with "Log on as a service"} × {webcam, mic, desktop}.
  2. Record what works / what doesn't; for the desktop source — almost certainly a user session is needed (a service won't do) → document as a limitation (desktop-source = console mode / interactive).
  3. If a user-account: `install-service.ps1 -ServiceAccount` + `Password`; guide for the "Log on as a service" right (`secpol.msc` / `ntrights`).
- **Acceptance:** results table in evidence + an account recommendation in §Risks.
- **Risk:** **this is the spec's main feasibility gate.** If capture in Session 0 is impossible — Source-as-a-service is limited to non-desktop sources (IP-camera passthrough/decode work — they are network, not Session-bound). Receiver-as-a-service is unaffected (no capture).

## Wave W3S.4: Graceful-stop under SCM + gate

**Acceptance:** `sc.exe stop` of both services terminates the process cleanly within the SCM timeout; recording finalizes; no stuck GLib threads; no native leaks.
**Blocks:** B1.

### Block B1: Stop-under-SCM verify
- **Inputs:** SCM default stop timeout ≈ `ServicesPipeTimeout` (default ~30s — sufficient); GLib joins 2s each; .NET `HostOptions.ShutdownTimeout` (default 30s, ADR-0033).
- **Steps:**
  1. `sc.exe stop RizoCast.Source` during an active `runtime/start` (recording+DASH) → check: the recording file is finalized (ffprobe `probe_score=100`), GLib `rzc-rtsp-main-loop`/`rzc-receiver-glib-loop` joined, `GstRuntime.Deinit()` ran.
  2. Receiver: `sc.exe stop` during ingest → DASH session closed, no REFCOUNT>0 CRITICAL (cf. dormant-defect D2).
  3. Check the Event Log: clean `SERVICE_STOPPED`, not `1053` (timeout) / `7031` (unexpected termination).
  4. Memory: dump before/after several start/stop cycles under the service — compare with the console baseline (the GLib MainLoop invariant, ADR-0028 — both hosts have a loop, unchanged under the service).
- **Acceptance:** operator gate. Green items → ratify ADR-0064 Accepted, master-tracker Phase 3 "Windows Service verify" → done.
- **Risk:** if the `app.Run()` finally (`GstRuntime.Deinit`) under the service is not called on a hard SCM kill — but SCM sends a graceful stop first; 1053 only when the timeout is exceeded.

## Artifacts → path root (W3S.1/B1 table)

| Artifact | Root | Under the service |
| --- | --- | --- |
| `source/receiver.config.json` | `--config` (CWD-relative default) | **requires abs** (W3S.1/B2) |
| logs JSON-Lines | `<data-dir>/logs/` | **requires abs data-dir** + writable by the account |
| hardware-map.json (codec cache) | `<data-dir>/` | like logs |
| `wwwroot` (admin/webclient) | `AppContext.BaseDirectory` | OK (install-dir) |
| recordings | `wwwroot/recordings` (BaseDirectory) | OK |
| dash | `wwwroot/dash` (BaseDirectory) | OK |
| TLS cert (file) | `certificatePath` from BaseDirectory | OK (file mode; store mode — no) |
| YuNet model | `{BaseDirectory}/models/` | OK |
| GStreamer runtime | sibling `runtime/` from the exe (GstRuntime probe) | OK |

## Risks / decisions (summary)

| Risk | Severity | Mitigation |
| --- | --- | --- |
| CWD=System32 → relative paths in System32 | **High** | ADR-0064: install script gives abs `--config`/`--data-dir`; W3S.1/B2 fail-fast guard |
| Source desktop-capture in Session 0 | **High** | W3S.3: likely unsupported → desktop-source stays console/interactive; document |
| Source webcam/mic in Session 0 | Medium | W3S.3 host-smoke; on failure — dedicated user-account with "Log on as a service" |
| data-dir not writable by a non-System account | Medium | install script `icacls grant M` |
| SCM stop timeout vs GLib join | Low | 30s SCM ≫ 2s+2s join; W3S.4 verify |
| Infinite auto-restart of Source without hardware | Low | recovery `reset= 86400` + 3rd action 30s; not `restart` infinitely |
| TLS store-cert under LocalSystem | Low | file-based cert only for the service (already default) |

## Blockers / decisions log

| Date | Item | Tasks | Resolution |
| --- | --- | --- | --- |
| 2026-06-18 | Spec created | — | Both hosts are already `AddWindowsService()`-ready; scope = operational scaffolding + Session-0 feasibility, not domain code |

---

## ADR-0064 (draft) — Windows Service hosting: working-directory resolution + install tooling

> Move to `docs/adr/0064-windows-service-hosting.md` on ratification. Next free number = **0064**.

```markdown
# 0064. Windows Service hosting — absolute paths, install tooling, Session-0 policy

- Date: 2026-06-18
- Status: Proposed

## Context
Source.Host / Receiver.Host already call AddWindowsService() (context-aware no-op in
console). But the default config/data-dir paths are relative (`./data/...`), and SCM starts
the service with CWD=C:\Windows\System32 → artifacts drift into System32, logs are lost. The
hardware-capture source (Source) additionally runs into the Session-0 isolation of services
(no user-desktop for d3d11screencapturesrc; user-session devices not guaranteed).
Install was done manually via `sc.exe create` without a recovery/ACL/abs-path policy.

## Decision
1. Service installation MUST pass absolute `--config` and `--data-dir` (the install script
   resolves them from install-dir). BaseDirectory-relative artifacts (wwwroot/cert/models/runtime)
   are untouched — they are already not CWD-dependent.
2. Domain fail-fast guard under SCM: a relative data-dir/config → `service_relative_datadir`,
   non-zero exit (not a silent write to System32).
3. Install/uninstall — versioned `build/install-service.ps1`/`uninstall-service.ps1`, emitted
   into the portable bundle; recovery policy (restart 5s/5s/30s, reset 24h), auto-start,
   ACL grant for a non-LocalSystem account.
4. Source desktop-capture in Session-0 is NOT supported (the service sees only the Session-0 desktop);
   desktop-source stays console/interactive. Webcam/mic — per the host-smoke result (W3S.3).
   Receiver does no capture → LocalSystem is safe.
5. TLS for the service — file-based cert only (CurrentUser store mode breaks under LocalSystem).

## Consequences
### What it gives
- Dual console↔service mode from one binary with no domain changes.
- Predictable data/log placement; no silent log loss in System32.
- Reproducible install with recovery.
### What it costs
- Source-as-a-service is limited to non-desktop sources (desktop = interactive); IP-camera
  (network) sources work.
- Extra ACL/account management for a dedicated service account.
### Invariants
- Install ALWAYS gives abs `--config`/`--data-dir`; relative under SCM = fail-fast.
- Receiver does not depend on Source in SCM (`depend=` is cosmetic; the mount resolves live, ADR-0044).
- The GLib MainLoop invariant (ADR-0028) is preserved under the service — both hosts have a loop.
- Reflected in CLAUDE.md §Build/publish, TDD §deployment, ADR-0013.
```
