# 0054. HTTPS toggle in the admin UI + app-generated self-signed cert (amends 0037 cert-source decision)

- Date: 2026-06-03
- Status: Accepted (2026-06-03 — Phase 7 gate ratified by operator; admin HTTPS toggle validated end-to-end)

## Context

Phase 7 ([ADR-0037](0037-tls-for-http-ws-rtsp-surfaces.md)) brings up HTTPS / WSS / RTSPS over the existing `Tls` placeholders. The ADR-0037 model is **operator-provisioned**: the operator brings their own cert (PFX or PEM), manually writes the `tls` block into the file-based JSON config, and supplies the PFX password via a **secret-ref** (the name of an env variable). ADR-0037 *deliberately* rejected self-signed generation (§Alternatives considered — "ACME / Let's Encrypt", "Bundled self-signed CA") and fixed that "RizoCast does **not** generate, rotate, or ship certs".

The trigger for this ADR is operator feedback 2026-06-03: that UX is deemed unacceptable. HTTPS should be enabled by a **toggle in the SourceAdminClient Settings page** — the operator flips a switch, hits save, and the program does everything else itself (cert + config + listener). Manually editing the `tls` block + laying out the cert file + setting an env variable with the password is too manual for the basic scenario.

Confirmed operator decisions:

- **(1) cert source on toggle-on = app-generated self-signed.** No manual file, no env-var — the program generates the certificate itself.
- **(2) applying the change — via a "restart required" prompt.** TLS remains **boot-only** (Decision 4 of ADR-0037: the cert is loaded once at startup, the Kestrel endpoint set is finalized at `WebApplication.Build`), so save raises a "restart Source to apply" banner rather than rebuilding the listener on the fly.

This ADR **amends specifically the cert-source decision of ADR-0037** (operator-provisioned-only → app-may-generate-self-signed). Everything else in ADR-0037 — single HTTPS listener (Decision 1), fail-fast / never silent plaintext (Decision 5), TLS decoupled from auth (Decision 3, `GstRTSPAuth` as the cert carrier with `G_TLS_AUTHENTICATION_NONE`), boot-only load (Decision 4), RTSPS via `GstRTSPAuth` — **remains in force unchanged**.

### Alternatives considered

- **Save-time auto-generation inside `PUT /api/config`.** Rejected: this would turn the config write into a transforming side-effect on the document, which violates [ADR-0010](0010-no-config-validation-trust-operator.md) — "config writes — full-document, atomic, no transformation" (CLAUDE.md §Architectural invariants "Config writes — full-document"). Instead, generation is a **separate explicit endpoint** (`POST /api/tls/provision`) that the UI calls **before** the full-document save; the save itself remains a pure document overwrite.
- **ACME / Let's Encrypt.** Rejected again (as in ADR-0037): the operator runs a local / LAN deployment, often offline; a publicly trusted cert is unreachable without external reachability. Self-signed is the correct default precisely for a toggle.
- **Keep only manual operator-provisioned (as ADR-0037).** Rejected per operator feedback — too manual for the basic "turned HTTPS on" scenario. Operator-provisioned remains as an advanced mode (Decision 5), but stops being the only path.
- **Auto-restart the host on save.** Rejected (for now): fragile between console and Windows-Service contexts, and it drops live RTSP / preview clients at the moment of restart. Chose the **"restart required" prompt** — the operator controls the moment of restart.

## Decision

1. **HTTPS toggle in SourceAdminClient Settings.** On ⇒ TLS active; Off ⇒ plaintext (`tls: null`, behavior as today). Two cert modes: **auto** (default — the program generates a self-signed cert) and **advanced / operator-provided** (the operator sets cert path / kind / password-ref, as in [ADR-0037](0037-tls-for-http-ws-rtsp-surfaces.md) Decision 2).

