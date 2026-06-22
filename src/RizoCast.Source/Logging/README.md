# Source logging — quick reference

Authoritative schema and policy live in [`docs/logging.md`](../../../docs/logging.md). This
file is a navigation pointer only; do not duplicate rules here.

## Folder map

| Type | Location | Purpose |
| --- | --- | --- |
| `RizoCastLoggerProvider` / `RizoCastLogger` / `TerminalSink` / `LogRecordWriter` | `RizoCast.Hosting.Logging` | One `ILoggerProvider` per process, shared between Source and Receiver. Emits JSON Lines to `data/logs/logs-*.log` and a short whitelisted subset to the terminal. Host-agnostic — terminal whitelist is supplied by the caller. |
| `LogRecord` | `RizoCast.Contracts.Media` | On-disk shape — never reshape this without also editing `docs/logging.md`. |
| `JsonLinesContext` | `RizoCast.Contracts.Json` | Compact (non-indented) source-gen serializer for `LogRecord`. |
| `IRtspSessionLogScope` | `RizoCast.MediaCore.Source.Rtsp` | Phase 1b stub — represents the RTSP session a record belongs to. |
| `RtspSessionLog` / `RtspSessionLogFactory` | This folder | Per-RTSP-session file writer (Source-only — Receiver has no RTSP server). |
| `LoggingCategories` | This folder | Source-side terminal-whitelist prefixes; passed to `RizoCastLoggerProvider` ctor. |
| `SourceConfigLogProjection.LogSafe(SourceConfig)` | This folder | **Secrets policy** — produces a redacted dictionary for emitting config diffs. RTSP basic-auth credentials become `"***"`. |

## Rule of thumb

If you are about to call `_logger.Log…(config)`, route it through
`config.LogSafe()` instead. Logger callers must never serialize raw `SourceConfig` into
`props` — there is exactly one redaction projection.
