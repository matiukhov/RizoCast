# 0055. Unified secure-mode — Receiver HTTPS/WSS toggle (mirrors 0054) + `SourceLinkConfig` host/port redesign

- Date: 2026-06-03
- Status: Accepted (2026-06-03 — Phase 7 gate ratified by operator; unified secure-mode validated end-to-end)

## Context

W7.5 ([ADR-0054](0054-https-toggle-admin-app-generated-self-signed-cert.md)) gave **Source** an HTTPS toggle in SourceAdminClient Settings: the operator flips a switch, the program generates a self-signed cert itself (`POST /api/tls/provision`) and brings Kestrel up over TLS. Source became secure in one click.

The trigger for this ADR is operator feedback 2026-06-03 after Source was switched to TLS: **two mismatches** remained.

- **The Receiver UI is still on HTTP** — the Receiver has no analogous toggle. The WebClient is served over `http://`/`ws://`, even though Source is already on `https://`.
- **Connecting Receiver → TLS-Source required manually editing the URL.** The current `SourceLinkConfig` stores **full URLs** — `apiBaseUrl` (`http://127.0.0.1:5444`) and `rtspUrl` (`rtsp://127.0.0.1:8554/live`). After switching Source to TLS the operator had to manually rewrite `http` → `https` and `rtsp` → `rtsps` in `receiver.config.json`; until then the Receiver failed with `source_unreachable` (a plaintext client knocking on a TLS listener). Manually entering the scheme is error-prone, and this is **exactly the failure the operator caught**.

The operator's request is to "unify everything to one denominator": one toggle per host that secures both its own listener and the upstream link, with no manual scheme entry.

### Alternatives considered

- **Separate flags** (Receiver-listener TLS independent of a separate "Source-is-TLS" flag). More flexible — allows a mixed posture (Receiver UI plaintext but Source-link TLS, or vice versa). Rejected per operator feedback: this is **not** the "one toggle" the operator asked for; the flexibility is not needed for a single-operator scenario with both processes on the same machine. What the coupling costs is documented in Decision 3.
- **Keep full-URL `SourceLinkConfig`** (the operator manually enters the `https`/`rtsps` scheme). Rejected: error-prone, requires knowing that with TLS it is specifically the scheme that changes — that is the caught failure (`source_unreachable` until repointed). A structural host/port + derived scheme eliminates the entire error class.
- **Auto-detect the Source scheme** (probe `http`, fall back to `https` on failure). Rejected: ambiguous and racy, and contradicts fail-fast — a probe with silent fallback **hides** a misconfig instead of failing loudly (CLAUDE.md §Fail fast; [ADR-0037](0037-tls-for-http-ws-rtsp-surfaces.md) Decision 5). An explicit toggle is more transparent.

## Decision

1. **Unified secure-mode toggle per host.** The **Receiver** gets the same `Enable HTTPS/WSS/RTSPS` toggle as Source (W7.5 / [ADR-0054](0054-https-toggle-admin-app-generated-self-signed-cert.md)). On (`ReceiverConfig.Tls != null`) ⇒ the Receiver serves its own UI over **https/wss** (Kestrel `:5080`, app-generated self-signed cert by default or operator-provided — the same two cert modes as Source). The **same** `Tls != null` flag SIMULTANEOUSLY sets how the Receiver talks to Source: on — **https/rtsps**, off — **http/rtsp**. One switch = "secure everything on this host + its upstream". Source has its own independent toggle; the Receiver's secure-mode assumes Source is also on TLS (see the coupling note, Decision 3).

2. **`SourceLinkConfig` redesign — host/port, not full URLs.** `apiBaseUrl` (`http://127.0.0.1:5444`) and `rtspUrl` (`rtsp://127.0.0.1:8554/live`) are replaced by structural fields: `host` (required, e.g. `127.0.0.1`), `apiPort` (default `5444`), `rtspPort` (default `8554`), `mountPoint` (default `/live`). The Receiver **builds** the effective URLs at runtime: `{http|https}://{host}:{apiPort}` (proxy) and `{rtsp|rtsps}://{host}:{rtspPort}{mountPoint}` (ingest) — the scheme is chosen by the secure-mode flag (Decision 1). For the typical case the operator sets only `host`; ports/mount are editable (advanced) with sensible defaults. **No hand-typed scheme.**

