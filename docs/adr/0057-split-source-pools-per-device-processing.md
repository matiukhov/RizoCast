# 0057. Split source pools, test sources as pool kinds, per-device processing

- Date: 2026-06-10
- Status: Accepted (Phase 10 rework; operator gate 2026-06-13) (Amended by 0058)

## Context

Phase 10 (virtual devices) was implemented through W10.6 on the model ratified in [ADR-0042](0042-multi-source-capture-pool.md)/[ADR-0043](0043-inprocess-raw-fanout-composition.md)/[ADR-0044](0044-multi-mount-rtsp-virtual-devices.md): a single mixed `sources[]` pool (`PoolSource`, one `SourceKind` enum spanning video and audio kinds), `VirtualDevice` with explicit `layout` + `cells[]` quadrant bindings, a per-device `EncoderPreset` (`av1-opus` | `h264-aac`), and processing (face blur [ADR-0035](0035-source-confidentiality-face-blur.md), voice anonymization [ADR-0036](0036-source-audio-privacy-voice-anonymization.md), instrumentation overlay/burst [ADR-0056](0056-burst-mix-bridge-eliminate-av-skew.md)) still configured **globally** and inserted **pre-tee in each producer**, with a node-global `testMode` switching the whole node to synthetic sources.

Before F2 gate ratification the operator restructured the model (design spec [2026-06-10-source-pool-split-design.md](../superpowers/specs/2026-06-10-source-pool-split-design.md) — the ratified source of truth for this ADR). The drivers:

- A mixed pool forces every consumer (device editor pickers, runnability, producers) to re-discriminate video vs audio kinds; the two sets never overlap, so one enum buys nothing and costs a filter at every read site.
- Node-global `testMode` is all-or-nothing: it cannot mix one synthetic source with real hardware in one device, cannot host two differently-shaped test feeds, and forces test-mode special cases into the gating of all three processing bridges (blur skipped in test mode, voice-anon applied even in test mode, burst real-hardware-only).
- Producer-level processing is per-source, but the operator's privacy intent is per-output: with N sources feeding M devices, "blur this device's stream" is inexpressible, and blurring a desktop source at native monitor resolution is not realtime (the Phase 9 restriction recorded in [ADR-0040](0040-windows-screen-capture-element-and-addressing.md) consequences).
- `layout` + `cells[].quadrant` duplicate information (count + order already determine the grid) and create structural error classes (duplicate quadrant, out-of-range) that cannot exist in an ordered list.
- `EncoderPreset` couples video and audio codec choices for no architectural reason — RTSP carries any of the four combinations.
- Hand-typed source `id`/`name` invite typos and drift from the hardware map; the hardware map already knows the display names.

Greenfield rules apply throughout ([ADR-0005](0005-no-backward-compatibility-during-greenfield.md)): every old shape named below is deleted outright — no migration, no aliases, no fallback parsers.

### Alternatives considered

- **Keep one `sources[]` with the existing `SourceKind` discriminator.** Rejected — every consumer filters by video-vs-audio anyway; two pools make the split structural and let the two enums be independently closed.
- **Keep global `testMode` alongside test pool kinds.** Rejected — two ways to get synthetic media is a permanent double-read (§no-backward-compatibility); test sources as pool kinds subsume every test-mode capability and add mixing.
- **Per-source processing config (move blur/voice-anon onto `PoolSource`).** Rejected — privacy intent is per-output: the same camera must be able to feed a blurred public device and an unblurred internal device simultaneously. Per-source placement also keeps the desktop-blur cost at native monitor resolution.
- **Keep `layout`/`cells[]` but compute defaults.** Rejected — a computed-with-override field is a validation surface this project refuses ([ADR-0010](0010-no-config-validation-trust-operator.md)); the ordered list expresses everything the operator can mean for a ≤4-quadrant grid.
- **Server-side duplicate-hardware validation.** Rejected — [ADR-0010](0010-no-config-validation-trust-operator.md) stands: the server trusts the operator; the UI enforces uniqueness by construction (the add-picker simply does not offer hardware already in the pool).

