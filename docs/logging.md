# Logging

> Tier 2 reference. Parent TDD §Stack & Dependencies. Applies equally to Source and Receiver, in both console and Windows Service mode.

## Concept

Three parallel destinations, each with its own responsibility:

| Destination | What goes there | Format |
| --- | --- | --- |
| **Terminal** (stdout console / SCM EventLog) | Only the important moments: lifecycle transitions, errors, startup/shutdown markers. Low noise, minimal detail. | Short single-line plain text. |
| **General file** `logs/logs-YYYY-MM-DD-HH-MM-SS.log` | Everything — all `ILogger` records of the process. | JSON Lines. |
| **Per-RTSP runtime file** `logs/rtsp/runtime-YYYY-MM-DD-HH-MM-SS.log` *(Phase 1b)* | Only events of a specific RTSP session (one file per client connection). | JSON Lines. |

No in-memory ring buffers, no `GET /api/runtime/logs` endpoint, no Logs UI tab. The operator opens the file in an IDE / notepad / `tail -f`. This is policy, not a setting — there is no `logging` block in `source.config.json`.

## File naming + rotation

- The general file is created on each process start. Its name contains the process's UTC timestamp with second precision: `logs/logs-2026-05-13-10-30-45.log`. An existing file with the same name (a collision on a subsecond restart — theoretically possible) is rewritten with a `-2`, `-3` suffix.
- The per-RTSP file is created on `accept` of a new RTSP client. The name is the UTC moment of accept: `logs/rtsp/runtime-2026-05-13-10-31-12.log`. Each connection is a separate file, regardless of mount point. It is closed on `disconnect`.
- **Rotation/retention** is not performed automatically. Old files accumulate; cleanup is the operator's concern (cron / scheduled task / manual deletion). The publish bundle (Phase 3) includes a `cleanup-logs.bat` template, but this is not a runtime feature.
- The `logs/` and `logs/rtsp/` directories are created by the process at start if absent.

## File record schema (JSON Lines)

```json
{
  "ts": "2026-05-13T10:30:45.123Z",
  "level": "Information",
  "category": "RizoCast.Source.Runtime.SourceRuntimeState",
  "eventId": 1042,
  "message": "Runtime state transitioned to running",
  "props": {
    "from": "starting",
    "to": "running",
    "pipelineStep": "rtsp-output"
  },
  "traceId": "0HMVS9QO0R8U3:00000001",
  "errorCode": null,
  "exception": null
}
```

| Field | Type | Required | Description |
| --- | --- | --- | --- |
| `ts` | ISO 8601 UTC, ms precision | yes | Server clock. |
| `level` | enum | yes | `Trace \| Debug \| Information \| Warning \| Error \| Critical`. |
| `category` | string | yes | `ILogger<T>` type name. |
| `eventId` | int | yes | Stable id within the category. 0 = unspecified. |
| `message` | string | yes | No secrets, no stack traces. |
| `props` | object | yes | Structured fields. |
| `traceId` | string \| null | with HTTP context | ASP.NET Core `Activity.TraceId`. |
| `errorCode` | string \| null | yes | `code` from [error-catalog.md](error-catalog.md), if applicable. |
| `exception` | object \| null | yes | `{ "type", "message", "stack" }`. |

The minimum logged level in files is `Trace` (everything is written). Filtering is done by searching the file (`grep`, IDE search) or in downstream tools.

## Terminal output

What goes to the terminal:

- Startup banner: `RizoCast Source 0.1.0 starting · pid=1234 · config=./source.config.json`.
- Lifecycle transitions: `[10:30:45 INF] Runtime: idle → starting`.
- Errors with an error code: `[10:30:50 ERR] encoder_unavailable: nvav1enc not in codec map`.
- Hardware detection start/finish: `[10:00:00 INF] Hardware detection started (mode=full)`, `[10:00:08 INF] Hardware detection done (8s, 2 video / 1 audio devices, 4 encoders available)`.
- Config writes: `[10:15:00 INF] Config saved (revision 3)`.
- Shutdown banner: `RizoCast Source stopping · uptime=00:45:12`.

What does **not** go there:
- API request/response details — file only.
- Per-element hardware probe steps — file only.
- RTP/media flow events — file only.
- Exception stack traces — file only (the terminal gets a single-line summary with the error code and `traceId`).

Terminal format: `[HH:MM:SS LVL] message` where LVL ∈ `{INF, WRN, ERR, CRT}`. No ANSI color by default (can be added in Phase 3 via a flag).

## Per-RTSP file (Phase 1b+)

Created on `OnClientConnected` in `gst-rtsp-server-sharp`. The record adds a `rtspSessionId` property (taken from the server SDK), which is also stamped onto all pipeline events belonging to that session. Records in this file are a **subset** of what goes into the general file: the same record is written to both if the category belongs to the RTSP stack (`RizoCast.MediaCore.Source.Rtsp.*` or lower). The file is read-only from the moment the client disconnects.

In Phase 1a this directory and these files do not exist (the RTSP server appears in Phase 1b).

## What is NOT logged (policy, not a setting)

- **Secrets:** tokens, passwords, raw RTSP credentials — never, neither to file nor to terminal. A field in props → `"***"` or omitted.
- **Full config bodies** — only the diff (changed paths) on write.
- **Raw RTP buffers / media payload** — never. Only counts/sizes.
- **Personal/network identifiers** (MAC, public IP) — never.

## Correlation

- HTTP requests automatically get a `traceId` via ASP.NET Core `Activity`.
- Pipeline events are not tied to an HTTP request, `traceId = null`, but have an `rtspSessionId` if in an RTSP context.
- Cross-component: error responses return the `traceId` to the client; the operator greps for it in the general file.

## Implementation notes

- A custom `ILoggerProvider` (`RizoCast.Hosting.Logging.RizoCastLoggerProvider` in the `RizoCast.Hosting` project) writes JSON Lines to the general file + (if the category is RTSP-related) to the active per-session file (Source only — the Receiver has no RTSP server, see `RizoCast.Source.Logging.RtspSessionLog`) + (if the level/category falls in the terminal whitelist) a formatted line to `Console.Out`.
- The provider is host-agnostic: the terminal whitelist (a list of category prefixes) is passed as a constructor argument. Source and Receiver register the provider in their `*ServicesExtensions.AddRizoCast*` with their own `LoggingCategories.AllPrefixes` (see `RizoCast.Source.Logging.LoggingCategories` and `RizoCast.Receiver.Logging.LoggingCategories`). One shared code, different whitelists.
- One writer per file; serialization via a manual `Utf8JsonWriter` in `RizoCast.Hosting.Logging.LogRecordWriter` (source-gen does not fit — `LogRecord.Props` holds polymorphic values from the Microsoft diagnostic API).
- Buffering: a line-buffered FileStream via `StreamWriter` with `AutoFlush=true` + `FileOptions.WriteThrough` + per-write `Flush(flushToDisk: true)` + a 30 s timer backstop (important for diagnosis: if the process crashed — the last records are on disk).
- `IExternalScopeProvider` is not used in Phase 1; the provider implements the interface for future extensibility.
- The `eventId` constants are `public static readonly EventId` in `Events.cs` next to the category classes.

## See also

- [contracts.md](contracts.md) — `source.config.json` (there is **no** logging block in it).
- [error-catalog.md](error-catalog.md) — the `errorCode` values.
- [api.md](api.md) — the `/api/runtime/logs` endpoint **does not exist**.
