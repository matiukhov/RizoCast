# SourceAdminClient UX — Phase 1a

> Tier 2 reference. Parent TDD §SourceAdminClient. Describes the screens and flows needed for Phase 1a acceptance. The Preview tab and RTSP controls — Phase 1b. **Phase 10 ([ADR-0042](../adr/0042-multi-source-capture-pool.md)/[ADR-0044](../adr/0044-multi-mount-rtsp-virtual-devices.md))** replaced the single Video/Audio **Capture** tab with a pair of **Sources** (pool CRUD) + **Devices** (composition) — see §Sources tab / §Devices tab. The old single-capture flow below is kept as a per-source/per-device control reference; node-wide Settings sections after the Phase 10 rework are Listener / RTSP / TLS (Encoding + Test mode retired — see §4 / §7).

## Context

SourceAdminClient is a local React SPA, served statically by `Source.Host` under `/admin`. It is opened by the operator on the same machine where Source runs. It is not intended for remote use (auth disabled, bound to 127.0.0.1).

## Tab structure

In Phase 1a:

- **Settings** — view and edit `source.config.json`.
- **Hardware** — catalog + codec map + detection controls.

In Phase 10 ([ADR-0042](../adr/0042-multi-source-capture-pool.md)/[ADR-0044](../adr/0044-multi-mount-rtsp-virtual-devices.md)) these are added:

- **Sources** — CRUD over the split pools `videoSources[]` / `audioSources[]` (replaces single Video/Audio capture in Settings; per-source addressing + format; [ADR-0057](../adr/0057-split-source-pools-per-device-processing.md) (a)).
- **Devices** — CRUD over `devices[]` (composition: ordered sources → computed layout, per-device codec/bitrate/fps/GOP + audio codec/bitrate/sampleRate, device-output processing, mount-URL preview, runnable badge).

The UI does not show logs — the operator reads files from `logs/` directly (see [logging.md](../logging.md)).

In Phase 1b a **Preview** tab is added (see the section below). Runtime force-open / stop controls in the header — a Phase 1b decision.

The list of tabs lives in `src/nav.ts` (`NAV_ITEMS`) — a single source for rendering the nav in `<Header>` and for the browser tab title: `App` calls the shared hook `useDocumentTitle` (`clients/shared/useDocumentTitle.ts`) with `titleForPath(pathname)`, so the title reads as `RizoCast Source - <Section>` (e.g. `RizoCast Source - Hardware`). WebClient mirrors this with its own `src/nav.ts` → `RizoCast Receiver - <Section>`.

## Global layout

```text
┌─────────────────────────────────────────────────────────────────┐
│ RizoCast Source · idle                                 [⟳]      │
├─────────┬───────────────────────────────────────────────────────┤
│ Sources │                                                       │
│ Devices │                  active tab content                   │
│ Settings│   (Sources / Devices — Phase 10; Preview — Phase 1b)  │
│ Hardware│                                                       │
└─────────┴───────────────────────────────────────────────────────┘
```

- The header shows the runtime state and a refresh button.
- **A single WebSocket `/api/state/ws`** (`StateProvider`, [ADR-0065](../adr/0065-single-state-websocket.md)) — the only source of all read data. Updates the state indicator; color: gray `idle`, blue `starting/stopping`, green `running`, red `failed`.
  On (re)connect the server immediately sends a `snapshot` with all slices → the SPA atomically initializes all pages (no stale data after a Source restart). Subsequent targeted pushes (`config` / `catalog` / `monitors` / `detection` / `runtime` / `capture`) are delivered reactively to all open tabs. REST GET endpoints are no longer called to read data — only for commands (PUT/POST) and the MJPEG preview (`<img>`).
  On a connection drop: a `Connecting…` banner in all tabs; reconnect with exp backoff (0, 1, 2, 4, 10 s capped).
- **Viewers.** `CaptureStatusBar` shows **"Viewers: N"** — the current number of RTSP clients, updated live from the `runtime`/`capture` push (the `RuntimeRtspInfo.Clients` field, aggregated over all device mounts). Lets the operator see connected consumers without a separate request.
- **Levels** (audio preview in DevicesPage) — `useDeviceLevels(deviceName)` sends `subscribe-levels` on modal mount and `unsubscribe-levels` on unmount; the server streams `levels` ~10 Hz to that connection, not to all. REST `GET /api/devices/{name}/levels` remains functional.

