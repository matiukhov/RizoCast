# 0071. RTSP basic-auth on the Source's published mounts — one per-server credential pair, plaintext config storage

- Date: 2026-06-23
- Status: Accepted (gate pending — operator host-smoke verified third-party RTSP client over basic auth)

## Context

[ADR-0037](0037-tls-for-http-ws-rtsp-surfaces.md) brought TLS to the RTSP surface but deliberately decoupled it from authentication: `GstRTSPAuth` on Source was used **exclusively as a carrier of the TLS certificate** with `G_TLS_AUTHENTICATION_NONE`, an anonymous default token granted every client access, and RTSP **basic-mode was still rejected** (`auth.mode` stays `disabled`; a `credentials.mode = "basic"` was a no-op preflight failure). The published mounts (`/devices/<name>`, [ADR-0044](0044-multi-mount-rtsp-virtual-devices.md)) were therefore reachable by anyone who could reach the listener — encrypted (over RTSPS) but unauthenticated.

The contract surface for basic auth was **already present** and unused on Source: `RtspCredentials { Mode, Username, Password }` with the closed enum `CredentialsMode { anonymous, basic }` on `SourceRtspConfig.Credentials`, mirrored in the TypeScript contracts and the SourceAdminClient settings form. What was missing was the **enforcement** on Source and the **forwarding** on Receiver. **The Receiver does NOT store credentials of its own:** consistent with [ADR-0044](0044-multi-mount-rtsp-virtual-devices.md) live mount resolution and the [ADR-0055](0055-unified-secure-mode-receiver-toggle-and-sourcelink-redesign.md) `SourceLinkConfig` (host/port, no stored mount), the Receiver resolves the RTSP credentials **live from Source** at connect — `SourceLinkConfig.Credentials` is **removed** (it was the wrong design: a single credential pair owned by Source must not be duplicated/persisted on the Receiver, and the WebClient has no credential UI fields by design). This ADR fills both — `credentials.mode = "basic"` now actually challenges clients — and is orthogonal to TLS: basic auth works over plaintext RTSP and over RTSPS alike (it does **not** supersede ADR-0037).

### Alternatives considered