## Decision

### (a) Two pools: `videoSources[]` + `audioSources[]` replace `sources[]`

`SourceConfig.Sources` (`PoolSource[]`) is deleted and replaced by **two** top-level pools:

- `videoSources[]` — `VideoPoolSource`, `kind` ∈ closed enum `VideoSourceKind` = `local-capture | ipcamera | desktop | test-video`;
- `audioSources[]` — `AudioPoolSource`, `kind` ∈ closed enum `AudioSourceKind` = `mic | test-audio`.

The single `SourceKind` enum is deleted. Addressing per real kind is unchanged from [ADR-0042](0042-multi-source-capture-pool.md): `local-capture`/`ipcamera`/`desktop` reuse the [ADR-0038](0038-generalized-video-sourcetype-taxonomy.md)/[ADR-0039](0039-ip-camera-ingest-dual-mode.md)/[ADR-0040](0040-windows-screen-capture-element-and-addressing.md) addressing; `mic` is an audio `deviceId` + capture format on the native-capture/working-rate path ([ADR-0053](0053-source-native-audio-capture-working-rate.md)). `mic` gains an editable audio profile (sampleRate/channelCount/format chosen from the device capability list; seeding picks the device default). `SourcePoolRegistry` resolves against two pools (`ResolveVideo`/`ResolveAudio`); ids are unique within their own pool. Rationale: the video and audio kind sets are disjoint and every consumer is side-specific — the structural split removes a discriminator filter from every read site and lets device pickers offer exactly the right pool.

### (b) Global `testMode` deleted; test sources are first-class pool kinds

`TestModeConfig` and the node-global `testMode` toggle are deleted. Synthetic media becomes two ordinary pool kinds:

- `test-video` carries its own profile — `testVideo.video` (`VideoFormat`: width/height/frameRate); UI reuses the presets-only test-profile dropdown (`testProfiles.ts`), video part only;
- `test-audio` carries `testAudio.channelCount`; synthesized at the working rate, exactly like today's test-mode audio.

Multiple test sources may coexist, freely mixed with real sources inside one device. Test kinds are **always runnable** (no hardware required). Their producers are plain `videotestsrc`/`audiotestsrc` bins emitting a **clean** pattern (clean video pattern / routing-tone audio) — the old test-mode-native `timeoverlay`/burst injection is deleted; diagnostics are now device-level instrumentation (Decision c). Rationale: pool kinds subsume every capability of global test mode and add per-source shape + real/synthetic mixing; deleting the global toggle also deletes every test-mode special case from processing gating (Decision c) and from runnability.

### (c) Processing moves to the device output (post-composition, pre-encode)

