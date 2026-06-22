# Phase 13 — Detailed Plan — MSI installers (WiX) for Source / Receiver

> Authoritative how-to for Phase 13. Status and progress — in this phase log (closed phases — `CHANGELOG.md`) §Phase 13 ledger.
> Execute via `rizocast-phase-implementation` (on top of superpowers:subagent-driven-development / executing-plans).
> Created: 2026-06-18. Phase log: [phase-13.md](phase-13.md).
> **Depends on [Phase 12 — Windows Service](phase-12-plan.md)** (ADR-0064 — service-hosting) and [ADR-0013](../adr/0013-portable-distribution-windows-x64.md) (portable distribution). Phase 13 does not start until Phase 12 is closed (the MSI implements the install part of ADR-0064).
> **No unit tests are written** (operator directive, memory `no-unit-tests-source-feature-work`) — verification = `dotnet build` 0/0 + MSI install/uninstall host-smoke on a clean VM + operator-gate.
> ⚠ Line refs are approximate — search by symbol.

## Engineering charter

> Each block is executed as a Superpowers AI Engineer; applicable rules are in the block header.
- **Resource efficiency.** Self-contained publish does NOT enable trimming (gstreamer-sharp reflection/P-Invoke breaks) — an explicit constraint in W3I.1. The MSI harvest must not duplicate or drop native DLLs.
- **Streaming correctness.** The phase does not touch the media path; but the gate MUST include a post-install `--check-runtime` (GStreamer native DLLs in place) — the class of bugs that `gst-inspect` does not catch (ADR-0034).
- **Commentary contract.** WiX `Package.wxs`: stable `UpgradeCode`s (one GUID per role) and path escaping in `Arguments` are commented with WHY (collision risk, spaces in `Program Files`), with a reference to ADR-0065/0064.

## Reference / research (official sources)

- **WiX v5 ServiceInstall/ServiceControl** — github.com/wixtoolset/wix `ServiceInstall/OwnProcess.wxs` (fetched 2026-06-18). The canonical pattern for installing + controlling a service within a component:
  ```xml
  <Component Directory="INSTALLFOLDER">
    <File Id="SourceHostExe" Source="Source.Host.exe" />
    <ServiceInstall Name="RizoCast.Source" Type="ownProcess" Start="auto" ErrorControl="normal"
        Account="[SERVICEACCOUNT]" Password="[SERVICEPASSWORD]"
        Arguments="--config &quot;[INSTALLFOLDER]data\source.config.json&quot; --data-dir &quot;[INSTALLFOLDER]data&quot;">
      <ServiceConfig OnInstall="yes" OnReinstall="yes" DelayedAutoStart="no" />
      <ServiceConfigFailureActions ResetPeriod="86400" OnInstall="yes"/>
    </ServiceInstall>
    <ServiceControl Name="RizoCast.Source" Start="install" Stop="both" Remove="uninstall" Wait="yes" />
  </Component>
  ```
  Recovery actions — the native `ServiceConfigFailureActions` (WiX v5; in v4 `util:ServiceConfig` was required). `Stop="both"` is critical for upgrade (stop the old service before replacing files).
- **WiX `Files Include="**"` harvest** — github.com/wixtoolset/wix `HarvestFiles/ComponentGroup.wxs` (fetched 2026-06-18). Wildcard harvest of the entire publish tree (hundreds of GStreamer DLLs) with exclusions:
  ```xml
  <ComponentGroup Id="Files" Directory="INSTALLFOLDER" Source="$(PublishDir)">
    <Files Include="**">
      <Exclude Files="data\source.config.json" />
    </Files>
  </ComponentGroup>
  ```
  Removes manual component maintenance when the GStreamer whitelist changes (ADR-0013). Caveat: `Files` in per-user does not pass ICE — ours is per-machine, OK.
- **.NET self-contained publish** — learn.microsoft.com/dotnet/core/extensions/windows-service §Publish (fetched 2026-06-18): MS recommends a self-contained `.exe` for a service ("less error-prone, no dependent files"). `dotnet publish -r win-x64 --self-contained true`.

## Ratified decisions (operator, 2026-06-18)

