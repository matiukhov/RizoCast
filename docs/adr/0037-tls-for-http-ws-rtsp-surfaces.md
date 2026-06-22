# 0037. TLS for HTTP / WS / RTSP surfaces — operator-provisioned certs, decoupled from auth

- Date: 2026-06-03
- Status: Accepted (2026-06-03 — Phase 7 gate ratified by operator; HTTPS/WSS/RTSPS validated end-to-end)

## Context

Today all transport in RizoCast is **plaintext**. Source admin/API (`:5444`), Receiver WebClient/API (`:5080`), RTSP (`gst-rtsp-server` on Source) and Receiver-side ingest (`rtspsrc`) travel over `http://` / `ws://` / `rtsp://`. The fields `auth.mode = "disabled"` and `tls = null` exist, but they are **placeholders** — `SourceConfig.Tls` is declared as `required object?` accepting only `null`; `ReceiverConfig.Tls` is symmetric. CLAUDE.md §Architectural invariants records this as "Auth/TLS — placeholders only".

Phase trigger: with `bindAddress=0.0.0.0` ([ADR-0027](0027-rtsp-bindaddress-configurable.md)) the operator can already expose an RTSP mount on the LAN **without any encryption** — that is the first hole Phase 7 closes. The same logic extends to the admin/API/WebClient surfaces as soon as the host listens on something other than loopback. Phase 7 fills both `Tls` placeholders with a real `TlsConfig` and brings up HTTPS / WSS / RTSPS.

Technical findings from brainstorm/exploration (details — [docs/phases/phase-7-plan.md](../phases/phase-7-plan.md)):

- **WSS is almost free.** The existing WS hooks in the clients already derive `wss://` from `window.location.protocol`, so with an HTTPS listener the WebSocket upgrades automatically — there is no net-new browser-side code.
- **RTSPS has no direct `gst_rtsp_server_set_tls_certificate`.** The path goes through `GstRTSPAuth`: `gst_rtsp_auth_new()` → `gst_rtsp_auth_set_tls_certificate(auth, GTlsCertificate*)` → `gst_rtsp_server_set_auth(server, auth)`; the certificate itself is loaded via GIO `g_tls_certificate_new_from_pem(...)`. That is, `GstRTSPAuth` here is a **carrier of the TLS certificate**, not an auth mechanism (see Decision 3).
- **Kestrel HTTPS** — native endpoint configuration (`ListenOptions.UseHttps` with PFX or PEM cert/key); the endpoint set is finalized at `WebApplication.Build`.

This ADR is the anchor for all of Phase 7: it fixes the *model* (when TLS is enabled, how certs are provisioned, how TLS relates to auth, when the cert is loaded, how we fail on error). The `TlsConfig` DTO, P/Invoke and wiring are separate phase blocks, not this ADR.

### Alternatives considered

- **Dual HTTP+HTTPS listener (plaintext and TLS at the same time).** Rejected: backward-compat / dual-listen is forbidden (CLAUDE.md §"No backward-compatibility code"). The model is **one listener per config**: `Tls` set ⇒ HTTPS-only; `Tls = null` ⇒ HTTP as today. No "listen on both, redirect" — that is extra attack surface and a legacy branch.
- **ACME / Let's Encrypt auto-cert.** Rejected: **operator-provisioned** was chosen — it mirrors [ADR-0010](0010-no-config-validation-trust-operator.md) (trust the operator). RizoCast does **not** generate, rotate, or ship certs or a CA; the operator brings their own material and owns the trust store.
- **mTLS / client-cert authentication.** Rejected within Phase 7 scope: a client cert is **auth**, not transport encryption. The TLS layer is deliberately decoupled from auth (Decision 3); mTLS goes into a separate future ADR together with the rest of the auth model.
- **Bundled self-signed CA / ship-trust-anchor.** Rejected: the operator owns the trust store. Receiver-side trust for an operator-self-signed cert is configured by the operator (Consequences); we do not bake a trusted CA into the bundle.

## Decision

1. **One `TlsConfig?` block per host** fills the existing `Tls object?` placeholder (Source and Receiver symmetrically). `null` ⇒ HTTP / WS / RTSP plaintext (behaviour as today). Non-null ⇒ **HTTPS-only + WSS + RTSPS**. No dual-listen, no plaintext fallback: if `Tls` is set, the plaintext port is not opened at all.

2. **Certs operator-provisioned, two formats.** PFX (single-file `.pfx` + password) **or** PEM (separate cert and key files). The PFX password comes via a **secret-ref**, i.e. the **name of an env variable**, not a raw value in the config (the config is file-based JSON; a raw secret has no place there). There is no save-time validation ([ADR-0010](0010-no-config-validation-trust-operator.md)) — bad paths / password / a missing env var fail **loudly at boot**, not at save.

