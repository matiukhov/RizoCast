# 0064. Auto-prime the NVENC driver to close the hybrid-laptop first-session gap

- Date: 2026-06-20
- Status: Accepted (operator-reproduced + harness-verified 2026-06-20)

## Context

On a class of hybrid-graphics laptops (observed: RTX 4070 Laptop GPU, driver 610.62, the bundled
CUDA-12 redist of [ADR-0049](0049-bundle-cuda12-redist-reenable-gstnvcodec.md)), the **first**
`NvEncOpenEncodeSessionEx` in the `Source.Host` process fails — `NV_ENC_ERR_INVALID_VERSION` with a
secondary, misleading `CUDA_ERROR_NO_DEVICE` — **even though the CUDA context is created successfully
on device 0** immediately before. The device's RTSP media then fails to preroll and VLC/Receiver get
`503 → no media`. Symptom: "VLC won't connect after a host restart, but works after deleting the
config / hardware-map and re-detecting."

A controlled A/B (2026-06-20, captured directly in the bundled `gst-debug` once `nvencoder`/`cuda`
categories were added to the default `GST_DEBUG`) isolated the trigger:

- **No `hardware-map.json`** → startup runs `DetectionMode.StartupFull` → a full in-process detection
  pass → NVENC then opens (h264 streams, 0 errors).
- **Cached fresh `hardware-map.json`** → `AutoBootstrap` takes the fast path (`RefreshPresenceAsync`,
  `factory_find` only, no instantiation) → NVENC session-open fails (503, 9 errors).
- Bisecting the full pass: a runtime `POST /api/capture/reprobe` (`RunFullAsync`) **before** the first
  connect primes reproducibly (2/2). Plain idle wait does **not** prime; `GET /api/capture/monitors`
  (D3D11/monitor enum) does **not** prime; and — critically — an **external** short-lived
  `Source.Host.exe --probe-codecs --element nvh264enc` process does **not** prime (2/2), even of the
  exact configured element. Only the host's **own in-process** full detection pass primes.

The exact driver-internal reason a prior in-host detection makes the subsequent session-open succeed
is not exposed by the driver (web research confirms `INVALID_VERSION` is a known, driver-version-
sensitive NVENC failure class — not RizoCast-specific — but offers no documented "warm-up" API). What
is firmly established is the operational rule above. This is NOT a property of healthy startup —
relying on the codec probe ([ADR-0048](0048-subprocess-isolated-codec-probe.md), whose purpose is
crash isolation) to incidentally prime CUDA was never intentional, and the fast path legitimately
skips it.

The failure must also be reachable **without** a startup config that names nvenc: the operator can
switch a device's codec to nvenc at runtime (`PUT /api/config`), and driver state may decay after a
long idle. So a startup-only prime is insufficient.

## Decision

Add a managed **`NvencPrimer`** (`RizoCast.Source.Capture`, `IHostedService`) that runs the proven
primer — a full in-host detection pass (`DetectionMode.Reprobe` → `RunFullAsync`) — at the moments an
nv* encoder is about to be used, **hybrid** proactive + reactive:

1. **Proactive** (covers startup + runtime codec switch): on the first
   `IHardwareDetectionService.CatalogUpdated` after the startup bootstrap, and on every
   `ISourceConfigStore.ConfigChanged`, prime IFF the config selects an nv* video encoder
   (`Encoder.H264.Element` / `Encoder.Av1.Element` starts with `nv`) and the process is not yet primed.
2. **Reactive / self-heal** (covers driver-state decay + any edge): a new cross-layer hook
   **`IEncoderRecoveryHook`** (defined in `MediaCore.Source`, implemented by `NvencPrimer`, injected
   **optional/null-default** into `RtspServerHost` — same one-way arrow as `IRtspClientKicker`). When a
   device media bus reports a hardware-encoder session-open failure (`RtspServerHost.OnMediaBusMessage`
   classifies narrowly: an nvcodec/nvenc element marker **and** a session-open signal such as
   `Failed to open session` / `INVALID_VERSION`), the host calls the hook; the primer re-primes
   (bypassing the primed flag, with a 30 s cooldown to absorb the ~9-error preroll burst). The failing
   client's next reconnect then builds a working pipeline.

`HardwareDetectionService` is single-flight; `NvencPrimer` adds its own `_primed`/`_priming` flags
(the priming run fires `CatalogUpdated` re-entrantly via `PublishCatalog`, which would otherwise
recurse) and a **busy-retry** (the bootstrap that triggers the proactive prime via `CatalogUpdated`
still holds the detection gate for a few ms, and the cached-map fast path publishes only once, so
there is no later event to retry on — `NvencPrimer` polls past the busy window, 30 s ceiling).

The prime action is the **full** reprobe (the only empirically proven primer). Whether a leaner
in-host step (device enumeration only) suffices is an open optimisation — tracked in master-tracker
§NVENC priming, not blocking.

## Consequences

- A cached-map start with an nv* encoder now auto-primes before the first client connects;
  harness-verified end-to-end (proactive: `prime done` → ffprobe `h264+aac`, 0 nvenc errors) on the
  exact config that previously 503'd. Runtime codec switch and decay are covered by the config-change
  and reactive paths.
- Cost: one full detection pass (~5 s) per process the first time nvenc matters. The common cached-map
  boot is a single full pass; a cold first boot with no map does the bootstrap's full pass **and** one
  prime pass (~+5 s, one-time) because the primer cannot tell the bootstrap already primed.
- The default `GST_DEBUG` gained `wasapi2`/`nvenc`/`nvencoder`/`cuda` categories so the native cause
  of this (and the separate wasapi mic-open failure) lands in the bundled `gst-debug` without an
  operator override.
- No core invariant changes; `RtspServerHost`'s new dependency is optional so tests / passthrough-only
  hosts are unaffected. Does not revisit [ADR-0048](0048-subprocess-isolated-codec-probe.md) (the
  subprocess probe stays crash-isolated) — the prime is an explicit in-host pass, not a probe side
  effect. Amends nothing; relates to [ADR-0049](0049-bundle-cuda12-redist-reenable-gstnvcodec.md).