Global `confidentiality`, `audioPrivacy`, and `instrumentation` leave `SourceConfig`; `VirtualDevice` gains `processing { confidentiality?, audioPrivacy?, instrumentation? }` (all optional; `null`/absent = off; shapes are today's `ConfidentialityConfig`/`AudioPrivacyConfig`/instrumentation overlay+burst). The three existing managed bridges are **reused unchanged in their DSP/CV mechanics and buffer discipline** (fresh `Gst.Buffer`, no in-place mutation, PTS rules per their ADRs) — only the **insertion point** changes, from the producer pre-tee head to the device composition pipeline ([ADR-0043](0043-inprocess-raw-fanout-composition.md)):

- **Video order:** `compositor → FaceBlurBridge (ADR-0035) → timeoverlay/clockoverlay → device encoder`. Blur runs once per device on the composited canvas; the overlay is applied **after** blur so timestamps are never blurred.
- **Audio order:** per-track on the device's concatenated ≤4-ch `1×C` tracks (ADR-0043 chunking): `track → VoiceAnonymizerBridge (ADR-0036) → device encoder`, with the `BurstMixBridge` (ADR-0056) inserted between voice-anon and the encoder **in track 0 only** (one diagnostic burst per device, not per track).

Explicit invariant changes (consequences of the move):

- The "face blur unavailable for desktop sources" restriction ([ADR-0040](0040-windows-screen-capture-element-and-addressing.md) consequences) is **lifted** — blur cost is now bounded by the device output canvas, not native monitor resolution.
- All test-mode gating special cases are **deleted**: "blur skipped in test mode" (ADR-0035), "voice-anon applies even in test mode" (ADR-0036), "burst only when not test mode" (ADR-0056). Processing is source-kind-agnostic; instrumentation applies per device regardless of source kinds.
- One source can simultaneously feed a blurred device and an unblurred device. **Privacy is a property of the device output, not of the source.**
- The ADR-0035/0036 statements "levels/preview reflect the anonymized signal" re-anchor to the device: device preview/levels reflect the processed device output (Decision d).

### (d) Per-source preview/levels deleted; preview/levels are device-scoped

The global `GET /capture/preview` and `GET /capture/levels` endpoints (and their per-source `sourceId`-query Phase 10 forms) are **deleted**. Replacements, served by `DeviceEndpoints`:

- `GET /api/devices/<name>/preview` — MJPEG ([ADR-0021](0021-preview-mjpeg-stream.md) mechanics) of the composited, **processed** device output (post-blur/overlay, pre-encode);
- `GET /api/devices/<name>/levels` — levels of the device's concatenated audio (bar count = sum of channel counts of its audio sources), measured **after** voice-anon/burst.

Both gate on device runnability: not runnable → 409 `device_not_runnable`. Rationale: with processing per device there is no meaningful per-source picture to show — what the operator needs to verify is the device output that RTSP clients will receive; source identification in the UI is by hardware-map names (Decision g), not by thumbnails.

### (e) Computed layout: ordered `videoSourceIds[]` replaces `layout` + `cells[]`

`VirtualDevice.layout` (`ViewLayout` enum) and `cells[]` (`DeviceCell` with `quadrant`) are deleted. The device carries an ordered `videoSourceIds[]` (1..4 entries); **list index = quadrant**. Layout is derived from count: 1 → 1-up, 2 → 2-up, 3–4 → 2x2 (with 3 sources the fourth quadrant stays background-black). The computed layout is surfaced read-only in the UI and in `GET /api/devices`. `audioMicSourceIds` is renamed `audioSourceIds` (it now includes `test-audio` entries; order = channel-concatenation order per ADR-0043). Runnability updates accordingly: `videoSourceIds` must be 1..4, every id must resolve in `videoSources` (else `view_source_unresolved`) and be runnable; every `audioSourceIds` entry must resolve in `audioSources` and be runnable; the duplicate-quadrant/out-of-range structural checks disappear — an ordered list cannot express them. Rationale: count + order already determine the ≤4 grid completely; the explicit `layout`/`quadrant` fields were pure redundancy plus an error surface.

### (f) Independent per-device codec settings; `EncoderPreset` deleted

`VirtualDevice` carries two independent codec blocks:

- `video { codec: av1 | h264, bitrateKbps, frameRateFps, gopSeconds }` — `frameRateFps` is an **integer** (UI presets 15/24/25/30/50/60; the pipeline builds the `N/1` caps fraction internally; fractional NTSC rates are out of scope); `gopSeconds` is the per-device encoder keyframe interval, **default 1.6** per the [ADR-0029](0029-ll-dash-setpoint-tuning.md) LL-DASH segment-cadence alignment (the UI hints that deviating affects Receiver LL-DASH latency if this mount feeds it);
- `audio { codec: opus | aac, bitrateKbps }`.

Any codec combination is valid (h264+opus, av1+aac included — RTSP carries them all). The `EncoderPreset` type (`av1-opus` | `h264-aac`) is deleted. The node-global `EncoderConfig` is reshaped to **element-per-codec**: `encoder.h264/av1/aac/opus → { element }` — the codec map still selects which GStreamer element implements each codec ([ADR-0048](0048-subprocess-isolated-codec-probe.md) probing unchanged), but global bitrate and audio sampleRate are deleted: bitrate is per-device, and audio always encodes at the 48 kHz working rate ([ADR-0051](0051-opus-encoder-output-pinned-48khz.md)/[ADR-0053](0053-source-native-audio-capture-working-rate.md)). Because this ADR deletes both `EncoderPreset` and the global `encoder.audio.sampleRate` that the [ADR-0053](0053-source-native-audio-capture-working-rate.md) working-rate formula (`workingRate = preset==Opus ? 48000 : encoder.audio.sampleRate`) referenced, that formula is **narrowed to `workingRate = 48000` unconditionally** — for both `opus` and `aac` device codecs. **[ADR-0004](0004-codecs-av1-opus-primary-h264-aac-fallback.md) is not revisited** — codec priorities and the supported codec set stand; only the configuration shape changes (preset pair → free per-device pair).

### (g) Identity rules: auto-generated `id`, hardware-map `name`, UI-enforced uniqueness

- **`id`** is internal: an auto-generated short slug assigned on add, never operator-typed, never shown in or editable from the UI. Devices reference sources by `id`; it exists because test sources have no `deviceId` and ipcamera is keyed by a long free-form URL. Unique within its own pool.
- **`name`** is never typed by the operator; it is resolved from the hardware map at add time: `local-capture`/`mic` → display name from device enumeration (`/api/capture/catalog`); `desktop` → monitor name from `/api/capture/monitors` (Phase 9 visual picker); `ipcamera` → derived from the URL (`host[:port]/path`) — the only kind where the operator types an address, but still not a name; `test-video`/`test-audio` → auto `Test video N` / `Test audio N`.
- **Duplicate hardware is forbidden — UI-enforced**: the same `deviceId` / `monitorIndex` / normalized RTSP URL cannot be added twice; the add-picker only offers hardware not already in the pool. Per [ADR-0010](0010-no-config-validation-trust-operator.md) the **server does not validate** this — a hand-edited config with duplicates is the operator's responsibility (it would open the hardware once per pool entry and likely fail loudly on exclusive access). Test sources are exempt — any number may exist.

Rationale: hand-typed identity invites typos and drift from the hardware map, which already owns the display names; auto-identity makes the pool a mirror of what the hardware map saw, not a parallel naming scheme.

### (h) First-run pool seeding from the first hardware-map build

When the config file does not exist (the current `SourceConfigDefaults.FirstRun` path), the pool is seeded **once**, after the **first** hardware-map build completes: every enumerated camera → a `videoSources` entry (`local-capture`, default/best format from its capability list); every enumerated microphone → an `audioSources` entry (`mic`, device default format). Desktop, ipcamera, and test sources are never seeded. On subsequent starts the pool is **not** re-synced with hardware: missing hardware simply renders its source not-runnable (visible in the UI); add/remove is manual. Rationale: a fresh install should be usable without hand-building the pool, but the pool is operator-owned state — silent re-sync would delete or resurrect entries behind the operator's back (precedent: [ADR-0018](0018-capture-format-nullable-and-auto-seed.md) auto-seed, generalized from one format field to the whole pool, still one-shot).

### (i) `AudioOutputConfig.Layout` deleted

The `audio.layout` field (`AudioLayout` closed `NxC` enum with cyclic channel fill, [ADR-0009](0009-audio-layout-enum-with-cyclic-fill.md)) is deleted together with the per-source preview/levels surface that consumed it (Decision d). Device audio is straight channel concatenation chunked into ≤4-ch `1×C` tracks per [ADR-0043](0043-inprocess-raw-fanout-composition.md) — no layout selection, no cyclic fill anywhere on the Source. ADR-0009 thereby loses its last Source-side consumer; the cyclic-fill mechanic is not carried forward.

## Consequences

- **Producers get simpler; device pipelines get heavier.** Per-source producers lose all bridge insertion (blur/voice-anon/burst) and all test-mode branching; they gain two trivial testsrc kinds. The device composition pipeline ([ADR-0043](0043-inprocess-raw-fanout-composition.md)) gains post-compositor blur+overlay, per-track voice-anon, track-0 burst, and a per-device encoder built from `video`/`audio` codec settings (element from the global codec map). Compositor pins `frameRateFps` (`N/1`) and the canvas size; quadrant geometry derives from list order.
- **Bridge cost scales with devices, not sources.** Blur runs once per device on the output canvas (bounded W×H — this is what lifts the desktop restriction); voice-anon runs once per audio track per device. A source feeding M blurred devices is blurred M times — accepted: privacy is per-output by design, and M ≤ 8 devices.
- **Contract ripple** (one PR-set per the doc-maintenance protocol): `RizoCast.Contracts` — `PoolSource` → `VideoPoolSource`/`AudioPoolSource`, `SourceKind` → `VideoSourceKind`/`AudioSourceKind`, `TestModeConfig`/`EncoderPreset`/`AudioOutputConfig.Layout`/global processing configs deleted, `VirtualDevice` reshaped, runnability extensions rewritten, `SourcePoolApi` DTOs reshaped (`GET /api/sources` returns `{ videoSources, audioSources }`); `docs/contracts.md` + `docs/api.md` + `docs/error-catalog.md` + `docs/ux/source-admin.md` sync in the same PRs; CLAUDE.md invariants (test-mode paragraph, blur/voice-anon/burst anchoring, desktop-blur restriction) flip on phase close together with `Status: Proposed → Accepted` (precedent ADR-0035/0036/0038/0040).
- **Admin UI restructure:** `admin/sources` becomes two pool lists with a hardware add-picker (no name/id inputs, no per-source preview, no processing/test-mode blocks — the whole `SourceProcessingSection` leaves the page); `admin/devices` gains the Processing section (presets from `privacyPresets.ts`, voice α scaling resolved against the device audio working rate), the computed-layout display, fps/GOP/codec controls, and the device preview/levels.
- **Error surface shrinks and shifts:** duplicate-quadrant/out-of-range tokens disappear; `view_source_unresolved`/`device_not_runnable` semantics persist over the renamed lists; `device_not_runnable` now also gates the device preview/levels endpoints. Any error-catalog token details that reference `audioMicSourceIds` must be renamed to `audioSourceIds` during the docs-sync wave (Decision e).
- **Receiver untouched.** It consumes device RTSP mounts as before; recording/DASH mechanics, TLS, auth are out of scope (spec §Out of scope).
- **No re-sync, no validation added.** Pool/hardware drift is surfaced as not-runnable, never auto-corrected; duplicate-hardware and codec-combination sanity stay UI-side per [ADR-0010](0010-no-config-validation-trust-operator.md).

## Supersedes / amends

- **Amends the application point of [ADR-0035](0035-source-confidentiality-face-blur.md), [ADR-0036](0036-source-audio-privacy-voice-anonymization.md), [ADR-0056](0056-burst-mix-bridge-eliminate-av-skew.md):** the bridges move from the producer pre-tee head to the device composition pipeline (Decision c). Their DSP/CV decisions — YuNet/Haar mechanics and buffer discipline (0035), randomized McAdams parameters (0036), verbatim-PTS sum-in-place-free burst mix (0056) — remain in force verbatim. Their Status lines gain an `Amended by 0057 (application point)` note; bodies are not edited (append-only).
- **Deletes the global test-mode model:** the node-global `testMode` (and with it the ADR-0023-adjacent test-mode producer behavior — synthetic appsrc with native overlay/burst) and the test-mode special cases in the 0035/0036/0056 gating are removed (Decision b/c).
- **Amends the working-rate formula of [ADR-0053](0053-source-native-audio-capture-working-rate.md) (narrowed to a constant 48 kHz):** with `EncoderPreset` and global `encoder.audio.sampleRate` deleted (Decision f), `workingRate = 48000` unconditionally for both device audio codecs; ADR-0053's capture/normalization mechanics are unchanged.
- **Replaces the `EncoderPreset` configuration shape** (Decision f). [ADR-0004](0004-codecs-av1-opus-primary-h264-aac-fallback.md) is unchanged in substance — codec priorities and the supported set stand; only the config shape (coupled preset pair → independent per-device codec fields + element-per-codec global map) changes.
- **Lifts the desktop-blur restriction** noted in [ADR-0040](0040-windows-screen-capture-element-and-addressing.md)'s consequences (Decision c): blur now operates on the device output canvas, so native-resolution cost no longer applies. ADR-0040's own decisions (element choice, monitor addressing) are untouched.
- **Retires the Source-side use of [ADR-0009](0009-audio-layout-enum-with-cyclic-fill.md)** (Decision i): `AudioOutputConfig.Layout` and cyclic fill are deleted with the per-source levels surface that consumed them; device audio concatenation per [ADR-0043](0043-inprocess-raw-fanout-composition.md) is the only audio shaping.
- **Builds on [ADR-0042](0042-multi-source-capture-pool.md)/[ADR-0043](0043-inprocess-raw-fanout-composition.md)/[ADR-0044](0044-multi-mount-rtsp-virtual-devices.md)** (all still Proposed, same Phase 10): per-source producers, refcount-by-`sourceId`, raw fan-out, composition, multi-mount and failure-cascade semantics are unchanged; this ADR reshapes the pool/device **contracts** and relocates processing on top of them.

## References

- Design spec (source of truth): [2026-06-10-source-pool-split-design.md](../superpowers/specs/2026-06-10-source-pool-split-design.md).
- Phase docs: [docs/phases/phase-10.md](../phases/phase-10.md) + [phase-10-plan.md](../phases/phase-10-plan.md).
- [ADR-0042](0042-multi-source-capture-pool.md) / [ADR-0043](0043-inprocess-raw-fanout-composition.md) / [ADR-0044](0044-multi-mount-rtsp-virtual-devices.md) — Phase 10 base model this ADR reshapes.
- [ADR-0035](0035-source-confidentiality-face-blur.md) / [ADR-0036](0036-source-audio-privacy-voice-anonymization.md) / [ADR-0056](0056-burst-mix-bridge-eliminate-av-skew.md) — bridges relocated by Decision c.
- [ADR-0040](0040-windows-screen-capture-element-and-addressing.md) — desktop source; blur restriction lifted.
- [ADR-0004](0004-codecs-av1-opus-primary-h264-aac-fallback.md) — codec priorities (unchanged); [ADR-0029](0029-ll-dash-setpoint-tuning.md) — 1.6 s GOP default; [ADR-0048](0048-subprocess-isolated-codec-probe.md) — codec map / element probing; [ADR-0051](0051-opus-encoder-output-pinned-48khz.md) / [ADR-0053](0053-source-native-audio-capture-working-rate.md) — 48 kHz working-rate audio encode.
- [ADR-0009](0009-audio-layout-enum-with-cyclic-fill.md) — `AudioLayout` cyclic fill, retired on the Source side by Decision i.
- [ADR-0010](0010-no-config-validation-trust-operator.md) — no server validation (duplicate-hardware uniqueness is UI-enforced); [ADR-0018](0018-capture-format-nullable-and-auto-seed.md) — one-shot auto-seed precedent for Decision h.
- [ADR-0021](0021-preview-mjpeg-stream.md) — MJPEG preview mechanics, reused by device preview; [ADR-0005](0005-no-backward-compatibility-during-greenfield.md) — greenfield deletion discipline.
