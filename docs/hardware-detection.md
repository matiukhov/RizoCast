# Hardware Detection

> Tier 2 reference. Parent TDD §RizoCast.Source. Defines how Source builds the passive capture catalog and codec map without opening hardware on passive calls.

## Goals

1. Enumerate available capture devices without sustained capture.
2. Enumerate available GStreamer encoder/payload elements and verify they work (plugin loads, element is created, basic negotiation passes).
3. Combine (1) and (2) into a **codec map** that conservatively says "these combinations can be selected".
4. Do not open hardware on process start or passive API calls.
5. Fail fast: incomplete detection blocks runtime start.
6. **Trigger auto-seed.** Each successful run fires `IHardwareDetectionService.CatalogUpdated`. `SourceStartupHostedService.OnCatalogUpdated` subscribes to it and seeds the first-run config from the catalog (if it is still not-runnable) — see [ADR-0018](adr/0018-capture-format-nullable-and-auto-seed.md).

> **Phase 10 — pool sources & virtual devices ([ADR-0042](adr/0042-multi-source-capture-pool.md)/[ADR-0044](adr/0044-multi-mount-rtsp-virtual-devices.md)).** Detection does not change: the `sources[]` pool addresses **the same** discoverable inputs — local-capture / mic via `GstDeviceMonitor` (`mf:`/`ds:`/`dlb:`/`wasapi2:`/`asio:`), desktop via `Source/Monitor` live-enum, IP camera is URL-addressable (not enumerable). The catalog / codec map / monitor list use the same endpoints as before Phase 10; the UI simply consumes them when populating each pool source. **Virtual devices (`devices[]`) do NOT open new hardware** — they compose existing pool sources in-process (ADR-0043 raw fan-out). Hardware open remains **refcounted per `sourceId`** ([ADR-0011](adr/0011-shared-source-capture-refcount.md)): a source used by M devices / cells is opened **once** (M handles → 1 open + 15 s grace), regardless of how many devices/cells reference it. Encoder probe / codec map are likewise unchanged — encode happens **per-device** on the raw composite, so `encoder.*` is needed (except for a passthrough camera, which has no local encode).

## Detection modes