| Question | Decision | Consequence |
| --- | --- | --- |
| Technology | **WiX / MSI** (WiX v5, `WixToolset.Sdk`) | Native MSI with `ServiceInstall`/`ServiceControl`, silent mode, GPO deployment, correct uninstall/rollback |
| Packaging | **Two separate MSIs** (`RizoCast.Source.msi`, `RizoCast.Receiver.msi`) | Source and Receiver are often on different machines (capture host vs receiver server); independent ProductCode/UpgradeCode |
| Mode | **Service only** | The MSI always registers a Windows service via `ServiceInstall`; portable (run.bat) remains only in the ADR-0013 zip bundle, **not** in the MSI |
| .NET runtime | **Self-contained** | Switch publish to `--self-contained true`; .NET 10 is NOT a prerequisite; the MSI is self-sufficient (apart from the OS + GPU drivers) |

## TL;DR

Two self-sufficient MSIs. Each one: lays down the self-contained publish (`*.Host.exe` + .NET runtime + GStreamer `runtime/` + `wwwroot` + `data/` seed + models + CUDA redist), registers a same-named Windows service with absolute `--config`/`--data-dir` (per ADR-0064), sets a recovery policy, an ACL on the data-dir, and removes everything cleanly on uninstall. The domain code is not changed; what changes is the **publish scripts** (self-contained) and a **WiX project** is added per host.

The main difficulties: (1) **GStreamer `runtime/` ~hundreds of files** — harvest into WiX components (heat/`Files` wildcard); (2) **data-dir semantics** — the operator's config/logs/recordings must NOT be overwritten on upgrade/uninstall (`Permanent`/`NeverOverwrite`); (3) **service stop before upgrade** (`ServiceControl Stop+Remove`); (4) **self-contained inflates the MSI** (~150–250 MB with GStreamer+runtime) — acceptable.

## Assumptions / closed open questions