## First-run flow

1. The operator opens `http://127.0.0.1:5444/admin`.
2. The SPA loads, `StateProvider` opens `/api/state/ws`. Until the first `snapshot` is received, all pages show "Connecting…". On receiving the `snapshot` all slices (config, sources, devices, catalog, monitors, detection, runtime, capture) are initialized atomically. REST GETs are not called for reading ([ADR-0065](../adr/0065-single-state-websocket.md)).
3. If the capture catalog is empty (detection has never run): a banner "Run hardware detection to discover capture devices and encoders." is shown with a CTA button `Run hardware detection`.
4. The operator clicks the CTA → `POST /api/capture/hardware-detection/rebuild` → switch to the Hardware tab with a progress overlay.
5. On detection completion, the catalog + codec map are displayed. The operator moves to Settings.
6. Hardware tab: the operator selects an encoder element per codec (codec map `Use`). Sources tab: creates pool sources (video + mic + test-video/test-audio, per-kind addressing). Devices tab: assembles ≥1 virtual device (ordered sources → computed layout + per-device codec/bitrate/fps/GOP + audio codec/bitrate/sampleRate + processing). Settings tab: RTSP / TLS. Saves → `PUT /api/config`.
7. State stays `idle`. Phase 1b adds a "Start RTSP" button.

## Settings tab

Sections (collapsible):

1. **Listener** — `bindAddress` (readonly in Phase 1, always `127.0.0.1`), `port` (numeric).

> **Phase 10 ([ADR-0042](../adr/0042-multi-source-capture-pool.md)/[ADR-0044](../adr/0044-multi-mount-rtsp-virtual-devices.md)):** sections 2 (Video capture) and 3 (Audio capture) below no longer live in Settings as singular pins — their **per-source fields** (addressing per kind + format + node-level processing toggles) moved to the **Sources tab** (§Sources tab), where the operator creates N pool sources. The addressing/format control description below remains the authoritative **per-source editor** for the Sources tab; the Settings tab holds only node-wide sections (RTSP / TLS — Encoding + Test mode retired, §4 / §7). **Processing (overlay / face-blur / voice-anon / burst) moved from the source to the device output ([ADR-0057](../adr/0057-split-source-pools-per-device-processing.md) (c))** — these controls are now in the **Devices tab** device editor, not in the per-source editor (the control mechanics are described below as a reference). Composition (ordered sources → computed layout + per-device output settings) — in the **Devices tab** (§Devices tab).

