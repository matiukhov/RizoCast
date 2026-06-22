# Solution Layout

> Tier 2 reference. Parent TDD §Component Deep Dive. Changes in lockstep with the actual project tree; drift is a bug.

## Directory tree

```text
RizoCast/
├── CLAUDE.md
├── technical-design-document.md
├── docs/                                # Tier 2/3/4 documentation
│   ├── adr/                             # Append-only architecture decision records
│   ├── phases/                          # Per-phase work logs
│   └── ux/                              # UI screens/flows
├── src/
│   ├── RizoCast.Contracts/              # Shared DTO, validators, error codes
│   ├── RizoCast.Hosting/                # Shared host infrastructure (JSON-Lines + terminal ILoggerProvider)
│   ├── Source.Host/                     # Thin host: bootstrap only
│   ├── RizoCast.Source/                 # Source domain library
│   ├── RizoCast.MediaCore.Source/       # gstreamer-sharp pipeline + RTSP server
│   ├── Receiver.Host/                   # Thin host: bootstrap only
│   ├── RizoCast.Receiver/               # Receiver domain library
│   └── RizoCast.MediaCore.Receiver/     # gstreamer-sharp consumer + cmafmux + managed MpdWriter (ADR-0025)
├── clients/
│   ├── SourceAdminClient/               # React 19 + Vite 7, local Source UI
│   └── WebClient/                       # React 19 + Vite 7, browser UI via Receiver
├── tests/
│   ├── RizoCast.Source.IntegrationTests/  # xUnit black-box tests (Source RTSP)
│   └── run-source-tests.ps1               # PowerShell wrapper (suite + targeted modes)
├── build/                               # publish-source.bat, publish-receiver.bat, run.bat templates
└── RizoCast.slnx
```

WebClient static assets are copied into `Receiver.Host/wwwroot/` after `vite build` (build step). SourceAdminClient goes into `Source.Host/wwwroot/admin/`. `wwwroot/recordings` and `wwwroot/dash` are created by the runtime.

**`tests/` rule.** Test projects may depend **only** on `RizoCast.Contracts` via ProjectReference. No references to `RizoCast.MediaCore.Source` / `RizoCast.Source` / the Receiver side — tests stay black-box against the production media plane, observable surface = HTTP API + RTSP wire + disk artifacts. This is a deliberate constraint from the `plans/keen-puzzling-hollerith.md` plan, ensuring that a regression in the code under test is not masked by shared state from direct managed-type calls.

## Namespace conventions

| Project | Root namespace |
| --- | --- |
| `RizoCast.Contracts` | `RizoCast.Contracts` (+ `.Source`, `.Receiver`, `.Runtime`, `.Errors`, `.Media`) |
| `RizoCast.Hosting` | `RizoCast.Hosting` (+ `.Logging`) |
| `Source.Host` | `RizoCast.Source.Host` |
| `RizoCast.Source` | `RizoCast.Source` (+ `.Config`, `.Capture`, `.Runtime`, `.Api`, `.Logging`) |
| `RizoCast.MediaCore.Source` | `RizoCast.MediaCore.Source` (+ `.Pipeline`, `.Rtsp`) |
| `Receiver.Host` | `RizoCast.Receiver.Host` |
| `RizoCast.Receiver` | `RizoCast.Receiver` (+ `.Config`, `.Runtime`, `.SourceProxy`, `.Api`, `.Logging`) |
| `RizoCast.MediaCore.Receiver` | `RizoCast.MediaCore.Receiver` (+ `.Ingest`, `.Recording`, `.Dash`) |

## Target framework and SDK

- `net10.0`, `Nullable=enable`, `ImplicitUsings=enable`, `LangVersion=latest`.
- Hosts: `Microsoft.NET.Sdk.Web`.
- Libraries: `Microsoft.NET.Sdk`.
- Clients: Node 20+, Vite 7, TypeScript strict.

## Project references

```text
RizoCast.Hosting → RizoCast.Contracts
RizoCast.Source → RizoCast.Hosting
RizoCast.Receiver → RizoCast.Hosting

Source.Host → RizoCast.Source → RizoCast.MediaCore.Source → RizoCast.Contracts
Source.Host → RizoCast.Contracts

Receiver.Host → RizoCast.Receiver → RizoCast.MediaCore.Receiver → RizoCast.Contracts
Receiver.Host → RizoCast.Contracts
```

Prohibitions:
- The Source stack does not reference the Receiver stack and vice versa.
- `RizoCast.MediaCore.*` do not reference ASP.NET Core types — only Contracts.
- Host projects do not reference MediaCore directly — only through the domain library.
- `RizoCast.Hosting` does not reference ASP.NET Core types and does not depend on either Source or Receiver — it is shared infrastructure (today: JSON-Lines logger), and both domain stacks must be able to construct it with their own terminal-whitelist without cross-domain dependencies.

## Endpoint mapping convention

Each domain library exports one `IEndpointRouteBuilder` extension:

- `RizoCast.Source.Api.SourceEndpointMapper.MapSourceApi(app)`
- `RizoCast.Receiver.Api.ReceiverEndpointMapper.MapReceiverApi(app)`

Host projects call only these methods. No endpoint logic in Host.

## Config and data layout

- Config: `--config <path>` (default `./source.config.json` or `./receiver.config.json`).
- Data dir: `--data-dir <path>` (default next to the executable). Used for backups, runtime artifacts, logs ring snapshots.
- Recordings/DASH live under `Receiver.Host/wwwroot/` (relative safe paths from config).

## See also

- TDD §Stack & Dependencies — runtime versions.
- [contracts.md](contracts.md) — the concrete DTOs in `RizoCast.Contracts`.
- [api.md](api.md) — which endpoints each Host maps.