3. **TLS decoupled from auth.** Enabling TLS does **not** enable authentication — this mirrors the reasoning of [ADR-0027](0027-rtsp-bindaddress-configurable.md) for `bindAddress` (a network-exposure decision ≠ an auth decision). `auth.mode` stays `disabled`; RTSP basic-mode is still rejected. `GstRTSPAuth` on Source is used **exclusively as a carrier of the TLS certificate** with `G_TLS_AUTHENTICATION_NONE` (no client-cert challenge). Anonymous-over-TLS is an explicit, deliberate operator choice (an encrypted but unauthenticated channel). Client-cert / mTLS / basic-auth are a separate future ADR, not here.

4. **Boot-only cert load.** The cert is loaded once at host start; changing the cert = **host restart**. Rationale: the Kestrel endpoint set is finalized at `WebApplication.Build`, and the gst-rtsp-server auth-cert is built in `BindAndAttach`. Certificate hot-reload is not introduced (no runtime rebuild of the listener / RTSP server).

5. **Fail-fast, never silent plaintext.** A bad / expired / unreadable cert, a missing secret-ref env var, an incompatible key — a loud error at **boot** (Source and Receiver listeners) or `rtsps_handshake_failed` on Receiver ingest (`rtspsrc`). Falling back to plaintext on a TLS error is **forbidden** — it would contradict §Fail fast and would mean a silent security downgrade.

## Consequences

- **CLAUDE.md invariant flip — deferred to phase close.** The invariant "Auth/TLS — placeholders only" → "TLS operator-provisioned; auth still disabled" (TLS ≠ auth) changes **not now**, but at Phase 7 close — consistent with [docs/phases/phase-7.md](../phases/phase-7.md) §Gate criteria #6 and the ADR-0035 / ADR-0036 precedent (their CLAUDE.md flips were also done at close). This is **intentionally deferred**, not forgotten: at the time of `Status: Proposed` the invariant is still "placeholders only"; the flip happens together with the change `Status: Proposed → Accepted` at the gate.
- **RTSP TLS requires net-new P/Invoke.** The current `GstRtspServerInterop` has no TLS entry points — the `GstRTSPAuth` path (`gst_rtsp_auth_new`, `gst_rtsp_auth_set_tls_certificate`, `gst_rtsp_server_set_auth`) plus GIO `g_tls_certificate_new_from_pem` is needed. This is a separate implementation block.
- **Receiver-side trust.** For an operator-self-signed cert the Receiver side (`rtspsrc` on RTSPS ingest and `SourceApiProxyClient` on the HTTPS proxy to Source) must trust the operator's certificate — configured by the operator (trust store / cert pin); we do not ship a CA.
- **New error codes (arriving with the implementation):** `tls_cert_load_failed` (boot-time load/parse/password fail), `rtsps_handshake_failed` (Receiver ingest TLS handshake), `tls_trust_failed` (Receiver-side trust of the Source cert). Registered in [docs/error-catalog.md](../error-catalog.md) in the same PR as the code.
- **Likely bundle dependency.** The GIO TLS backend (`gioopenssl` / `giognutls` + `gio-2.0-0.dll`) may require whitelisting in `publish-source.ps1` / `publish-receiver.ps1`, otherwise `g_tls_certificate_new_from_pem` returns "no TLS support" in the curated bundle. Verified during the RTSPS-block implementation (whitelist mechanics — [ADR-0013](0013-portable-distribution-windows-x64.md) / [ADR-0034](0034-remove-post-publish-gst-inspect-self-check.md)). The certs themselves are **not** bundled (operator-provisioned).
- **Docs sync (in implementation PRs, not in this ADR).** `docs/contracts.md` (new `tls` block + `TlsConfig` shape for both hosts), `docs/api.md` (scheme notes: `https`/`wss`/`rtsps`), `docs/error-catalog.md` (the three codes above), `docs/runtime-states.md` (fail-fast on a bad cert at boot). The CLAUDE.md invariant flip — at close (see above).

## References

- [docs/phases/phase-7.md](../phases/phase-7.md) + [docs/phases/phase-7-plan.md](../phases/phase-7-plan.md) — phase log (what/why + gate) and detailed plan (how-to + research references on Kestrel HTTPS / `GstRTSPAuth` / GIO TLS).
- [docs/contracts.md](../contracts.md) — forthcoming `tls` section (`TlsConfig` shape, password secret-ref); link is valid, the section is added in block A2.
- [ADR-0027](0027-rtsp-bindaddress-configurable.md) — `bindAddress` configurable; the precedent "network-exposure decision decoupled from auth" that this TLS flip repeats.
- [ADR-0010](0010-no-config-validation-trust-operator.md) — trust the operator / no save-time validation; the basis for operator-provisioned certs and boot-time fail-fast instead of save-time validation.
- [ADR-0013](0013-portable-distribution-windows-x64.md), [ADR-0034](0034-remove-post-publish-gst-inspect-self-check.md) — bundle / copy-whitelist mechanics (relevant for GIO TLS-backend whitelisting).
- [ADR-0035](0035-source-confidentiality-face-blur.md), [ADR-0036](0036-source-audio-privacy-voice-anonymization.md) — the precedent `Status: Proposed → Accepted` at the phase gate + deferred CLAUDE.md invariant flip at close.