2. **Video source editor** (per pool source, kind ∈ video; in the Sources tab. Legacy UI ref: `clients/SourceAdminClient/src/pages/Capture/CapturePage.tsx`)
   - **Source kind** — dropdown `Local capture` / `IP camera (RTSP)` / `Desktop (screen capture)` (`sources[].kind`, [ADR-0038](../adr/0038-generalized-video-sourcetype-taxonomy.md) / [ADR-0040](../adr/0040-windows-screen-capture-element-and-addressing.md)). Default `Local capture`. The choice switches between the local-device block (Device + Video profile below), the IP-camera block, and the desktop block.
   - **Desktop** (nested block, visible only when `kind=="desktop"`, [ADR-0040](../adr/0040-windows-screen-capture-element-and-addressing.md), Phase 9) — screen capture via `d3d11screencapturesrc`. The screen is addressed by monitor index manually (the normal catalog filters `Video/Source`). Frames go down the normal raw path, so preview / timestamp-overlay / re-encode are **available**. **Capture is always at the monitor's native resolution** (resolved at runtime from the `Source/Monitor` device caps) — the operator sets **only the frame rate**. Face-blur for desktop is **available again** (with [ADR-0057](../adr/0057-split-source-pools-per-device-processing.md) (c) the blur runs on a device-output canvas of bounded size, not native-res — the restriction is lifted).
     - **Monitor index** — numeric (`sources[].desktop.monitorIndex`). Zero-based; `-1` = primary monitor. An invalid index → `desktop_capture_unavailable` at start (not on save). The **whole monitor** is captured at native resolution.
     - **Frame rate (fps)** — numeric (`sources[].desktop.frameRate`, default 30). The only format knob for desktop; resolution is always native.
     - **Show cursor** — checkbox (`sources[].desktop.showCursor`). Default off.
   - **IP camera** (nested block, visible only when `kind=="ipcamera"`, [ADR-0039](../adr/0039-ip-camera-ingest-dual-mode.md)) — **addressing only**: codec facts come from the camera's RTSP `DESCRIBE`, not from these fields. The IP camera is **not enumerable** ([hardware-detection.md](../hardware-detection.md)) — no device dropdown, the operator types the URL manually.
     - **RTSP URL** — text (`sources[].ipCamera.url`), `rtsp(s)://...`.
     - **Username** / **Password** — text (`sources[].ipCamera.username`/`.password`), optional; redacted to `***` in logs.
     - **Transport** — dropdown, TCP-only (`sources[].ipCamera.transport`, closed enum `tcp`).
     - **Mode** — toggle/dropdown `Passthrough (no preview/privacy)` / `Decode (preview + face-blur + overlay)` (`sources[].ipCamera.mode`). **Passthrough**: Source relays the camera's already-encoded stream — **no raw frames**, so preview / face-blur / timestamp-overlay are **unavailable** (controls disabled with the hint "Unavailable in passthrough (no raw frames). Switch the IP camera to decode mode to enable."). **Decode**: the camera is decoded to raw → the full preview / face-blur / overlay / re-encode path as for local capture.
     - **Manual format editor** — visible **only** in `decode` mode (the camera does not publish a catalog `formats[]`, there is nothing to choose from): the operator manually pins the decoded-raw shape (`width`/`height`/`frameRate`/`pixelFormat`) in `sources[].videoFormat` (re-pin target). On entering decode without a set format, the UI seeds a default. In passthrough the editor is hidden (the camera dictates the format).
   - **Device** (visible only when `kind=="local-capture"`) — dropdown over `catalog.video.devices` writes `sources[].deviceId`. Each row: `{displayName} · {kind}` where `kind ∈ {MediaFoundation, DirectShow, DeckLink}`. For example: `Logitech BRIO · MediaFoundation`, `Blackmagic Decklink 8K Pro · DeckLink`. Hidden value — `device.id`.
   - **Video profile** (local-capture, writes `sources[].videoFormat`) — dropdown over the selected device's `formats[]`. Each row: `{width}×{height} @ {frameRate} · {pixelFormat} · {bitDepth}-bit`. For example: `1920×1080 @ 30000/1001 · NV12 · 8-bit`, `3840×2160 @ 30000/1001 · NV12 · 10-bit`. Stores `width`, `height`, `frameRate`, `pixelFormat`, `bitDepth` in full.
   - **Timestamp overlay** — checkbox (`devices[].processing.instrumentation.overlay.enabled`, device-output per ADR-0057 (c)). Explanation — in an info icon (ⓘ) next to the toggle (native `title` tooltip), not in an always-visible hint.
   - **Privacy** (nested `form-subsection`, by analogy with RTSP → Credentials) — face blur (best-effort, [ADR-0035](../adr/0035-source-confidentiality-face-blur.md); on the device-output canvas per ADR-0057 (c) — the desktop-blur restriction is lifted, source-kind-agnostic):
     - **Face blur** — enable checkbox (`confidentiality.enabled`) + info icon.
     - **Blur method** — dropdown `Gaussian (smooth)` / `Pixelate (mosaic)` (`confidentiality.method`).
     - **Blur strength** — a **UI-only preset** (`low` / `normal` / `max`; no `Custom` — the preset is authoritative, off-preset values from `source.config.json` are shown as the nearest preset). Writes `confidentiality.kernelSize` + `marginPercent` (low=32/0.25, normal=64/0.4, max=128/0.6 — a larger cell ⇒ stronger obscuring). The other knobs (`detector`, `detectEveryNFrames`, `downscaleWidth`, `confidenceThreshold`) stay at defaults, edited only in JSON. See `clients/SourceAdminClient/src/lib/privacyPresets.ts`.