2. **App-generated self-signed cert (auto mode).** A dedicated endpoint `POST /api/tls/provision` generates a **password-less PEM** self-signed cert (RSA-2048, EKU `serverAuth`, SAN = `localhost` + loopback IP + configured `listener.bindAddress`) under `data/certs/` and returns the resulting `TlsConfig` block (`certKind: "pem"`, paths to cert/key, `password: null`). The UI merges this block into the full-document config and saves via `PUT /api/config`. Password-less PEM ⇒ the `password` field remains `null`. (PEM relies on the W7.2 Kestrel-PEM fix — round-trip through PKCS#12 for Schannel.)

3. **ADR-0010 preserved.** Generation is an **explicit, operator-triggered action** (toggle → `provision` call), **not** a transformation inside the config write. `PUT /api/config` remains full-document / atomic; the cert files are a side-effect of `provision`, not of save. This keeps the [ADR-0010](0010-no-config-validation-trust-operator.md) invariant untouched.

4. **Boot-only / restart-required.** Per [ADR-0037](0037-tls-for-http-ws-rtsp-surfaces.md) Decision 4 the cert is read once at host startup; after save the UI shows a "restart Source to apply" banner. No auto-restart, no hot-reload (in this phase).

5. **Operator-provided cert is still supported** (advanced mode): the UI exposes cert-kind / path / password-ref fields; there is no `provision` call — the operator lays out the file + sets the env-var exactly as in [ADR-0037](0037-tls-for-http-ws-rtsp-surfaces.md) Decision 2. Self-signed is a convenience default, not the only path.

## Consequences

- **ADR-0037 cert-source amended.** The ADR-0037 thesis "certs operator-provisioned; RizoCast does not generate" is **partially reversed**: the program now **MAY** generate a self-signed cert for the toggle. This is a deliberate reversal of a specific rejected ADR-0037 alternative (self-signed generation) — the cross-reference is mandatory. The body of ADR-0037 is **not edited** (append-only), only a cross-reference; both ADRs flip `Proposed → Accepted` together at the Phase 7 gate.
- **New API surface.** `POST /api/tls/provision` (documented in [docs/api.md](../api.md) / [docs/contracts.md](../contracts.md) in block E5). A new cert-gen service in `RizoCast.Source`. A new TLS section in SourceAdminClient Settings.
- **Self-signed certs are not publicly trusted** ⇒ the browser shows a proceedable warning until the operator adds the cert to the trust store. This is **expected** behavior, the gate accepts it. RTSPS clients (VLC / Receiver) accept the cert via the existing trust baseline ([ADR-0037](0037-tls-for-http-ws-rtsp-surfaces.md) Consequences §Receiver-side trust).
- **CLAUDE.md invariant note** (Auth/TLS posture) is updated **at phase close**, together with the ADR-0037 invariant flip — consistent with [docs/phases/phase-7.md](../phases/phase-7.md) §Gate criteria and the ADR-0035 / ADR-0036 precedent (deferred CLAUDE.md flip at close).
- **Cert lifetime.** The generated cert has a finite validity (e.g., 2 years); regeneration = toggle off → on again, or a future "regenerate" action (out of scope for the first cut — noted as a follow-up).

## References

- [ADR-0037](0037-tls-for-http-ws-rtsp-surfaces.md) — the base that this ADR amends (cert-source decision: operator-provisioned-only → app-may-generate-self-signed); single HTTPS listener / fail-fast / TLS≠auth / boot-only / RTSPS via `GstRTSPAuth` remain in force.
- [ADR-0010](0010-no-config-validation-trust-operator.md) — full-document / atomic config write preserved; generation moved into a separate `provision` endpoint, not into save.
- [docs/phases/phase-7.md](../phases/phase-7.md) + [docs/phases/phase-7-plan.md](../phases/phase-7-plan.md) — phase log (scope / gate) and detailed plan (how-to + research references); W7.5 anchor.
- [docs/contracts.md](../contracts.md) + [docs/api.md](../api.md) — forthcoming `tls` block (`TlsConfig` shape, auto vs advanced cert-mode) and `POST /api/tls/provision` (documented in block E5).
