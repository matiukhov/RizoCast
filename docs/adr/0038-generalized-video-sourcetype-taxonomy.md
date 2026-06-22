# 0038. Generalized video `SourceType` taxonomy — typed discriminator for non-enumerable sources

- Date: 2026-06-08
- Status: Accepted (2026-06-08 — Phase 8 gate ratified by operator; dual-mode IP-camera ingest validated end-to-end (passthrough + decode))

## Context

Before Phase 8 Source had exactly **one class of video source** — local hardware, addressed via a **deviceId prefix**. `VideoCaptureConfig.DeviceId` carries a structured string of the form `mf:video:0` / `ds:video:0` / `dlb:video:0`, which `CaptureSourceFactory.ResolveVideoElement` (`src/RizoCast.MediaCore.Source/Pipeline/CaptureSourceFactory.cs`) breaks into `(prefix, suffixIndex)` via `ParseDeviceId` and maps to a GStreamer element + device-targeting property. This scheme carries **two baked-in assumptions**:

- **(a) Enumerability via `Gst.DeviceMonitor`.** The prefix (`mf`/`ds`/`dlb`) selects a device provider whose devices are enumerated in the catalog (`ICaptureCatalogReader`); `TryFindDeviceFields` pulls discovery fields (`device.path`, `device.id`) by deviceId. Detection algorithm — [docs/hardware-detection.md](../hardware-detection.md).
- **(b) Trailing alphabetical numeric index.** `ParseDeviceId` takes the **last** `:` segment as an `int` (alphabetical position among the provider's devices: `mf:video:0` = the first MF camera). Index N in deviceId == row N in the sorted catalog. Without an integer tail, targeting falls back to the default device.

The operator requested an **external IP camera as a video source** (Phase 8, [docs/phases/phase-8.closed.md](../phases/phase-8.closed.md)). An IP camera **violates both assumptions**:

- **Not enumerable.** `Gst.DeviceMonitor` does not enumerate networked RTSP cameras — the catalog does not see them (CLAUDE.md §hardware-detection; out of scope: ONVIF/SSDP auto-discovery). The camera's address is a **free-form RTSP URL** (`rtsp(s)://host:port/path`) that the operator enters manually.
- **No index.** A URL has no "alphabetical position" and does not fit the form `<prefix>:video:<n>`. An attempt to cram a URL into a deviceId string (a "synthetic prefix `ip:` + URL-as-suffix") would break `ParseDeviceId` (the URL contains `:` in `rtsp://` and `host:port` → `LastIndexOf(':')` would catch the wrong segment, and `int.TryParse` of the tail would fail) and would force `TryFindDeviceFields` to look for a nonexistent catalog entry.

A **typed discriminator** at the config level is needed, one that selects the addressing mechanism **before** the code even tries to parse the deviceId.

### Alternatives considered

- **Synthetic deviceId prefix `ip:<url>`.** Rejected: it reuses `ParseDeviceId`, for which a URL is invalid input (colons in the scheme/port break "last `:` segment = index"). Cramming a non-parameterizable free-form URL into a string format designed for `<provider>:<kind>:<index>` is hard-coding through the back door and contradicts §No hard-coding (deviceId is a structured discovery field, not a container for arbitrary strings). The catalog lookup would also miss (no enumerated entry).
- **Sniff-by-shape (URL-like → IP, otherwise local).** Rejected: an implicit discriminator based on the shape of the string is fragile (what if a local provider one day returns a path-like id?) and opaque to UI/runnability. The source type is an **operator decision**, not an inference from syntax; its place is an explicit typed field.
- **A single `SourceType` right now with an open set of strings.** Rejected: an open string-enum invites silent typo-sources and backward-compat aliases (§No backward-compatibility code). The set of sources is **closed and known** at each phase — a closed enum gives compile-time exhaustiveness in a `switch` over `SourceType`.

## Decision

1. **Closed enum `SourceType` on `VideoCaptureConfig`** — a typed discriminator that selects the addressing mechanism. Phase 8 introduces two members:
   - **`local-capture`** — the existing deviceId-prefix scheme (`mf:`/`ds:`/`dlb:` + trailing alphabetical numeric index) via `Gst.DeviceMonitor` enumeration + catalog discovery fields. Behaviour does **not** change — `ResolveVideoElement`/`ParseDeviceId` remain the only path for this type.
   - **`ipcamera`** — a separate `IpCameraConfig` block (URL/credentials/transport/mode — shape in [docs/contracts.md](../contracts.md), DTO in [ADR-0039](0039-ip-camera-ingest-dual-mode.md)), **keyed by free-form RTSP URL**, NOT deviceId. `IpCameraConfig.Url` is what the operator enters; `VideoCaptureConfig.DeviceId` is **not read** for this type.

2. **The discriminator selects addressing before any deviceId parsing.** `CaptureSourceFactory.CreateVideo` branches on `SourceType` **first thing**: `local-capture` → `ResolveVideoElement(cfg.DeviceId)` (deviceId-prefix path); `ipcamera` → the `IpCameraConfig` path (`rtspsrc`-based; passthrough vs decode — [ADR-0039](0039-ip-camera-ingest-dual-mode.md)). `ParseDeviceId` is **never** called for `ipcamera` — its assumptions (a)/(b) are false for an IP camera by construction.

3. **The catalog does not list IP cameras.** Hardware detection ([docs/hardware-detection.md](../hardware-detection.md)) enumerates only enumerable providers; `ipcamera` is absent from `/capture/catalog`. The UI for `ipcamera` is a **free-form URL field**, not a catalog dropdown (§No hard-coding: the URL is operator input, not a discovery field).

4. **The seam is reused by future phases.** `SourceType` is designed open-for-extension: Phase 9 will add **`desktop`** (the same pattern — `d3d11screencapturesrc`, not a deviceId prefix, not enumerable, just like a camera) as a new enum member + a new config branch, without touching `local-capture`/`ipcamera`. Phase 10 (Views) reuses the same discriminator when composing multiple sources. Each new member = a new enum case + a new switch arm; the closed enum keeps exhaustiveness.

## Consequences

- **`ResolveVideoElement`/`ParseDeviceId` are now `local-capture`-only.** Their invariants (enumerable provider + trailing index) are formally tied to one `SourceType` member; a call for any other type is a bug (fail-fast, not a silent default). This narrows the deviceId-scheme contract down to its actual area of applicability.
- **Runnability branches on `SourceType`.** Per-substream runnability ([ADR-0026](0026-optional-substream-chains-and-per-substream-runnability.md)) for `local-capture` stays as is (needs `capture.video.deviceId` + format + encoder); for `ipcamera` the criterion differs — it needs a valid `IpCameraConfig.Url` + (in decode mode) a decoder/encoder, and in passthrough — a policy-compliant camera codec ([ADR-0039](0039-ip-camera-ingest-dual-mode.md)). `CheckVideoRunnability` gains a `SourceType` switch.
- **The `SourceType` seam is reused by Phase 9/10/11** — this is a **deliberate** investment: Phase 8 pays for an abstraction that desktop capture (Phase 9) and Virtual Views (Phase 10) get "for free". Provisional ADR-0040 (desktop) will add the `desktop` member by the same pattern.
- **CLAUDE.md invariant note — at phase close.** The Source capture flow is fixed as a contract (CLAUDE.md §Architectural invariants; sanctioned changes — ADR-0035/0036). Adding the `SourceType` taxonomy + IP-camera branch is a **sanctioned change**; the note in CLAUDE.md §capture pipeline is made at Phase 8 close — consistent with the ADR-0035/0036 precedent (their CLAUDE.md flips were done at close) and with the change `Status: Proposed → Accepted` at the gate. At the time of `Proposed`, the invariant still describes only local-capture.
- **Docs sync (in implementation PRs, not in this ADR):** [docs/contracts.md](../contracts.md) (`SourceType` enum + `IpCameraConfig` shape + `contracts.ts` mirror), [docs/hardware-detection.md](../hardware-detection.md) (a note "IP cameras are not enumerable — the catalog does not list them"), [docs/api.md](../api.md) (the catalog contains no IP cameras), [docs/ux/source-admin.md](../ux/source-admin.md) (source-type selector + free-form URL form). The DTO in `RizoCast.Contracts` + `docs/contracts.md` are synchronized in one PR (§Doc maintenance protocol).

## References

- [docs/phases/phase-8.md](../phases/phase-8.md) + [docs/phases/phase-8-plan.md](../phases/phase-8-plan.md) — phase log (scope/gate) and detailed plan (how-to + research references on `rtspsrc`/DESCRIBE-probe/factory).
- [ADR-0039](0039-ip-camera-ingest-dual-mode.md) — IP-camera ingest = dual-mode (passthrough default + decode-to-raw); the consumer of this discriminator's `ipcamera` branch (`IpCameraConfig`/`IpCameraMode`).
- [docs/hardware-detection.md](../hardware-detection.md) — detection algorithm (enumerable providers); the basis for "IP cameras are not enumerable".
- [docs/contracts.md](../contracts.md) — forthcoming `SourceType`/`IpCameraConfig` section (DTO + `contracts.ts` mirror); link is valid, the section is added in block A3.
- [ADR-0026](0026-optional-substream-chains-and-per-substream-runnability.md) — per-substream runnability gate that now branches on `SourceType`.
- [ADR-0035](0035-source-confidentiality-face-blur.md), [ADR-0036](0036-source-audio-privacy-voice-anonymization.md) — the precedent `Status: Proposed → Accepted` at the phase gate + deferred CLAUDE.md invariant note at close.
