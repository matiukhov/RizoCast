# 0027. RTSP `bindAddress` configurable per `RtspConfig` field

- Date: 2026-05-20
- Status: Accepted
- Related: [ADR-0010](0010-no-config-validation-trust-operator.md) (no save-time validation — operator owns the value), [ADR-0011](0011-shared-source-capture-refcount.md) (loopback-only assumption documented), [ADR-0019](0019-config-change-orchestrator-and-tcp-only.md) (TCP-only RTSP transport — unchanged), CLAUDE.md §"Auth/TLS — placeholders only" (TLS still unimplemented).

## Context

Until this ADR, `RtspServerHost.BindAndAttach` hardcoded `gst_rtsp_server_set_address(server, "127.0.0.1")`. The original Phase 1 rationale (documented in the call site as "OQ5: bind loopback explicitly. Default would listen on every interface.") was correct for the Phase 1b gate scenario — VLC validation against `rtsp://127.0.0.1:8554/live` from the SAME machine running `Source.Host.exe`.

The 2026-05-20 operator test scenario broke that assumption: VLC running on a separate test client trying to reach `rtsp://31.42.53.109:554/live` (the test machine's public IP). Logs (`data/logs/logs-2026-05-20-10-28-21.log` line 16) confirmed:

```
rtsp-server-bound · url=rtsp://127.0.0.1:554/live · factoryMounted=True
```

— TCP SYN to `31.42.53.109:554` is dropped at the OS before reaching RizoCast because no socket is listening on that address; zero `client-connected` events in the log.

`SourceConfig.RtspConfig` had `Port` configurable (operator had already changed default 8554 → 554) but no `BindAddress` field. There is no fundamental architectural reason for the address to be hardcoded — it's a single string passed to `gst_rtsp_server_set_address` once at attach time. The constraint was a Phase 1 convenience that outlived its scope.

### Alternatives considered

1. **Hardcode `"0.0.0.0"` instead of `"127.0.0.1"`.** Rejected: silently exposes anonymous unencrypted RTSP to the network for every operator on every install. Operators upgrading without notice would suddenly accept LAN/WAN traffic.

2. **Reuse `ListenerConfig.BindAddress`.** Rejected: that field is the HTTP/WS admin surface. Conflating admin and media plane is wrong — operators may want admin loopback-only while RTSP is external (or vice versa for diagnostic flows).

3. **Bind-address derived from an env var or CLI flag.** Rejected: config is the canonical operator-facing surface. Other RTSP settings (port, mount, credentials) live in config; bind address belongs there too. CLI/env adds a second source of truth that drifts.

4. **Wait for an auth/TLS story before allowing public bind.** Rejected: that's effectively saying RizoCast cannot be tested with external clients until auth/TLS is built — blocking operator validation indefinitely. Auth/TLS landing later is a separate ADR; the bind-address decision should not be coupled. Operators binding to `"0.0.0.0"` explicitly own the security posture, documented in the field's XML-doc + this ADR.

## Decision

Add `BindAddress` to `RtspConfig` (`RizoCast.Contracts/Source/SourceConfig.cs`) as a **non-required** nullable `string?` field. Default for fresh configs (via `SourceConfigDefaults.FirstRun`): `"127.0.0.1"` (preserves prior behaviour). Consumer (`RtspServerHost.BindAndAttach`): treats null/empty as `"127.0.0.1"` so configs written before this field existed deserialize cleanly without manual migration.

```csharp
public sealed record RtspConfig
{
    public string? BindAddress { get; init; }      // null → "127.0.0.1"
    public required int Port { get; init; }
    public required string MountPoint { get; init; }
    public required RtspCredentials Credentials { get; init; }
}
```

```csharp
// RtspServerHost.BindAndAttach
var bindAddress = string.IsNullOrWhiteSpace(cfg.Rtsp.BindAddress) ? "127.0.0.1" : cfg.Rtsp.BindAddress;
GstRtspServerInterop.RtspServerSetAddress(_server.Raw, bindAddress);
```

### Operator workflow

| Goal | `bindAddress` value |
| --- | --- |
| Default (Receiver same-host + local VLC) | omit field OR `"127.0.0.1"` |
| External clients on LAN/WAN (operator-explicit) | `"0.0.0.0"` |
| Constrain to specific NIC (multi-homed host) | the NIC's IP, e.g. `"192.168.1.50"` |

Operators flip the field via `PUT /api/config` (Settings UI does not yet expose it — explicit JSON edit for now, follow-up UI wave can add a control once the operator-facing copy is written). The existing `RtspServerHost.OnConfigChanged` orchestrator (ADR-0019) handles the server recycle on ConfigChanged automatically — no restart needed.

### Not validated, not save-time-rejected

Per ADR-0010, `BindAddress` is NOT validated at save time. Bad values (e.g. `"999.999.999.999"`, `"::1"` if IPv6 not supported by the native server build, an IP not assigned to any local NIC) fail at runtime — `gst_rtsp_server_attach` returns 0 and `BindAndAttach` throws `InvalidOperationException`, which the host log captures and the runtime state machine surfaces. Operator fixes config and ConfigChanged retries.

### Security posture unchanged

The field controls only WHICH SOCKET the server listens on. It does NOT change:

- Auth: `auth.mode = "disabled"` remains the only supported mode (basic-mode preflight still throws `auth_not_supported`). When `BindAddress=0.0.0.0` the server accepts anonymous RTSP connections from the network. The operator must own that choice.
- TLS: still unimplemented. RTSP traffic is plaintext regardless of bind address.
- CLAUDE.md §"Auth/TLS — placeholders only" invariant is **unchanged** — this ADR does not enable production use over untrusted networks. It enables LAN testing + intentional same-trust-zone deployments.

## Consequences

- **Backwards-compatible deserialization.** Existing operator `source.config.json` files without `bindAddress` continue to load; consumer falls back to `"127.0.0.1"`. Not a back-compat shim under CLAUDE.md — optional-field-with-default is the standard contract evolution pattern.
- **`SourceConfigDefaults.FirstRun()` updated** to include `BindAddress = "127.0.0.1"` so fresh installs persist the explicit default rather than leaving the field absent.
- **`docs/contracts.md` §RtspConfig updated** with the new field + operator-facing matrix above.
- **CLAUDE.md invariants unchanged.** The "Auth/TLS — placeholders only" bullet still applies; operators binding to `"0.0.0.0"` accept the documented exposure.
- **No new error codes.** Bind failures continue to surface as `rtsp_server_start_failed` (existing). Log line at attach time now includes the resolved bind address so operator can correlate against config.
- **Future work (NOT in this ADR):** Settings UI control for `bindAddress`; warning log on attach when `BindAddress != "127.0.0.1"` AND `auth.mode = "disabled"` (cross-field operator nudge — does not gate the bind).

## Implementation summary

- `src/RizoCast.Contracts/Source/SourceConfig.cs` — added `RtspConfig.BindAddress` (nullable, non-required) with full XML-doc.
- `src/RizoCast.Source/Config/SourceConfigDefaults.cs` — `FirstRun` now sets `BindAddress = "127.0.0.1"`.
- `src/RizoCast.MediaCore.Source/Rtsp/RtspServerHost.cs` — `BindAndAttach` reads `cfg.Rtsp.BindAddress` with null/empty → `"127.0.0.1"` fallback; bound URL log line and attach-failure exception message now include the resolved address.
- `docs/contracts.md` §RtspConfig — new field documented.
- `docs/adr/README.md` — index entry.