- **Per-mount / per-device credential pairs.** Rejected per operator decision: one credential pair secures the whole Source server. `GstRTSPAuth` carries a single basic token, not a token-per-factory. The single-operator scenario does not need different passwords per virtual device, and a per-device matrix multiplies the config/UI surface for no gain. A future phase with per-tenant mounts would need a new ADR.
- **Hashed / external-secret password storage.** Rejected: the password is stored **plaintext** in `source.config.json`, parity with `TlsConfig.Password` and the IP-camera password — consistent with [ADR-0010](0010-no-config-validation-trust-operator.md) (trust the operator; the config file is the operator's own secret store). Redaction happens only in logs (`SourceConfigLogProjection.RedactCredentials`), never on disk.
- **Digest auth / client-cert (mTLS).** Out of scope (as in ADR-0037): a separate future ADR. Basic over (optionally) TLS is the chosen mechanism; `auth.mode` (the HTTP/admin auth knob) remains `disabled`.

## Decision

1. **One per-server `GstRTSPAuth`, three operator decisions.** (a) **One credential pair for the whole Source** — a single `GstRTSPAuth` on the server, not per-mount/per-device. (b) **Plaintext password** in `source.config.json` (parity with `TlsConfig.Password` / IP-camera password, [ADR-0010](0010-no-config-validation-trust-operator.md)); redaction only in logs. (c) **Third-party RTSP clients supported** — a stock client connecting to `rtsp://user:pass@host:port/devices/<name>` (e.g. VLC) authenticates; verified by manual host-smoke.

2. **Source auth matrix (`RtspServerHost.BindAndAttach`).** A single `GstRTSPAuth` is built when `Tls != null` **OR** `credentials.mode == basic`:
   - **none** (`Tls == null` && `anonymous`) → **no auth object**; plaintext anonymous, unchanged from pre-Phase-7.
   - **TLS-only** (`Tls != null` && `anonymous`) → cert + **anonymous default token** (anonymous-over-TLS, [ADR-0037](0037-tls-for-http-ws-rtsp-surfaces.md)).
   - **basic** (`credentials.mode == basic`) → `gst_rtsp_auth_make_basic` + `gst_rtsp_auth_add_basic` with a token carrying role `rizocast-user`, and **NO default token** → an unauthenticated client gets RTSP **401**.
   - **basic + TLS** → cert + basic, **no anonymous default token** (encrypted **and** authenticated).
   `ApplyFactoryTransportAndPermissions` grants the **active role** (`rizocast-user` for basic, else `anonymous`) `access` + `construct` on every device factory; with no auth object there are no per-factory permissions.

3. **Fail-fast on missing credentials.** `credentials.mode = "basic"` with an empty username or password throws at bind with the new error code `auth_credentials_missing`. The mapping follows the existing pattern — a string-prefixed `InvalidOperationException` riding `ExecuteAsync`'s catch → `StopApplication` (the same path as `tls_cert_load_failed` / `rtsp_server_start_failed`). No save-time validation ([ADR-0010](0010-no-config-validation-trust-operator.md)) — the failure is at boot/attach, not at the config write.

4. **Old rejection deleted.** The `auth_not_supported` error, the `AuthNotSupportedException`, and the `EnsureAuthSupported` preflight (which used to reject `mode == basic` outright) are **removed** — basic is now a supported mode, and a leftover rejection would be a dead, contradictory branch (greenfield, no compatibility shim).

5. **Receiver resolves credentials LIVE from Source, server-side, and forwards via element properties (`RtspIngestPipeline.ConfigureRtspsrc`).** The Receiver orchestrator fetches Source `GET /api/config` at connect — the same control-plane round trip that already resolves the mount from `GET /api/devices` ([ADR-0044](0044-multi-mount-rtsp-virtual-devices.md)) — and reads `rtsp.credentials` from it. When the resolved `mode == basic`, the orchestrator sets `rtspsrc` `user-id` / `user-pw` as **element properties** — credentials are **never embedded in the URL** (so they never reach the logs). Anonymous is unchanged. The credentials are **never persisted on the Receiver** (`SourceLinkConfig.Credentials` is removed) and **never returned through a browser-facing proxy** — the device-list proxy that WebClient consumes stays credential-free, so the pair never leaves the Receiver process toward a browser.

6. **Orthogonal to TLS/RTSPS.** TLS was **not** changed by this ADR; basic auth functions over plaintext RTSP and over RTSPS. HTTP `auth.mode` remains `disabled`. Out of scope: client-cert, digest, per-mount/per-device pairs.

## Consequences

- **CLAUDE.md invariant update.** The "TLS operator-provisioned + auth still disabled" bullet (§Архитектурные инварианты) gains: RTSP basic-auth is now available (per-server, one pair, this ADR) over plaintext or RTSPS; the "basic still rejected / `EnsureAuthSupported`" phrasing is removed. HTTP `auth.mode` stays `disabled`; TLS ≠ auth still holds (basic-auth and TLS are independent toggles).
- **New error code `auth_credentials_missing`** (boot/attach when `mode == basic` with an empty username/password). Registered in [docs/error-catalog.md](../error-catalog.md). **Removed:** `auth_not_supported` (basic is now supported).
- **Contract change on the Receiver only.** Source `RtspCredentials` / `CredentialsMode` and the SourceAdminClient UI fields were already present (Source `SourceRtspConfig.Credentials`, TS mirror); the Source workstream only wired enforcement. On the Receiver, `SourceLinkConfig.Credentials` is **removed** — the Receiver no longer stores credentials and resolves them live from Source `GET /api/config` (greenfield, no compatibility shim; [ADR-0005](0005-no-backward-compatibility-during-greenfield.md)). WebClient has no credential UI fields by design. `docs/contracts.md` / `docs/api.md` prose that called basic "unsupported" / "Phase 1b" is corrected to "functional".
- **Redaction + no browser leak.** The password is plaintext on disk (Source `source.config.json`) but redacted in logs — Source via `SourceConfigLogProjection.RedactCredentials` (already redacting), Receiver via the `user-id`/`user-pw` element-property path (never logged, never in the URL). The Receiver holds the resolved credentials only transiently in-process and never echoes them through the browser-facing device-list proxy.
- **TDD/docs sync (same PR).** `technical-design-document.md` (RTSP/security section — basic-auth + the matrix, proportionately), `docs/api.md` + `docs/contracts.md` (basic functional), `docs/adr/README.md` index. `auth.mode` remains the HTTP/admin placeholder.

## References

- [ADR-0037](0037-tls-for-http-ws-rtsp-surfaces.md) — TLS surfaces; **orthogonal, NOT superseded** — this ADR adds an auth mechanism that ADR-0037 explicitly deferred ("basic-auth a separate future ADR"); the {none, TLS, basic, basic+TLS} matrix extends ADR-0037's anonymous-over-TLS carrier model.
- [ADR-0010](0010-no-config-validation-trust-operator.md) — trust the operator: plaintext password storage + boot-time fail-fast (`auth_credentials_missing`) instead of save-time validation.
- [ADR-0044](0044-multi-mount-rtsp-virtual-devices.md) — the per-device `/devices/<name>` mounts that the per-server auth protects + live mount resolution at `runtime/start`; the credentials are resolved on the **same** control-plane round trip (here via `GET /api/config`).
- [ADR-0055](0055-unified-secure-mode-receiver-toggle-and-sourcelink-redesign.md) — `SourceLinkConfig` (host/apiPort/rtspPort, no stored mount); this ADR **removes** the `Credentials` field from `SourceLinkConfig` — the Receiver resolves RTSP credentials live from Source `GET /api/config`, never persisting them.
- [docs/error-catalog.md](../error-catalog.md) — `auth_credentials_missing` registered; `auth_not_supported` removed.