3. **Mic source editor** (per pool source, `kind=="mic"`; in the Sources tab)
   - **Device** — dropdown over `catalog.audio.devices` writes `sources[].deviceId`. Each row: `{displayName} · {kind}` where `kind ∈ {WASAPI2, ASIO, DeckLink}`. For example: `Microphone (Realtek) · WASAPI2`, `Focusrite Scarlett 18i20 · ASIO`. Hidden value — `device.id`.
   - **Audio profile** — a **read-only** display of the selected device's format ([ADR-0053](../adr/0053-source-native-audio-capture-working-rate.md)): `{sampleRate} Hz · {channelCount} ch · {sampleFormat}`. Device-detected (the device auto-anchor takes `formats[0]`), the operator does not edit it — the producer captures the device natively and normalizes to F32LE/working-rate, so rate/format are informational; only `channelCount` is load-bearing. A non-top channelCount is edited in `source.config.json` (ADR-0010 trust-operator).
   - **Audio burst** — checkbox + interval (`devices[].processing.instrumentation.burst.*`, device-output track 0 per ADR-0057 (c)/[ADR-0056](../adr/0056-burst-mix-bridge-eliminate-av-skew.md)). Explanation — in an info icon next to the toggle.
   - **Privacy** (nested `form-subsection`, by analogy with RTSP → Credentials) — voice anonymization (best-effort, [ADR-0036](../adr/0036-source-audio-privacy-voice-anonymization.md); per-track on the device output per ADR-0057 (c), source-kind-agnostic):
     - **Voice anonymization** — enable checkbox (`audioPrivacy.enabled`) + info icon.
     - **Anonymization strength** — a **UI-only, SR-aware preset** (`low` / `normal` / `max`; no `Custom` — the preset is authoritative and held in state, not derived from α on every render). Writes `audioPrivacy.mcAdamsAlphaMin/Max`, computing α from the preset + the current capture `sampleRate`. **On audio device change** the held preset is not reset — α is re-resolved for the new `sampleRate`, preserving perceived strength (previously a device change threw the dropdown to `custom`, because the McAdams shift φ→φ^α works on the pole angle = Nyquist-relative, so a fixed α sounds different at different rates). Reference range @16 kHz: low [1.08,1.11], normal [1.15,1.20], max [1.25,1.32]. `frameMs`/`hopMs`/`lpcOrder` stay at defaults, edited in JSON. See `clients/SourceAdminClient/src/lib/privacyPresets.ts`. Note: the voice-anon DSP runs at the **working rate** (constant 48 kHz, ADR-0057 (f) — the global `encoder.audio.sampleRate` is removed), not at the capture native rate; re-anchoring the preset's α math to the working rate is a tracked fast-follow (for now α is computed from the capture `sampleRate`).

4. **Encoding** — **retired as a node-global Settings section by the Phase 10 rework ([ADR-0057](../adr/0057-split-source-pools-per-device-processing.md) (f)).** The old `EncoderPreset` (`AV1 + Opus` / `H.264 + AAC` radio) and global `encoder.audio.sampleRate` are gone, and `AudioLayout` (ADR-0009 `NxC` enum + cyclic fill) is retired on the Source side (ADR-0057 (i) — device audio is straight channel concatenation, no layout selection). Encoding is now split across two surfaces:
   - **Encoder element selection** — node-global, on the **Hardware tab** codec map (per-codec `Use` button, [ADR-0048](../adr/0048-subprocess-isolated-codec-probe.md)/[ADR-0057](../adr/0057-split-source-pools-per-device-processing.md) (f)): which GStreamer element implements each codec (`av1`/`h264`/`opus`/`aac`). Unavailable elements are disabled with `unavailableReason`. See §Hardware tab.
   - **Per-device output settings** — codec / bitrate / fps / GOP (video) and codec / bitrate / **output sample rate** (audio) live in the **Devices tab** device editor, per virtual device (ADR-0057 (f) + [ADR-0068](../adr/0068-per-device-audio-output-sample-rate.md)). See §Devices tab for the controls. The internal audio **working rate stays a constant 48 kHz** (ADR-0057 (f)); the per-device audio sample rate is the encoder OUTPUT rate (Opus pinned 48000, ADR-0051/0068).