- **OQ — WiX version and build?** → **WiX v5 SDK-style project** (`WixToolset.Sdk` PackageReference, `dotnet build` builds the `.msi`). Not legacy WiX 3 `candle/light`. CI-friendly, does not require a separate WiX install.
- **OQ — per-machine or per-user?** → **per-machine** (`InstallScope=perMachine`, requires elevation). Services are a machine resource; per-user is pointless.
- **OQ — where to install?** → `[ProgramFiles64Folder]\RizoCast\<Source|Receiver>\` (`Platform=x64`, ADR-0013 — win-x64 only). The absolute path is known to the MSI → used for the service `binPath` and `--config`/`--data-dir` (resolves CWD=System32 from ADR-0064).
- **OQ — where is the data-dir?** → **inside the install directory**: `[INSTALLFOLDER]data\`. The alternative `[CommonAppDataFolder]\RizoCast\` (ProgramData) was considered, but install-local is simpler for the portable parallel and matches the zip-bundle layout. Config/logs/recordings — the operator's, marked `NeverOverwrite`/in a separate feature so upgrade does not touch them.
- **OQ — service account?** → the MSI installs under **LocalSystem by default** (`ServiceInstall@Account` empty = LocalSystem). A dedicated user account — via the `SERVICEACCOUNT`/`SERVICEPASSWORD` properties (silent parameters); for Source with hardware capture in Session 0 — see ADR-0064 §Session-0 risk (desktop-source is not supported under a service).
- **OQ — upgrade strategy?** → **MajorUpgrade** (`MajorUpgrade Schedule=afterInstallInitialize`, `DowngradeErrorMessage`). A stable `UpgradeCode` per role; `ProductCode` auto-changes per version. Service Stop+Remove before files, recreate after (`ServiceControl`).
- **OQ — TLS cert / first-run config?** → the MSI lays down **only the seed config** (first-run defaults, `H264Aac`, loopback bind) if the file is absent (`NeverOverwrite`). The TLS cert is provisioned by the operator after installation (`POST /api/tls/provision`, ADR-0054) — the MSI does not generate it.
- **OQ — .NET runtime detection?** → not needed (self-contained). MSI prerequisites = only Windows x64 + (for hardware encode) an operator GPU driver (outside MSI scope, ADR-0049).
- **OQ — code signing?** → **placeholder** (Phase 3 includes code signing as a separate task). The spec provides for a `signtool` hook on the `.msi` in CI, but cert provisioning is outside the scope of this sub-spec.

## Dependency on other specs

- **ADR-0064 (service-hosting)** — the MSI implements the install part: absolute `--config`/`--data-dir`, recovery, ACL. The `install-service.ps1` from that spec becomes a **fallback/dev tool**; in production the MSI `ServiceInstall` plays the role. The fail-fast guard `service_relative_datadir` remains as insurance (the MSI always gives an abs path, but the guard catches manual misconfig).
- **ADR-0013 (portable zip)** — kept in parallel: zip bundle (run.bat, console/portable) + MSI (service). Two distribution channels, one publish output.

## Wave W3I.1: Self-contained publish

**Acceptance:** `publish-source.ps1`/`publish-receiver.ps1` produce a self-contained bundle (`*.Host.exe` runs on a clean VM without .NET 10); `--check-runtime` green; the size is documented.
**Blocks:** B1, B2.

### Block B1: Switch publish to self-contained
- **Inputs:** [`build/publish-source.ps1`](../../build/publish-source.ps1), `build/publish-receiver.ps1` (currently `--self-contained false`).
- **Steps:**
  1. `dotnet publish -r win-x64 --self-contained true` (+ optional `-p:PublishTrimmed=false` — trimming is risky with gstreamer-sharp reflection/P-Invoke, do NOT enable).
  2. Verify that the GStreamer `runtime/` copy whitelist + CUDA redist + wwwroot + models did not change (orthogonal to self-contained).
  3. `--check-runtime` smoke on a clean VM (without .NET 10) → OK.
  4. Record the size increase in `BUILD-INFO.txt`.
- **Acceptance:** the bundle runs on Windows x64 without .NET installed; ADR-0013 §target-machine updated ("no need to install the .NET runtime").
- **Risk:** ReadyToRun/trimming breaks gstreamer-sharp — do NOT touch trimming; R2R is optional (`-p:PublishReadyToRun=true`) for startup, but verify native-init.
- **ADR:** ADR-0013 §Consequences amend (self-contained) — note in ADR-0065.

### Block B2: Confirm data/seed layout
- **Steps:** verify that the `data/` seed (first-run config) and empty `wwwroot/recordings`,`wwwroot/dash` are created — for the MSI this is the input harvest. Decide: the seed config is laid down by the MSI (NeverOverwrite), the empty dirs are created by the service on boot (`Receiver.Host/Program.cs:58` already creates the wwwroot tree from BaseDirectory) → the MSI creates only `data\` + lays down the seed.
- **Acceptance:** the list of "what is in the MSI vs what the runtime creates" is recorded (§Harvest table).

## Wave W3I.2: WiX projects (one per host)

**Acceptance:** `dotnet build` of each `.wixproj` produces a `.msi`; install on a clean VM lays down the files + the service (auto-start); the service starts; `/admin` (Source) / WebClient (Receiver) respond.
**Blocks:** B1–B4.

### Block B1: WiX project skeleton
- **Inputs:** WiX v5 docs; publish output `publish/source/`, `publish/receiver/`.
- **Steps:**
  1. `build/installer/RizoCast.Source.Installer/RizoCast.Source.Installer.wixproj` + `Package.wxs`; symmetrically for Receiver.
  2. `Package`: `Name`, `Manufacturer`, stable `UpgradeCode` (one GUID per role — fix it in a comment, do NOT change), `Version` from `BUILD-INFO`/CI, `InstallerVersion=500`, `Scope=perMachine`.
  3. `Platform=x64`, `[ProgramFiles64Folder]\RizoCast\<Role>` as `INSTALLFOLDER`.
  4. `MajorUpgrade Schedule=afterInstallInitialize DowngradeErrorMessage=...`.
  5. `MediaTemplate EmbedCab=yes` (one self-sufficient .msi).
- **Acceptance:** the `.msi` builds; `msiexec /i` lays down the files in Program Files.
- **Risk:** mixing up the UpgradeCode between Source/Receiver → upgrading one wipes the other. Different GUIDs, in comments.

### Block B2: File harvest (GStreamer runtime + publish tree)
- **Inputs:** the self-contained publish tree (hundreds of files: .NET runtime DLLs + `runtime/bin` + `runtime/lib/gstreamer-1.0` + wwwroot hashed bundles).
- **Steps:**
  1. WiX v5 `Files` element (wildcard harvest of the entire publish directory) OR heat-style component auto-generation. Prefer `<Files Include="$(PublishDir)\**"/>` (WiX v5 auto-components) — less manual maintenance when the GStreamer whitelist changes.
  2. Exclude from harvest: `data\*` (seed config — a separate component with NeverOverwrite), `install-service.ps1`/`run.bat` (optionally keep for dev — decide).
  3. KeyPath/componentization — automatic (WiX v5 per-file).
- **Acceptance:** all runtime DLLs make it into the MSI; `--check-runtime` after install is green (meaning the GStreamer DLLs are in place).
- **Risk:** a missing native DLL → a runtime crash that `gst-inspect` does not catch (the same class of bugs that `--check-runtime` catches, ADR-0034). Therefore a post-install `--check-runtime` smoke is mandatory.

### Block B3: ServiceInstall / ServiceControl
- **Inputs:** ADR-0064 (recovery, abs paths, account); service names `RizoCast.Source`/`RizoCast.Receiver`.
- **Steps:**
  1. On the component with `*.Host.exe`:
     ```xml
     <ServiceInstall Id="Svc" Name="RizoCast.Source" DisplayName="RizoCast Source"
        Type="ownProcess" Start="auto" ErrorControl="normal"
        Account="[SERVICEACCOUNT]" Password="[SERVICEPASSWORD]"
        Arguments="--config &quot;[INSTALLFOLDER]data\source.config.json&quot; --data-dir &quot;[INSTALLFOLDER]data&quot;"
        Description="...">
       <ServiceConfig OnInstall="yes" OnReinstall="yes" DelayedAutoStart="no"/>
       <util:ServiceConfig FirstFailureActionType="restart" SecondFailureActionType="restart"
          ThirdFailureActionType="restart" RestartServiceDelayInSeconds="5" ResetPeriodInDays="1"/>
     </ServiceInstall>
     <ServiceControl Id="SvcCtl" Name="RizoCast.Source"
        Start="install" Stop="both" Remove="uninstall" Wait="yes"/>
     ```
  2. `[SERVICEACCOUNT]` default empty → LocalSystem; silent override `msiexec /i ... SERVICEACCOUNT=DOMAIN\svc SERVICEPASSWORD=...`.
  3. `WixUtilExtension` for `util:ServiceConfig` (recovery actions — the native `ServiceConfig` does not fully cover them).
  4. **The service arguments give absolute paths** (`[INSTALLFOLDER]` is resolved by the MSI) → resolves CWD=System32 (ADR-0064). Quotes around paths with spaces (`Program Files`) — critical.
- **Acceptance:** after install the service `RizoCast.<Role>` is registered (`sc.exe qc` → abs binPath, AUTO_START, recovery actions), started, responds over HTTP.
- **Risk:** escaping `&quot;` in `Arguments` — a common mistake; test in `C:\Program Files\` (space). `Stop="both"` is mandatory for upgrade (stop the old service before replacing the files).

### Block B4: data-dir ACL + seed config + preserving operator data
- **Steps:**
  1. Seed-config component: `source/receiver.config.json` with `NeverOverwrite="yes"` → upgrade/repair does NOT overwrite the operator config.
  2. `data\` + `data\logs\` + `wwwroot\recordings\`,`wwwroot\dash\` are marked so that uninstall does NOT delete them if non-empty — via `Permanent="yes"` on the data components OR leave the runtime to create them (recordings/dash are not harvested by the MSI, created by the service). Config/logs: `Permanent` so uninstall does not remove them (operator data).
  3. ACL for non-LocalSystem: `util:PermissionEx` grant Modify on `data\` for `[SERVICEACCOUNT]` (if set). LocalSystem requires no rights.
- **Acceptance:** upgrade preserves config+recordings; uninstall leaves recordings/config (operator data), deletes binaries/runtime.
- **Risk:** a `Permanent` data component remains after a full uninstall → "litter" in Program Files. Compromise: documented — the operator cleans recordings up themselves; or a UI checkbox "delete data" (the `PURGEDATA` property, custom action). Decide at the gate.

## Wave W3I.3: UI, silent mode, branding

**Acceptance:** interactive install (WixUI dialog set) + fully silent (`msiexec /i /qn`); EULA/LICENSES shown; icons/shortcuts.
**Blocks:** B1.

### Block B1: WixUI + silent + licenses
- **Steps:**
  1. `WixUIExtension`, `WixUI_InstallDir` ruleset (folder selection) OR `WixUI_Minimal` (fewer steps — the service does not require feature selection).
  2. EULA: LGPL-2.1 (GStreamer) + Apache/MIT + NVIDIA CUDA EULA (from `LICENSES/`, ADR-0013) as `WixVariable WixUILicenseRtf`.
  3. Silent: all decisions via properties (`SERVICEACCOUNT`, `INSTALLFOLDER`, `PURGEDATA`) → `/qn` deployment and GPO.
  4. A shortcut to the `/admin` URL (Source) / WebClient URL (Receiver) — an optional Start-menu entry.
- **Acceptance:** double-click → wizard installs; `/qn` installs without UI; licenses are visible.

## Wave W3I.4: Build in CI + gate

**Acceptance:** `build/publish-installer.ps1` (or an MSBuild target) produces both `.msi`s; the install→use→upgrade→uninstall cycle on a clean VM is green (operator-gate).
**Blocks:** B1, B2.

### Block B1: `build/publish-installer.ps1`
- **Steps:**
  1. Depends on the publish output: first `publish-source.ps1`/`publish-receiver.ps1` (self-contained), then `dotnet build *.wixproj -p:PublishDir=...` → `.msi` in `publish/installers/`.
  2. Version from a single source (`BUILD-INFO`/git tag) → `Package@Version`.
  3. A (placeholder) hook for `signtool sign` on the `.msi` — cert provisioning is outside scope (Phase 3 code-signing task).
- **Acceptance:** both `.msi`s are emitted; BUILD-INFO stamps the version.

### Block B2: Install/upgrade/uninstall gate (clean VM)
- **Steps:**
  1. A clean Windows x64 VM (without .NET 10) → install Source.msi → service starts → `/admin` responds → `--check-runtime` OK → host-smoke (capture, see ADR-0064 Session-0 caveat).
  2. The same Receiver.msi on a second VM → WebClient responds → ingest+recording (follow-on workstream).
  3. Upgrade: install vN, then vN+1 → config/recordings preserved, service recreated, version updated.
  4. Uninstall → service removed (`sc.exe qc` → none), binaries/runtime deleted, operator data per policy (B4) preserved/deleted.
  5. Event Log clean (no 1053/7031 on stop during upgrade — cf. ADR-0064 W3S.4 graceful-stop).
- **Acceptance:** operator-gate green → ADR-0065 Accepted, master-tracker Phase 3 "installer" → done.
- **Risk:** Session-0 hardware capture for Source under a service (ADR-0064 §W3S.3) — the installer does not change this risk; for desktop-source the operator uses portable/console.

## Harvest table (what is in the MSI vs what the runtime creates)

| Artifact | Source | In MSI? | Policy |
| --- | --- | --- | --- |
| `*.Host.exe` + .NET runtime | self-contained publish | Yes | replace on upgrade |
| `runtime/bin`, `runtime/lib/gstreamer-1.0` | publish whitelist | Yes | replace |
| CUDA redist | publish (conditional) | Yes | replace |
| `wwwroot/admin`/WebClient | publish | Yes | replace |
| `models/` (YuNet) | publish | Yes | replace |
| `data\<role>.config.json` (seed) | MSI seed | Yes | **NeverOverwrite** (operator config) |
| `data\logs\` | runtime | No | service creates; Permanent directory |
| `wwwroot\recordings`,`wwwroot\dash` | runtime (`Program.cs:58`) | No | service creates; uninstall does not touch |
| TLS cert | operator (`/api/tls/provision`) | No | outside the MSI |
| install-service.ps1 / run.bat | publish (dev/fallback) | Optional | decide in B2 |

## Risks / decisions (summary)

| Risk | Severity | Mitigation |
| --- | --- | --- |
| A missing native DLL in the harvest | High | wildcard harvest of the entire publish tree + post-install `--check-runtime` in the gate |
| `Arguments` escaping of paths with spaces | High | quotes `&quot;[INSTALLFOLDER]...&quot;`; test in `Program Files` |
| Upgrade wipes the operator config/recordings | High | NeverOverwrite seed + Permanent data + runtime-created recordings outside the MSI |
| Source hardware capture in Session 0 | High | unchanged (ADR-0064); desktop-source = portable/console; documented |
| UpgradeCode collision Source/Receiver | Medium | different stable GUIDs, in comments |
| Self-contained inflates the MSI (~150–250 MB) | Low | acceptable; EmbedCab; no .NET prerequisite in exchange |
| Permanent data = litter after uninstall | Low | PURGEDATA property (opt-in) or documented manual cleanup |
| Unsigned MSI → SmartScreen | Medium | signtool hook (Phase 3 code-signing, separately) |

## File structure (new)

| File | Wave | What |
| --- | --- | --- |
| `build/publish-source.ps1` (edit) | W3I.1 | `--self-contained true` |
| `build/publish-receiver.ps1` (edit) | W3I.1 | `--self-contained true` |
| `build/installer/RizoCast.Source.Installer/*.wixproj`,`Package.wxs` | W3I.2 | Source MSI |
| `build/installer/RizoCast.Receiver.Installer/*.wixproj`,`Package.wxs` | W3I.2 | Receiver MSI |
| `build/publish-installer.ps1` | W3I.4 | orchestrates publish→wix→msi |
| `docs/adr/0065-msi-installers-self-contained-service.md` | gate | ADR (after ratification) |

## Blockers / decisions log

| Date | Item | Tasks | Resolution |
| --- | --- | --- | --- |
| 2026-06-18 | Spec created | — | WiX/MSI, 2 separate MSIs, service-only, self-contained (operator-ratified) |

---

## ADR-0065 (draft) — MSI installers: self-contained, service-only, separate packages

> Move to `docs/adr/0065-msi-installers-self-contained-service.md` upon ratification. The next free number after 0064 (service-hosting, Proposed) = **0065**.

```markdown
# 0065. MSI installers for Source/Receiver — WiX, self-contained, service-only, separate packages

- Date: 2026-06-18
- Status: Proposed

## Context
Distribution was a portable zip (ADR-0013, double-click run.bat). For production deployment
as Windows services (ADR-0064) a standard installer is needed: service registration with
recovery/ACL, correct upgrade/uninstall, silent/GPO deployment. Source and Receiver
are usually on different machines. The current framework-dependent publish requires .NET 10 on
the target machine — an extra prerequisite for the operator.

## Decision
1. Two separate WiX v5 MSIs: RizoCast.Source.msi, RizoCast.Receiver.msi (different
   stable UpgradeCodes; per-machine, x64, ProgramFiles64).
2. Publish is switched to self-contained (--self-contained true; trimming is NOT enabled
   because of gstreamer-sharp reflection/P-Invoke) → .NET 10 is not a prerequisite.
3. MSI service-only: ServiceInstall/ServiceControl registers a Windows service with
   absolute --config/--data-dir ([INSTALLFOLDER]data\...), recovery (util:ServiceConfig
   restart 5/5/30s, reset 24h), Stop=both for upgrade. Implements the install part of ADR-0064.
4. Operator data is protected: seed config NeverOverwrite, recordings/logs created
   by the runtime (outside the MSI harvest), upgrade preserves them.
5. Portable zip (ADR-0013) is kept in parallel — two channels, one publish output.

## Consequences
### What it provides
- Standard enterprise deployment (silent /qn, GPO), correct upgrade/uninstall/rollback.
- Zero prerequisites apart from the OS (self-contained); no "install .NET 10".
- Separate MSIs reflect the two-machine architecture.
### What it costs
- MSI ~150–250 MB (embedded runtime + GStreamer); maintenance of the WiX projects; synchronizing
  the harvest when the GStreamer whitelist changes (mitigated by wildcard harvest + check-runtime).
- Source-as-a-service inherits the Session-0 hardware limitation (ADR-0064); desktop-source
  = portable/console, not the MSI service.
### Invariants
- The MSI ALWAYS gives the service absolute paths (resolves CWD=System32, ADR-0064); the guard
  service_relative_datadir remains as insurance.
- Upgrade/uninstall does NOT overwrite the operator config and recordings.
- Self-contained publish: trimming is forbidden (gstreamer-sharp).
- Reflected in CLAUDE.md §Build/publish, TDD §deployment, ADR-0013 (self-contained amend),
  ADR-0064 (install part).
```