| Mode | Trigger | What it does | Duration |
| --- | --- | --- | --- |
| `startup-fast` | Process boot if a persisted hardware map with the current `schema` exists (see [Hardware map persistence](#hardware-map-persistence)) | Checks device presence (without opening them), validates actual encoder availability via `gst_element_factory_find`. The codec map reuses the encoder probe result if the timestamp is fresh (< 24h). | < 1 s. |
| `startup-full` | Boot if the map is absent / `schema != CurrentSchema` / malformed / >7 days old | Full enumeration + encoder probe. | 2–15 s. |
| `reprobe` | `POST /api/capture/reprobe` | Incremental: re-enumerate devices, refresh encoder availability. Does not rebuild the hardware map structure. | 1–5 s. |
| `rebuild` | `POST /api/capture/hardware-detection/rebuild` | Discards the persisted snapshot, runs the `startup-full` logic. | 2–15 s. |

The hardware detection service decides between `startup-fast` and `startup-full` based on the `generatedAt` timestamp of the persisted snapshot (fresh = fast, absent / >7 days / structurally invalid = full).

## Enumeration algorithm

> **IP cameras (Phase 8, [ADR-0038](adr/0038-generalized-video-sourcetype-taxonomy.md)) are NOT enumerable.** An external RTSP camera (pool source with `kind=="ipcamera"`) does **not** go through `GstDeviceMonitor` and does **not** appear in the capture catalog — it is URL-addressable, not device-enumerable. The operator enters the `rtsp(s)://` URL manually (see [ux/source-admin.md](ux/source-admin.md)); it has no `mf:`/`ds:`/`dlb:` discovery ID. Codec/format facts for ipcamera come from the camera's RTSP `DESCRIBE` (media plane, CLAUDE.md §Control vs media plane), **not** from the catalog and **not** from config. The encoder probe / codec map below remain about **local-capture** encode (needed only in `decode` mode, where the producer re-encodes the decoded raw; in `passthrough` local encode is not used at all).
>
> **Desktop / screen capture (Phase 9, [ADR-0040](adr/0040-windows-screen-capture-element-and-addressing.md)) is also NOT enumerable.** A screen-capture source (pool source with `kind=="desktop"`) does **not** go through `GstDeviceMonitor` and does **not** appear in the capture catalog — `d3d11screencapturesrc` is addressed by a numeric monitor index, not a device ID (analogous to the URL-addressable IP camera). The operator enters the monitor index manually (see [ux/source-admin.md](ux/source-admin.md)); the screen has no `mf:`/`ds:`/`dlb:` discovery ID. Monitor index validity is checked on producer-open (`desktop_capture_unavailable`), not on enumeration. But the encoder probe / codec map below **do apply**: desktop follows the normal raw path with re-encode, so `encoder.video.element` is needed (unlike a passthrough camera).

### Video devices
1. Via GStreamer `GstDeviceMonitor` with a `Video/Source` filter over caps `video/x-raw`. Iterates through `GstDevice` without `gst_device_create_element` (that would already open it).
2. Classification by the `device.api` field from `GstDevice.Properties`:
   - `mediafoundation → mediaFoundation`
   - `decklink → decklink` (in case the provider ever starts publishing the field)
   - `directshow → directShow` (in case the provider ever starts publishing the field)
3. **Fallbacks for a missing `device.api`** (neither `dshowdeviceprovider` nor `decklinkdeviceprovider` publishes it — both use only GObject properties via `g_object_new`):
   - If `GstDevice.DeviceClass` contains `/Hardware` (`Video/Source/Hardware` or `Audio/Source/Hardware`) → `decklink`. Decklink is the only provider in the RizoCast bundle that uses the `/Hardware` suffix (`gst-plugins-bad/sys/decklink/gstdecklink.cpp::gst_decklink_device_new`), so this is a reliable discriminator.
   - Otherwise if the class is Video/Source → `directShow`. `dshowdeviceprovider.cpp` uses exactly `Video/Source` without suffixes; ksvideosrc / winks would be here too, but it is **excluded from the bundle by operator decision 2026-05-14** (legacy KS driver — see project memory `project-no-ksvideosrc`, `build/publish-source.ps1`), so the fallback is unambiguous for dshow in the current bundle.
   - Otherwise if the class is Audio/Source without `/Hardware` → the device is skipped. The audio API set is closed to wasapi2 / asio / decklink in Phase 1a, and unknown audio providers (legacy wasapi, directsoundsrc) must not leak into the catalog.
4. **Dedup within the fallback.** GstDeviceMonitor historically emits an "empty" copy of some devices (a paired entry with empty Properties and empty Caps), so within the `directShow` bucket records with the same `displayName` are deduplicated: the entry with the larger `caps.Size` (the populated format set) survives, the rest are dropped with a Debug log (event 4104). Mediafoundation/wasapi2/decklink are not deduplicated — they have stable identity fields and name collisions do not occur in practice.
5. **Diagnostic log of active providers.** At the start of each enumeration an Information event 4103 is emitted with a list of all `GstDeviceProviderFactory` names from the registry (`ListGetDeviceProviders(Rank.None)`). If an expected provider (`decklinkdeviceprovider`, `dshowdeviceprovider`, `asiodeviceprovider`, etc.) is missing — the corresponding plugin is not loaded (the DLL is not in the bundle, or its runtime deps did not resolve). This is the smoking gun for "device X missing" complaints without needing to run an external `gst-device-monitor-1.0`.
6. For each device, `discoveryFields` are collected: all string fields from the `Properties` structure (vendor-neutral keys: `device.path`, `device.id`, `device.strid`, etc.). Hard-coded names/VID/PID are not stored as identity. Boolean fields (e.g. `wasapi2.device.loopback`) are NOT copied into `discoveryFields` (by DTO design — a string-only map), but are read inline where needed for filter logic (see Audio devices below).
7. **Sorting for the operator and id formation ([ADR-0070](adr/0070-stable-hardware-handle-device-id.md)).** The bucket is sorted by `displayName` (Invariant culture, case-insensitive) **only for operator-facing list order**. **The id is no longer positional:** the trailing segment of the id = the device's **stable hardware handle** — `device.path` for mediafoundation (USB/COM path), the concrete endpoint id (`device.actual-id`→`device.id`) for wasapi2, `device.id` for asio. The same physical device gets the same id between runs **regardless** of which other devices appeared/disappeared/were renamed — so the persisted `source.config.json` survives Reprobe/rebuild. **Exception:** directshow/decklink do not expose a stable string handle → their trailing segment remains a per-kind slot index (`device-index`/`device-number` = their native numeric addressing; single-device setups are stable, see ADR-0070 §known limitation). The former positional index was an "acceptable tradeoff" only in Phase 1a (the id was not persisted); since Phase 10 source stores the deviceId cross-session, so the tradeoff is canceled. Bumping `HardwareMapSnapshot.CurrentSchema`=3 invalidates old positional maps.
8. **Count-by-kind diagnostics.** After classification, an Information event 4105 is emitted with a line like `Device counts (video, total=6): decklink=1,directshow=0,mediafoundation=5`. Comparing it with event 4103 (registered providers) immediately reveals plugins that are loaded but enumerate zero devices — the typical case for `gstdirectshow.dll` in the current GStreamer 1.29.x preview, where DShow video enumeration is partially broken.

### Audio devices
Likewise via `GstDeviceMonitor`. Bucketing:

1. **DeviceClass filter — Audio/Source, no Audio/Sink.** `GstDeviceEnumerator` matches the substring `Audio/Source` in `GstDevice.DeviceClass` (or `Source/Audio` for providers whose tokens come in reverse order). Audio/Sink (Speakers, Default Audio Render Device) is excluded **independently** of the other guards — the wasapi2 device provider emits render endpoints as `Audio/Sink`, and the real sink variant does **not** have `wasapi2.device.loopback=TRUE` (the flag is present only on the shadow-Source emission of the same endpoint). Pre-fix, the enumerator bucketed by `Contains("Audio")`, which let render endpoints through as `wasapi2:audio:in:N` — the operator saw Speakers in the audio device list, the seeder picked them as default, `wasapi2src` failed with `Failed to open device`. See [ADR-0017](adr/0017-hardware-map-schema-versioning.md) §Context for the specific failure mode.

2. Classification by `device.api`:
   - `wasapi2 → wasapi2`
   - `asio → asio`
   - `decklink → decklink`

3. **wasapi2 loopback filter.** The wasapi2 device provider creates, for **each render endpoint**, an additional Audio/Source variant with `wasapi2.device.loopback = TRUE` (boolean), so that loopback-recording pipelines can capture it (gst-plugins-bad/sys/wasapi2/gstwasapi2deviceprovider.cpp). This is a **shadow-Source** on a render endpoint, distinct from the real Audio/Sink of the same endpoint. The `Audio/Source` filter by itself does not filter out the loopback shadow. `GstDeviceEnumerator` reads `wasapi2.device.loopback` from `Properties` via `GetBoolean` and **always** skips devices with `loopback = TRUE` — Speakers/render endpoints never leak into the mic list ([ADR-0017](adr/0017-hardware-map-schema-versioning.md) invariant). No exceptions.

Legacy `wasapi` (the old GStreamer plugin) and `directsoundsrc` are **not** classified — Phase 1a fixes `wasapi2` as the only WASAPI source. Audio/Source without `device.api` is skipped (unlike video — here there is no reliable fallback).

#### System-default endpoint → concrete `device.actual-id` (resolved on producer open)

wasapi2 publishes the system default capture endpoint as a synthetic **"Default Audio Capture Device"** whose `device.id` is the WASAPI default-capture **sentinel** GUID (`{2EEF81BE-33FA-4800-9670-1CD474972C3F}`), i.e. a redirection pseudo-id, **not** a real endpoint. This same synthetic device carries `device.actual-id` / `device.actual-name` — the concrete endpoint that is currently the default (real pinned devices do **not** carry these fields — which is also how "this is the Default" is detected).

When building the producer, `CaptureSourceFactory.ResolveWasapi2Device` targets `wasapi2src.device` at the concrete `device.actual-id` (and **not** at the sentinel): passing the sentinel works on the first open, but on a **repeated in-process open (recycle)** it intermittently yields **zero buffers** (root-caused 2026-05-30; the concrete endpoint reopens reliably). For MCHOSE this is `{0.0.1.00000000}.{49d0581c…}` = "Headset (MCHOSE V9 PRO)". **The metallic artifact was NOT from the endpoint:** on 2026-06-02 it was wrongly suspected and temporarily reverted to the sentinel, but the operator confirmed that **both the sentinel and the concrete actual-id** capture cleanly by hand — the real cause was **`low-latency=true`** on a high-latency BT device (underruns → metallic). So `low-latency` was **removed** (that is the fix for the metallic artifact), and actual-id was **restored** for reopen-stall safety ([ADR-0053](adr/0053-source-native-audio-capture-working-rate.md) §device-open parity). "Following the Default" is preserved: the resolver reads the catalog on **every** open. Re-selecting the capture format for a changed default is **no longer needed** ([ADR-0053](adr/0053-source-native-audio-capture-working-rate.md)): the producer now captures the device **natively** and normalizes to the working rate with a real `audioresample`, so a change of the OS default or a rate mismatch (e.g. a saved 48000 profile vs a 16000 device) no longer yields silence — the resampler bridges any rate. Previously `SourceStartupHostedService.ReconcileDefaultDeviceFormat` existed for this (it rewrote the saved format to the current default, because the producer chain had no `audioresample`); with ADR-0053 it is **removed**. Explicit (non-default) device pins are not rewritten — that is the operator's choice (CLAUDE.md §trust-operator / §no hard-coding: the default indicator is the structural field `device.actual-id`, not a hard-coded GUID).

### Formats

`GstDevice.get_caps()` is parsed into structured `formats[]`. Only combinations with fixed values are kept (non-scalar range/list fields are ignored — the operator chooses a discrete mode).

**Sort order.** The format list for each device is sorted **descending** so that `formats[0]` represents the "maximum" mode (what the auto-seeder takes as the initial selection):

- **Video:** `(width × height, framerate, pixelFormat)`. Pixel area DESC → framerate DESC → pixelFormat ordinal ASC (deterministic tie-break).
- **Audio:** `(sampleRate, channelCount, sampleFormat enum ordinal)`. Sample rate DESC → channel count DESC → format enum ASC.

The sort policy is locked under the [hardware-map schema](adr/0017-hardware-map-schema-versioning.md) — changing the sort requires bumping `HardwareMapSnapshot.CurrentSchema`.

## Encoder probe

For each encoder element in the expected set:
- AV1: `nvav1enc`, `qsvav1enc`, `amfav1enc` (AMD AMF, RDNA3+ — [ADR-0067](adr/0067-amd-amf-hardware-encoder-support.md)), `rav1enc` (SW fallback — see [ADR-0014](adr/0014-gstreamer-1-24-lts-pin-rav1e-sw-av1.md)).
- H.264: `nvh264enc`, `qsvh264enc`, `mfh264enc`, `amfh264enc` (AMD AMF — [ADR-0067](adr/0067-amd-amf-hardware-encoder-support.md)), `x264enc`. `mfh264enc` was previously statically excluded ([ADR-0024](adr/0024-exclude-mfh264enc-from-probe-cuda-mft-abi.md)), now it is probed out-of-process and reinstated ([ADR-0050](adr/0050-reenable-mfh264enc.md)). `nvh264enc`/`nvav1enc` (`gstnvcodec`) are also reinstated — a bundled ABI-matched CUDA-12 redist ([ADR-0049](adr/0049-bundle-cuda12-redist-reenable-gstnvcodec.md)).
- Opus: `opusenc`.
- AAC: `fdkaacenc`, `avenc_aac`.
- RTP pay: `rtpav1pay`, `rtph264pay`, `rtpopuspay`, `rtpmp4apay`.

Probe steps (`<testsrc> ! <enc> ! fakesink` → `PAUSED`):
1. `Gst.ElementFactory.Find(name)` — if null → `available: false`. The reason differs: for a software element (and any whose owning plugin is missing from the registry) → `plugin_missing`; for a vendor hardware encoder (`nv*`/`qsv*`/`mf*`/`amf*`) whose plugin **is loaded** but the element is not registered (the GPU has no engine for the codec — e.g. `qsvav1enc` on an Intel iGPU without AV1 encode; for AMF also "no AMD GPU/driver" → `amfrt64.dll` is missing, 0 elements) → `hardware_unsupported`. The distinction: `Gst.Registry.Get().FindPlugin(<nvcodec|qsv|mediafoundation|amfcodec>)` — the plugin is present but the element is not ⇒ a hardware limitation, not a missing DLL.
2. `factory.Create("probe-...")` in a test pipeline (`videotestsrc ! <enc> ! fakesink` for video, similarly for audio).
3. Pipeline → `PAUSED`. If ok → `available: true`. If it fails on caps negotiation or state change → `available: false`, reason = the extracted gstreamer error message.
4. Pipeline → `NULL`, released.

**Out-of-process probe for crash-prone elements ([ADR-0048](adr/0048-subprocess-isolated-codec-probe.md)).** Instantiating an `nv*`/`qsv*`/`mf*`/`amf*` encoder can trigger a native crash (`c0000005` / heap corruption: `gstnvcodec` eagerly loads CUDA, `mfh264enc` calls `MFTEnumEx` → LoadLibrary of all vendor MFTs), which is **not** caught by a managed `try/catch`. So steps 2–4 above for hardware-risky elements are run not in-process but in a short-lived child process `Source.Host.exe --probe-codecs --element <X>`:
- **Each hardware-risky element** (`nv*`/`qsv*`/`mf*`/`amf*`) — its own child (a single crasher loses only itself).
- **Software-only elements** (`x264enc`, `rav1enc`, `opusenc`, `fdkaacenc`/`avenc_aac`, all RTP payloaders) — batched into **one** child, probed serially within.
- Clean exit `0` + a serialized `ProbeResult` → the result as-is. **Crash** (abnormal exit) → `available: false`, reason `probe_crashed`. **Watchdog timeout** (child hung on driver init) → kill + `available: false`, reason `probe_timeout`.

`CodecProbeInventory` — the shared element inventory; `SubprocessCodecProber` — the parent's orchestrator; `CodecProbeChild` — the child entry point. The serial ordering of hardware children is preserved (per-process driver contexts are not re-entrant — this is now serialization across processes, not calls within one process). The `startup-fast` presence refresh (`RefreshPresenceAsync`, a pure `factory_find` without instantiation) remains **in-process** — it has no crash surface.

Probe children are spawned serially for hardware-risky elements; the software batch can run in parallel. (Pre-[ADR-0048](adr/0048-subprocess-isolated-codec-probe.md): the whole probe ran in-process via a bounded TaskScheduler — that model protected only against managed exceptions, not native crashes.)

## Codec map

See the shape in [contracts.md](contracts.md#capture-catalog-dto). Rules:

- `available: true` means the probe succeeded in the current process. This is **not** a guarantee that runtime start will not fail — but `available: false` guarantees that it will.
- `kind: "hardware" | "software"` is determined by the factory name (`nv*`, `qsv*`, `mf*`, `amf*` → hardware; `rav1*`, `x264*`, `opus*`, `avenc_*`, `fdkaac*` → software) in `CodecMapBuilder.ClassifyEncoder`. `vendor` is a best-effort UI hint: `nv*` → `"nvidia"`, `qsv*` → `"intel"`, `mf*` → `"microsoft"`, `amf*` → `"amd"`; software elements → `null`. See [contracts.md §Capture catalog DTO](contracts.md#capture-catalog-dto).
- `profile` — for video: which profile the probe supports (consensus default). For audio, omit.

## Hardware map persistence

- File `data-dir/hardware-map.json`.
- Written after a successful `startup-full` / `rebuild`. Atomically via temp file + rename.
- **Schema versioning** ([ADR-0017](adr/0017-hardware-map-schema-versioning.md)). Each snapshot is stamped with `schema: <int>` equal to `HardwareMapSnapshot.CurrentSchema` (current value: `2`).
- Loading at boot:
  - File missing → `null` → the caller (HardwareDetectionService) runs `startup-full`.
  - JSON malformed / missing a required member (including `schema`) → the file is deleted, logs `malformed`, `null` → full detect.
  - `schema != CurrentSchema` → the file is deleted, logs `schema-mismatch · fileSchema=N · expectedSchema=M`, `null` → full detect.
  - Loaded successfully + schema match → returns the parsed snapshot, goes down the `startup-fast` validate path.

```json
{
  "schema": 2,
  "generatedAt": "2026-05-13T10:00:00Z",
  "video": { /* devices */ },
  "audio": { /* devices */ },
  "codecMap": { /* ... */ }
}
```

`hardware-map.json` — the persistence layer for the catalog DTO; the shape is identical to the Capture Catalog DTO plus `generatedAt` + `schema`. `revision` (runtime-only) is absent.

**When to bump `CurrentSchema`** ([ADR-0017](adr/0017-hardware-map-schema-versioning.md) §Bump policy):
- Changing ID prefix conventions (`mf:` / `ds:` / `wasapi2:` rename).
- Changing the sort order for devices or formats.
- Changing the device filter (e.g. adding Audio/Sink exclusion → schema 1 → 2 on 2026-05-15).
- Changing the field set of `EncoderEntry` / `VideoDevice` / `AudioDevice`.

Cosmetic edits (XML-doc, log wording) do not require a bump.

After a bump, ALL hardware-map.json files existing on operator machines are automatically invalidated on the next boot — this is intentional. Cold-boot UX cost: a one-time 5–15 s detection wait. There is no migration path ([ADR-0005](adr/0005-no-backward-compatibility-during-greenfield.md) §Greenfield).

## Known plugin-side limitations

These cases are documented as expected behavior of GStreamer plugins, not RizoCast bugs — a fix is only possible upstream or manually via operator-specific provisioning.

- **ASIO devices return empty `formats[]`.** `asiodeviceprovider` (`gstasio.dll`) publishes only `device.api: "asio"`, `device.clsid` (the ASIO driver's GUID) and `asio.device.description` — but no caps. ASIO drivers by nature report parameters (sample rate, channel count, sample format) only after the driver is opened by a host, which cannot be done on a passive enumerate (CLAUDE.md §"no open on passive calls"). As a result `formats: []` for ASIO is normal; the operator picks the device by displayName, the real formats are negotiated at `runtime/start` and may fail the start via `encoder_unavailable` / another fail-fast code if incompatible.
- **Cross-API alternate names.** One physical capture card such as a Blackmagic DeckLink Mini Recorder may appear in the catalog under several displayNames at once — each driver shim gives its own name:
  - `mediaFoundation` kind: `"Decklink Video Capture"` (via Blackmagic's MF wrapping driver)
  - `directShow` kind: `"Blackmagic WDM Capture"` (via a WDM virtual filter, if `dshowdeviceprovider` enumerates it — in the current `gst-plugins-bad/sys/directshow` plugin not all DShow video input filters are visible, this is a known plugin-side limitation)
  - `decklink` kind: `"DeckLink Mini Recorder (Video Capture)"` (the native Blackmagic SDK via decklinkdeviceprovider — the authoritative path for SDI capture, 10-bit / HDR flags)
  
  The catalog deliberately does NOT dedup cross-kind — the operator decides which driver stack to use. Within a single kind it deduplicates only the synthetic `directShow` bucket (see item 4 §Enumeration algorithm).

## Blocking semantics

While detection is running (`hw_state: "running"` in runtime status):
- `PUT /api/config` → `hardware_detection_busy`.
- `POST /api/runtime/start` → `hardware_detection_busy`.
- `POST /api/capture/reprobe` a second time → `hardware_detection_busy`.
- `GET /api/capture/catalog` → ✓ returns the previous snapshot.
- `GET /api/runtime/status` → ✓.

Hardware detection is single-flight; concurrent triggers are serialized (rejected with busy, not queued).

## Race conditions

- USB hotplug during detection — `GstDeviceMonitor` sends `added/removed` events. In Phase 1a we ignore hot events (they require an explicit `reprobe`). This simplifies the state model.
- Probing one encoder must not affect another — the probe pipelines are isolated, `NULL` state before creating the next one.

## Failure modes

- A probe pipeline hangs > 5 s → cancel + `available: false`, reason `probe_timeout`. For the out-of-process probe ([ADR-0048](adr/0048-subprocess-isolated-codec-probe.md)) the same reason is used on a watchdog timeout of a hung child (kill + `probe_timeout`).
- **Out-of-process probe crash** ([ADR-0048](adr/0048-subprocess-isolated-codec-probe.md)): the child process of a crash-prone element (`nv*`/`qsv*`/`mf*`) dies with an abnormal exit (e.g. `c0000005` / heap corruption from a mismatched CUDA ABI or vendor MFT) → the element is reported `available: false`, reason `probe_crashed`. The crash stays inside the sacrificial child and does **not** reach the host process — the invariant "detection does not crash the host" now holds for native crashes too, not just managed exceptions.
- `GstDeviceMonitor` itself crashes → detection state `failed` with `hardware_detection_failed` error code; the persisted map is not overwritten.
- No exception in detection must crash the host process — the service catches it and transitions to the `failed` sub-state.

## See also

- [contracts.md](contracts.md#capture-catalog-dto) — the catalog DTO shape.
- [hardware-encoding.md](hardware-encoding.md) — operator-facing: vendors/drivers/bundle for NVENC·QSV·MF, publishing NVENC.
- [runtime-states.md](runtime-states.md) — the hardware detection sub-state.
- [api.md](api.md) — reprobe/rebuild/status endpoints.
- [error-catalog.md](error-catalog.md) — `hardware_detection_busy`, `hardware_detection_failed`.