5. **RTSP** — `port` (numeric, default `8554`), `mountPoint` (text, pattern hint), a readonly **RTSP URL** preview with a copy-to-clipboard button, credentials mode (radio). The schema preview tracks the Secure transport (TLS) toggle ([ADR-0055](../adr/0055-unified-secure-mode-receiver-toggle-and-sourcelink-redesign.md)): `rtsps://<bindAddress>:<port><mountPoint>` when `tls != null` (toggle ON), `rtsp://...` otherwise. The operator does not edit the scheme manually — it derives from secure-mode, like on the Receiver.

6. **Secure transport (TLS)** — Phase 7 W7.5 ([ADR-0054](../adr/0054-https-toggle-admin-app-generated-self-signed-cert.md) amends [ADR-0037](../adr/0037-tls-for-http-ws-rtsp-surfaces.md)). The section is rendered after Listener (system/advanced transport, like RTSP).
   - **HTTPS toggle** — `Enable HTTPS / WSS / RTSPS` checkbox + info icon. ON ⇒ admin UI + Source API over HTTPS, runtime-status WS over WSS, RTSP mount over RTSPS (all on the same ports, no plaintext fallback and no dual-listen). OFF ⇒ plaintext HTTP/WS/RTSP (behavior as before Phase 7, `tls: null`).
   - **Enabling → Automatic (default).** Flipping ON immediately fires `POST /api/tls/provision` ([api.md §TLS](../api.md#tls)) — the program generates a **password-less self-signed cert** (PEM cert+key under `data/certs/`, SAN = `localhost` + loopback + `listener.bindAddress`). No manual file, no env-var. The returned `TlsConfig` block lands in the form state; persistence happens through the normal config-save (the toggle itself persists nothing — see ADR-0054 §Decision 3). During generation the toggle/radio are disabled + a hint "Generating self-signed certificate…".
   - Under Automatic — a readonly **Generated certificate path** + a **Regenerate** button (a repeat `provision`, a new cert) + a persistent hint: self-signed ⇒ the browser shows a security warning until the operator trusts the cert on each viewing machine (**expected**, the gate accepts it).
   - **Advanced (`Provide my own certificate`)** — the operator-provisioned path of ADR-0037. The radio switches to manual fields: **Certificate kind** (`PFX (PKCS#12 bundle)` / `PEM (cert + key)`), **Certificate path**, **Private key path** (PEM only), **Password secret ref** (PFX only — an env-var NAME, never a raw password; PEM here is password-less). The cert-mode (auto/advanced) is local UI state, **not** persisted; the resulting `TlsConfig` is persisted. On form open the mode is heuristically classified from the loaded block (password-less PEM under the provision path ⇒ auto, otherwise advanced).
   - **Boot-only.** TLS is read once at host start (Kestrel finalizes the TLS endpoint on `WebApplication.Build`, ADR-0037 Decision 4) — a save **by itself** does not switch the transport. While TLS is enabled, a persistent warning hangs under the section: "After saving, restart **Source.Host** for HTTPS / WSS / RTSPS to take effect". There is no auto-restart (the operator controls the moment of restart, ADR-0054 §Decision 4).

7. **Test mode** — **retired by the Phase 10 rework ([ADR-0057](../adr/0057-split-source-pools-per-device-processing.md) (b)).** The global `testMode` / `TestModeConfig` toggle is gone; synthetic inputs are now **pool sources** of kind `test-video` / `test-audio` (flat `videotestsrc` / `audiotestsrc`), created in the **Sources tab** like any other source — they can be mixed with real hardware in one device. Diagnostic overlay / burst — now per-device instrumentation in the Devices tab, independent of source kind.

**Save UX:**
- The `Save` button — just PUT /api/config. On success a toast "Saved". No client-side validation, no inline markers, no error banners (see [ADR-0010](../adr/0010-no-config-validation-trust-operator.md)).
- On `config_write_locked` (runtime `starting`/`running`/`stopping`) — a disabled button with the tooltip "Cannot save while runtime is active".
- On any other error (500) — a generic toast "Save failed" + a `Check logs` link (opens a hint about `logs/logs-*.log`).

## Sources tab (Phase 10)

> [ADR-0042](../adr/0042-multi-source-capture-pool.md) + [ADR-0057](../adr/0057-split-source-pools-per-device-processing.md) (a). Replaces the old single Video/Audio **Capture** tab. CRUD over the split pools `videoSources[]` / `audioSources[]` — the operator defines N addressable inputs **before** devices.

- **List of pool sources** — each row: `{name} · {kind}` + brief addressing (deviceId / URL / monitor index) + a runnable indicator (per-source `CheckSourceRunnability`: green = capture-config complete, gray = "not yet configured"). Add / Edit / Delete. `id` — stable, auto-generated on Add (pattern `^[a-zA-Z0-9_-]{1,32}$`), shown read-only (referenced by device cells / mic ids).
- **Add / Edit** opens the **per-source editor** — addressing + format controls from §2 (video source editor: kind dropdown → local/ipcamera/desktop block + format) and §3 (mic source editor) above. Reuse of the same per-kind addressing logic from Phase 8/9 — kind mirrors `VideoSourceKind` (`local-capture`/`ipcamera`/`desktop`/`test-video`) plus audio `mic`/`test-audio` ([ADR-0057](../adr/0057-split-source-pools-per-device-processing.md) (a)).
- **Processing — NOT per-source.** Timestamp overlay / face blur / voice anonymization / audio burst moved to the **device output** ([ADR-0057](../adr/0057-split-source-pools-per-device-processing.md) (c), `devices[].processing.*`) — their controls are in the **Devices tab** device editor, not in the per-source editor. One source can feed blurred and un-blurred devices simultaneously; privacy is a property of the device output, not the source.
- **Delete guard** — deleting a source referenced by a device cell/mic leaves that device not-runnable (`view_source_unresolved` on mount) — the UI warns but does not block (ADR-0010 trust-operator; full-document save).
- The pool is written to `sources[]` via the normal full-document `PUT /api/config`; read back via `GET /api/sources` ([api.md §Sources & Devices](../api.md#sources--devices)).

## Devices tab (Phase 10)

> [ADR-0043](../adr/0043-inprocess-raw-fanout-composition.md)/[ADR-0044](../adr/0044-multi-mount-rtsp-virtual-devices.md). CRUD over `devices[]` (≤8). Each device composes pool sources and is published on its own RTSP mount `/devices/<name>`.

- **List of devices** — each row: `{name}` + a **layout badge** (computed from the number of video sources — **hidden for an audio-only device**, [ADR-0058](../adr/0058-audio-only-virtual-device.md)) + a **runnable badge** (from `GET /api/devices` → `runnable` / `missingFields`; red with a tooltip of dotted reasons when not-runnable) + video/audio badges (video badges only when `videoSourceIds.length > 0`, audio badges only when `audioSourceIds.length > 0`) + a **mount-URL preview** (`rtsp(s)://<bindAddress>:<port>/devices/<name>` — scheme follows the Secure-transport toggle, like the RTSP section) + copy-to-clipboard. Add / Edit / Delete + a **Preview** button.
- **Device editor** (ordered-source-ids shape, ADR-0057 (e); `layout`/`cells`/`quadrant` pickers removed — layout computed from count):
  - **Name** — text (mount segment, pattern `^[a-zA-Z0-9._-]{1,32}$` — a dot is allowed, e.g. `media.amp`). Duplicate → `device_mount_conflict` on mount.
  - **Video sources** — an ordered add/remove list over the video-kind `videoSources[]` pool, writes `devices[].videoSourceIds[]` (0..4; index = quadrant, layout drawn automatically from count). **Video output settings** (codec / bitrate / fps / GOP, `devices[].video`) + canvas `output.width`×`height` + the **video-section badges / blur(face) / overlay controls** are shown **only when `videoSourceIds.length > 0`** — with 0 video the whole video section is hidden (audio-only device).
  - **Audio sources** — an ordered add/remove list over `audioSources[]` (mics + test-audio), writes `devices[].audioSourceIds[]` (0..N) + per-device `devices[].audio` (`codec` / `bitrateKbps` / `sampleRate`) + a voice-anon control. **Codec** — inline AAC/Opus radio. **Output sample rate** (in the audio-output gear modal, [ADR-0068](../adr/0068-per-device-audio-output-sample-rate.md)) — a dropdown of presets `[48000, 44100, 32000, 22050, 16000, 8000]` Hz, editable for AAC; **locked at 48000 for Opus** + a ⓘ icon-hint (RTP/CMAF clock fixed, [ADR-0051](../adr/0051-opus-encoder-output-pinned-48khz.md)). The internal working rate is always 48 kHz — this is the encoder's OUTPUT rate. **Track-plan hint:** the resulting `1×C` tracks (≤4 ch/track) from the sum of channels in add-order — e.g. "4 stereo → 8 channels → 2 tracks × 4 ch" (straight concatenation, no layout/cyclic-fill).
  - **Commit guard:** Save is available when `videoSourceIds.length > 0 || audioSourceIds.length > 0` (floor ≥1 of {video, audio}, ADR-0058). With 0 video + ≥1 audio a hint "Audio-only device — no video tracks" is shown; with ≥1 video + 0 audio — "Video-only device — no audio tracks" (symmetrically).
- **Preview modal** — for a device with video: MJPEG `<img src="/api/devices/<name>/preview">` + a levels meter. **For an audio-only device (0 video) = a levels-only modal**: `DevicePreviewImage` is NOT mounted (the preview endpoint would return 409 `device_video_absent`), only `LevelsMeter` is shown (polls `GET /api/devices/<name>/levels`), header "Audio-only — no video preview". Symmetry: video-only shows only the image (no levels), audio-only — only levels.
- Devices are written to `devices[]` via full-document `PUT /api/config`; read back + derived mount/computedLayout/runnability via `GET /api/devices`.

## Hardware tab

Layout:

```text
┌─ Hardware ──────────────────────────────────────────────────────┐
│ Last detection: 2026-05-13 10:00:08 UTC                         │
│ [Reprobe]  [Full rebuild]                                       │
│                                                                 │
│ ── Video devices (2) ─────────────────────────────────────────  │
│  • Logitech BRIO            mf:video:0      [details ▾]         │
│  • OBS Virtual Camera       mf:video:1      [details ▾]         │
│                                                                 │
│ ── Audio devices (1) ────────────────────────────────────────── │
│  • Microphone (Realtek)     wasapi2:audio:in:0   [details ▾]    │
│                                                                 │
│ ── Codec map ─────────────────────────────────────────────────  │
│  Video AV1:   nvav1enc ✓ hw nvidia · rav1enc ✓ sw               │
│  Video H.264: nvh264enc ✓ hw · x264enc ✓ sw                     │
│  Audio Opus:  opusenc ✓                                         │
│  Audio AAC:   avenc_aac ✓                                       │
│  RTP pay:     rtpav1pay ✓ · rtph264pay ✓ · rtpopuspay ✓ · ...   │
└─────────────────────────────────────────────────────────────────┘
```

- Detection progress overlay (modal-ish, non-blocking navigation to other tabs): a bar + the current step + no cancel (detection is not cancellable in Phase 1a).
- Unavailable elements are rendered gray with a tooltip `unavailableReason`.

## Preview tab (Phase 1b)

> The tab appears only after the media plane is implemented in Phase 1b. In Phase 1a the tab is absent, since the backend returns 409 `preview_unavailable`. Architecture — see [ADR-0011](../adr/0011-shared-source-capture-refcount.md).

### Layout

```text
┌─ Preview ───────────────────────────────────────────────────────┐
│                                                                 │
│   ┌──────────────────────────────────────────────────────────┐  │
│   │                                                          │  │
│   │   <video frame, aspect = primary video source ratio>     │  │
│   │   MJPEG live stream (multipart/x-mixed-replace)          │  │
│   │                                                          │  │
│   └──────────────────────────────────────────────────────────┘  │
│                                                                 │
│   Source channels (pre-matrix):                                 │
│     L    ████████████░░░░  -8 dB                                │
│     R    ███████████████░  -3 dB                                │
│                                                                 │
│   Pipeline: open · 1 preview · 2 RTSP clients                   │
└─────────────────────────────────────────────────────────────────┘
```

### Behavior

- When the `PreviewPage` component mounts, the UI renders **one** `<img src="/api/capture/preview">`. The endpoint responds with a `multipart/x-mixed-replace; boundary=rzc-preview-frame` MJPEG stream — the browser updates the displayed bitmap itself as parts arrive, with no JS loop, no blob URLs, no `Image.decode()`, and no header-based session id. **The HTTP request = a lifecycle subscription** ([ADR-0021](../adr/0021-preview-mjpeg-stream.md)): opening the GET request acquires a `"preview"` handle via `ICaptureLifecycle` and brings up the producer + preview consumer pipeline if there were no listeners yet; closing the connection (tab close, navigation, browser quit, OS kill) is seen by Kestrel as `RequestAborted` and disposes the handle.
- In parallel the UI runs a `GET /api/capture/levels` polling loop, 10 Hz (100 ms interval), a **pure read** without a header or acquire — the producer pipeline is held in parallel by the open MJPEG stream. Response JSON `{sourceChannelCount, channels[{index, label, peak, rms}]}`. **Levels are taken on the source's physical channels, before the AudioLayout matrix fill.** The server tunes the `level` element for transient capture: `interval=50ms peak-ttl=300ms peak-falloff=40dB/s` — short claps (≤ 50 ms) are guaranteed to be caught by the 100 ms client polling. Each channel — a horizontal bar (gradient green → yellow → red, peak hold with decay 0.96 per 100 ms).
- Force-close paths: `POST /api/runtime/stop` and `RtspServerHost.OnConfigChanged` cancel all active MJPEG connections via `PreviewConnectionRegistry.CancelAllAsync` before `ICaptureLifecycle.ForceCloseAsync`. On the client the `<img>` gets an abort, the React unmount on navigation removes the element from the DOM — the next mount opens a new stream and re-acquires the handle.
- On leaving the tab → connection closes → handle is disposed → the package refcount decrements; at 0 → the standard 15 s producer grace timer ([ADR-0011](../adr/0011-shared-source-capture-refcount.md)), then hardware closes.
- Status line at the bottom: `pipeline · {N} preview · {M} RTSP clients` — taken from `GET /api/capture/status` (every 2 s, a separate query).
- If the server returns 503 `preview_unavailable` (pipeline mid-open before the first frame) — the preview window shows "Waiting…"; on the next 100 ms tick levels recover automatically, the MJPEG stream starts delivering parts as soon as the producer emits the first JPEG.
- If the server returns 503 / 5xx — a short retry with exp backoff, banner "Preview unavailable, reconnecting…".

### The "hardware is open" contract

The UI has **no** explicit "Start" button for capture. Opening happens automatically on entering the Preview tab (the first poll triggers the lifecycle). Closing — on leaving the tab after a 15 s grace (if there are no RTSP clients; see [ADR-0011](../adr/0011-shared-source-capture-refcount.md)). This is a deliberate UX: the operator "looks and forgets", without managing state.

## Error UX

- API error → a toast in the top-right corner: `code` + `message`. Click → a detail panel with the `details` JSON.
- WebSocket disconnect → a header badge "reconnecting…", auto-retry with exp backoff.
- 503 `readyz` not_ready on load → a splash "Source is starting up (hardware detection)…"; after 1 s a repeat health check.

## Style

- **No generic-AI style.** Use the skill `frontend-design:frontend-design` when implementing.
- Color scheme: dual-theme (dark + light) is implemented — tokens in `clients/shared/tokens.css` (single source, `[data-theme]`-keyed: dark accent sky-400, light accent violet-600), runtime in `clients/shared/ThemeProvider.tsx`, a ☀️/🌙 toggle in the right slot of the header, a FOUC-guard inline script in `index.html` (stored `rzc-theme` → otherwise OS `prefers-color-scheme`). Spec: `docs/superpowers/specs/2026-06-05-theme-system-source-admin-design.md`. High contrast for state badges.
- No emoji in the UI (TDD invariant: emoji are not used unless explicitly requested).

## Stack

- React 19 + TypeScript strict, Vite 7 dev server.
- Routing: `react-router` (minimal — 2 tabs).
- State: TanStack Query for server state (config, catalog, status). Local state — `useState`/Zustand if it grows.
- Forms: `react-hook-form` + zod schemas, generated from the same contracts as the Contracts project (plan: a shared TS schema file, generated from C# DTOs via `JsonSchema.NET` in a build step — a mid-Phase-1a detail).

## See also

- [api.md](api.md) — the endpoints called from the UI.
- [contracts.md](contracts.md) — DTOs, the config shape.
- [hardware-detection.md](hardware-detection.md) — what the progress in the detection overlay is.
- [runtime-states.md](runtime-states.md) — which states have which colors.