3. **Coupling trade-off (explicit).** Binding the Receiver-listener TLS and the scheme of its Source-link to a single flag means the Receiver **cannot** be (UI-plaintext with Source-TLS) or vice versa. This is a deliberate "one denominator" simplification for a single operator running both processes. If the Receiver's secure-mode is on but Source is actually plaintext (or vice versa), the connection fails **loudly** with `source_unreachable` — never a silent downgrade (consistent with [ADR-0037](0037-tls-for-http-ws-rtsp-surfaces.md) fail-fast + [ADR-0010](0010-no-config-validation-trust-operator.md) trust-the-operator: the operator is responsible for the consistency of both ends, mirroring the [ADR-0027](0027-rtsp-bindaddress-configurable.md) reasoning about the operator owning the `bindAddress` / network-exposure posture).

4. **Source RTSP-URL display reflects the scheme.** The copyable URL in the SourceAdminClient RTSP section shows `rtsps://...` when Source has `tls != null`, otherwise `rtsp://...` (currently the scheme is hardcoded as `rtsp://`).

5. **Cert-gen became host-agnostic.** The self-signed cert provisioner (W7.5 `SelfSignedCertProvisioner`, currently in `RizoCast.Source`) moves into shared `RizoCast.Hosting` so both hosts use it; each host exposes `POST /api/tls/provision`. (`KestrelTlsConfigurator` is already shared there.)

6. **Greenfield — no migration shim.** Changing the `SourceLinkConfig` shape carries no compatibility: an existing `receiver.config.json` with the old `apiBaseUrl`/`rtspUrl` **fails** structural deserialization, and the host re-seeds the first-run default (CLAUDE.md §"No backward-compatibility code"; [ADR-0005](0005-no-backward-compatibility-during-greenfield.md)).

## Consequences

- **Contract change `SourceLinkConfig`** (F2): `host` / `apiPort` / `rtspPort` / `mountPoint` instead of `apiBaseUrl` / `rtspUrl`. The Receiver proxy + ingest build URLs from host+port+scheme (F4). Trust of the operator self-signed cert on the Receiver side ([ADR-0037](0037-tls-for-http-ws-rtsp-surfaces.md) Consequences §Receiver-side trust) keys off the **derived** scheme — the mechanism is unchanged. The WebClient gets a toggle + host/port form (F5). SourceAdminClient RTSP-URL display (F6). Cert-gen moves into `RizoCast.Hosting` (F3). Docs (F7).
- **The Receiver gets a TLS listener.** `ReceiverConfig.Tls` is no longer "the cert covers Kestrel only, the operator brings a file" — it is now populated by the same toggle + auto/advanced cert mode as Source. RTSP TCP-only ([ADR-0019](0019-config-change-orchestrator-and-tcp-only.md)) is preserved — RTSPS remains over the TCP-only transport, the `rtsps://` scheme does not change transport selection.
- **CLAUDE.md invariant note** (Auth/TLS posture) + ADR-0037 / 0054 / 0055 flip `Proposed → Accepted` at the Phase 7 gate (deferred, consistent with the W7.5 precedent and [docs/phases/phase-7.md](../phases/phase-7.md) §Gate criteria). TLS ≠ auth: secure-mode enables the transport, auth remains disabled.
- **The single-operator coupling is fixed as a feature, not a bug.** The cost is the impossibility of a mixed posture; the gain is one toggle and zero hand-typed scheme. If a future phase introduces a scenario where Receiver and Source live in different trust boundaries, a new ADR splitting the flag will be needed (the separate flags from §Alternatives considered).

## References

- [ADR-0054](0054-https-toggle-admin-app-generated-self-signed-cert.md) — base: Source toggle + app-generated self-signed cert; this ADR extends the same model to the Receiver and adds the derived-scheme link model.
- [ADR-0037](0037-tls-for-http-ws-rtsp-surfaces.md) — TLS surfaces / fail-fast / TLS≠auth / boot-only; secure-mode does not silently downgrade, `source_unreachable` on mismatch.
- [ADR-0010](0010-no-config-validation-trust-operator.md) — trust-the-operator: the operator owns the consistency of both secure-mode ends; no save-time validation.
- [ADR-0027](0027-rtsp-bindaddress-configurable.md) — the "operator owns the network-exposure posture" precedent, mirrored onto the secure-mode coupling.
- [ADR-0019](0019-config-change-orchestrator-and-tcp-only.md) — RTSP TCP-only preserved; RTSPS over it.
- [docs/phases/phase-7.md](../phases/phase-7.md) + [docs/phases/phase-7-plan.md](../phases/phase-7-plan.md) — phase log (scope / gate) and detailed plan; W7.6 anchor.
- [docs/contracts.md](../contracts.md) — forthcoming `SourceLinkConfig` shape (`host` / `apiPort` / `rtspPort` / `mountPoint`) + Receiver `tls` block.
