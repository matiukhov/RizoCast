# 0066. Per-machine data namespace (`data/<MachineGuid>/`) binds config + hardware map to the machine

- Date: 2026-06-21
- Status: Accepted (operator design 2026-06-21)

## Context

`Source.Host` stores three per-machine artifacts under `data/`: `source.config.json` (operator config, including seeded encoder-element strings), `hardware-map.json` (codec map + device enum, [ADR-0048](0048-subprocess-isolated-codec-probe.md)/[CaptureCatalog]) and `logs/`. Encoder availability and the selected elements (`nv*`/`qsv*`/`mf*`) are **machine-specific**: they are valid only for the GPU/drivers of the machine on which detection ran.

The problem (Path 4 in the 2026-06-21 discussion): the portable bundle ([ADR-0013](0013-portable-distribution-windows-x64.md)) is copied wholesale. If `data/` is carried along with it, the new machine reads **someone else's** `hardware-map.json` and `source.config.json` with encoder elements that do not exist on it. Config writes are not validated ([ADR-0010](0010-no-config-validation-trust-operator.md)), and runnability sees a "plausible" element string → fail-fast triggers only on `runtime/start`, not at startup. The operator wants the config to become invalid **together** with the hardware map when transferred.

An alternative design considered was to stamp a machine fingerprint into each file and check it on load (invalidation + a new runnability token). Rejected as needlessly complex: extra fields in the contracts, a separate invalidation branch in each loader, an ADR-level change to runnability.

## Decision

**Namespace the entire per-machine data root under a machine segment: `data/<MachineGuid>/{source.config.json, hardware-map.json, logs/}`.**

- The segment = the Windows install GUID from `HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid` (generated at OS install, stable across reboots and driver changes, distinct per OS install). Implementation — `Source.Host/MachineIdentity.cs`; falls back to `Environment.MachineName` if the registry is unavailable (non-Windows dev, ACL) — best-effort, not a security boundary. The Registry API is available in base `net10.0` without a separate package.
- The segment is inserted in `Source.Host/Program.cs` right after parsing `--config`/`--data-dir`, **before** the boot-time reads (`ReadListenerBinding`/`ReadTlsConfig`) and before DI. It applies to both paths regardless of whether they are default or operator-supplied.
- **Effect of a transfer = first-run.** On another machine the `MachineGuid` is different → the path `data/<other-guid>/` is empty → the config store seeds the default, the hardware map is absent → a full re-detect against the new hardware. Someone else's config/map simply aren't found — no explicit invalidation, no new fields in the contracts.
- **Opt-out:** `RIZOCAST_DISABLE_DATA_NAMESPACE=1` disables the namespace (verbatim paths). Used by the integration-test fixture (the suite is black-box over the media plane, not over this feature; it needs deterministic paths) and as an operator escape hatch for a pinned layout.

Scope: **only `Source.Host`** — it has the hardware map and encoder binding. `Receiver.Host` does not carry a codec map; its config is not "invalid" in the same sense when transferred, so it is left untouched (it can get the same treatment via a separate decision if needed).

## Consequences

- Bundle portability is preserved, but per-machine state is now isolated: copy → clean first-run, no trust in someone else's map.
- Old `data/source.config.json` / `data/hardware-map.json` at the `data/` root are **ignored** after an update (the host looks in `data/<guid>/`). Greenfield, no backward-compat migration ([CLAUDE.md](../../CLAUDE.md) §No backward-compatibility) — if needed, the operator moves the files into the subfolder once or simply re-configures (first-run).
- Cloning an OS image (without sysprep) shares the `MachineGuid` → two clone machines will share the segment. Accepted best-effort limit: a true forensic-grade approach would need a GPU fingerprint (discussed, deferred).
- Logs also go into `data/<guid>/logs/` — per-machine diagnostics are naturally grouped. **Gotcha:** managed logs (`logs-*.log`, `rtsp/runtime-*.log`, `hardware-map.json`) go through `DataDirKey` and are namespaced automatically, but the native GStreamer debug log (`gst-debug-*.log`) is set in `GstRuntime.ConfigureGstDebugCapture` via `GST_DEBUG_FILE` bypassing DI — by default it was written to the un-namespaced `AppContext.BaseDirectory/data/logs`. To prevent it leaking, `Program.cs` exports `RIZOCAST_GST_LOG_DIR` = the resolved `<dataDir>/logs` (absolute), and `GstRuntime` reads it (fallback to BaseDirectory). The codec-probe child process ([ADR-0048](0048-subprocess-isolated-codec-probe.md)) inherits the env → its native log is also in the namespaced dir.
