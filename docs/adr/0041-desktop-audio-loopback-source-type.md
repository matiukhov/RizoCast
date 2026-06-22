# 0041. Desktop-audio loopback as a first-class audio `SourceType`

- Date: 2026-06-09
- Status: **Rejected** (2026-06-09 — see §Decision reversal)

## Decision reversal (2026-06-09)

**This ADR was rejected by the operator on 2026-06-09, during Phase 9 implementation (before the gate).** Decision: a desktop / screen-capture session does **not** get a separate desktop-audio loopback source — audio for screen-share is taken from an **ordinary capture device** (the normal mic/line-in path, `AudioCaptureConfig.DeviceId`, [ADR-0053](0053-source-native-audio-capture-working-rate.md)), as in any other session. The `AudioSourceType` discriminator is **not shipped** at all: `AudioCaptureConfig` carries only `DeviceId` + `Format`. The desktop-audio code (enum, `AudioDesktopConfig`, the `wasapi2src loopback` branch of `CreateAudio`, `EnumerateDesktopAudioLoopbackAsync`, the runnability branch, the UI selector) is fully removed — builds green.

Consequence for the invariant: **the un-filter of loopback shadow-sources never landed**. Ordinary mic enumeration still drops `wasapi2.device.loopback=TRUE` (Speakers do not flow into the mic list), so **the [ADR-0017](0017-hardware-map-schema-versioning.md) §Context invariant remains untouched** — there is no separate desktop-audio enumerate path, no schema bump was done and none is needed.

Desktop **video** ([ADR-0040](0040-windows-screen-capture-element-and-addressing.md), `SourceType.Desktop`, `d3d11screencapturesrc`) is **kept** in Phase 9 — only the audio companion was rejected.

The original Context/Decision text below is preserved as-is (it records what was considered), but the Status above is authoritative.

## Context

Phase 9 adds a desktop / screen capture video source ([ADR-0040](0040-windows-screen-capture-element-and-addressing.md)). The natural companion screen-share case is **capturing system / desktop audio** (the sound of what is playing on the machine: a video being played, a call, music), not a microphone. Today Source can capture only a **microphone** — `VideoCaptureConfig` carries a `SourceType` discriminator ([ADR-0038](0038-generalized-video-sourcetype-taxonomy.md)), but **the audio side has no discriminator at all** (Phase 8 did not touch audio): `AudioCaptureConfig.DeviceId` always points at a capture device (microphone) captured natively ([ADR-0053](0053-source-native-audio-capture-working-rate.md)).

Technical findings (details + property reference — [docs/phases/phase-9-plan.md](../phases/phase-9-plan.md)):

- **Desktop audio = loopback of a render device.** WASAPI captures system sound by opening an **OUTPUT** (render) endpoint in loopback mode, not an input. `wasapi2src loopback=true` does exactly this; `low-latency=true` is documented as "Always safe to enable".
- **The catalog today hides loopback shadow-sources.** `GstDeviceEnumerator` deliberately **filters** `wasapi2.device.loopback=TRUE` shadow-sources so that Speakers/render endpoints do not leak into the microphone list — this is an **epoch invariant of [ADR-0017](0017-hardware-map-schema-versioning.md)** (§Context: render endpoints as `Audio/Sink` are excluded; the seeder must never pick Speakers as the default microphone — that ADR describes exactly the bug "`wasapi2src` tries to open Speakers as capture → `Failed to open device` → RTSP connect/disconnect loop"). This invariant itself **remains in force** for the ordinary mic list.

### Alternatives considered

- **Un-filter loopback shadow-sources globally** (return them to the common mic list). Categorically rejected: it breaks the [ADR-0017](0017-hardware-map-schema-versioning.md) §Context invariant — Speakers leak into the mic list again, the seeder can again pick a render endpoint as the default microphone → exactly the connect/disconnect-loop bug for which the filter and schema bump were introduced. Loopback sources are visible **only** under the explicit `desktop-audio` kind, not in the ordinary mic list.
- **Sniff-by-name** ("if device.id contains loopback → desktop-audio"). Rejected for the same reason [ADR-0038](0038-generalized-video-sourcetype-taxonomy.md) rejected sniff-by-shape for video: an implicit discriminator based on a string is fragile and opaque; the source type is an operator decision, its place is a typed field.
- **A separate element / separate config type outside the `SourceType` pattern.** Rejected: it would duplicate the discriminator mechanics already polished on the video side ([ADR-0038](0038-generalized-video-sourcetype-taxonomy.md)). The audio side must **mirror** the video side — one pattern, one mental contract.

## Decision

1. **Desktop / system audio capture is admitted as a first-class audio `SourceType = desktop-audio`**, captured via **`wasapi2src loopback=true low-latency=true`** (loopback opens an OUTPUT render device instead of a mic input). This is the **first** audio `SourceType` discriminator — Phase 8 did not touch audio.

2. **Closed enum `AudioSourceType { device, desktop-audio }`** on `AudioCaptureConfig`, mirroring the video side ([ADR-0038](0038-generalized-video-sourcetype-taxonomy.md)). **`device` is the default** (microphone via deviceId, existing behaviour [ADR-0053](0053-source-native-audio-capture-working-rate.md)) — configs without the field deserialize unchanged. `desktop-audio` branches the addressing before reading the mic deviceId, like `ipcamera`/`desktop` on the video side.

3. **Loopback shadow-sources are un-filtered ONLY under the `desktop-audio` kind.** The catalog gains a separate enumerate path / flag that **includes** `wasapi2.device.loopback=TRUE` shadow-sources — but **only** when the operator selects `desktop-audio`. In the ordinary mic list (`SourceType=device`) they stay excluded. **The [ADR-0017](0017-hardware-map-schema-versioning.md) §Context invariant is preserved verbatim:** Speakers do not appear as a selectable mic, the seeder never picks a loopback source as the default microphone.

4. **`device`-targeting of loopback:** `device` left NULL → loopback of the default render endpoint; **or** set from the `device.id` (`IMMDevice::GetId`) of an un-filtered loopback shadow-source, when the operator selected the specific speakers of a specific monitor. (Consistent with control-vs-media-plane: the device.id comes from an enumerated shadow-source, it is not hard-coded.)

## Consequences

- **The first audio `SourceType`** — the audio side of the discriminator is established for the first time, symmetric to the video side. Every future audio source = a new enum case + a new switch arm (the closed enum keeps exhaustiveness, as on the video side [ADR-0038](0038-generalized-video-sourcetype-taxonomy.md)).
- **The [ADR-0017](0017-hardware-map-schema-versioning.md) invariant is not violated** — this is the central guarantee of this ADR: the filter of loopback shadow-sources from the mic list stays; the un-filter lives **only** under the `desktop-audio` enumerate path. The semantics of the ordinary mic list do not change → **a schema bump of [ADR-0017](0017-hardware-map-schema-versioning.md) is not required**, provided desktop-audio shadow-sources are listed by a separate query and not folded into the persisted `audio.devices` bucket of `hardware-map.json` (if the implementation decides to persist them in the common bucket — that is an "audio/video device filter change" per the bump policy [ADR-0017](0017-hardware-map-schema-versioning.md) §Bump policy → a bump is mandatory; the decision is fixed in the implementation PR).
- **`device` default ⇒ no backward-compat hedging.** Configs without `AudioSourceType` deserialize as `device` — this is the **default of a new field**, not a legacy alias/migration (§No backward-compatibility code is honoured — there is no "old schema" parsing branch, simply an absent field = the enum default).
- **The raw audio path is reused.** `wasapi2src` loopback emits ordinary PCM → the existing native capture → real `audioresample` → the F32LE/working-rate path ([ADR-0053](0053-source-native-audio-capture-working-rate.md)) applies unchanged; levels/preview/voice-anon ([ADR-0036](0036-source-audio-privacy-voice-anonymization.md))/RTSP/recording/DASH work as usual.
- **Runnability** ([ADR-0026](0026-optional-substream-chains-and-per-substream-runnability.md)) for `desktop-audio` requires a valid loopback target (NULL = default render is OK) + encoder; the mic deviceId is not read. The audio chain is optional as before (≥1 of video/audio is required).
- **Docs sync (in implementation PRs, not in this ADR):** [docs/contracts.md](../contracts.md) (`AudioSourceType` enum + field on `AudioCaptureConfig` + `contracts.ts` mirror), [docs/hardware-detection.md](../hardware-detection.md) (a note "loopback shadow-sources are listed only under desktop-audio, the mic list still excludes them — the ADR-0017 invariant"), [docs/api.md](../api.md) (the desktop-audio enumerate path / catalog flag), [docs/ux/source-admin.md](../ux/source-admin.md) (audio source-type selector + loopback-target dropdown under desktop-audio). The DTO in `RizoCast.Contracts` + `docs/contracts.md` are synchronized in one PR (§Doc maintenance protocol). The CLAUDE.md §capture-pipeline invariant note (sanctioned change — desktop-audio SourceType + inverted loopback filter) — **at phase close** together with the change `Status: Proposed → Accepted` (the ADR-0035/0036/0038 precedent).
- **Bundle — unchanged.** `wasapi2src` (`gstwasapi2.dll`) is already whitelisted for mic capture ([ADR-0053](0053-source-native-audio-capture-working-rate.md)); loopback is the same element with a different property, no new DLLs.

## Property reference

`wasapi2src` (verbatim, <https://gstreamer.freedesktop.org/documentation/wasapi2/wasapi2src.html>, fetched 2026-05-30):

| Property | Type | Default | Purpose |
| --- | --- | --- | --- |
| `loopback` | gboolean | `false` | Open a render device for loopback recording (system sound). |
| `low-latency` | gboolean | `false` | "Always safe to enable". |
| `device` | gchararray | NULL | `IMMDevice::GetId`; NULL = default endpoint. |
| `exclusive` | gboolean | — | Exclusive-mode capture. |
| `continue-on-error` | gboolean | — | Do not fail on recoverable device errors. |

## References

- [docs/phases/phase-9.md](../phases/phase-9.md) + [docs/phases/phase-9-plan.md](../phases/phase-9-plan.md) — phase log (scope/gate) and detailed plan (how-to + `wasapi2src loopback` research references).
- [ADR-0017](0017-hardware-map-schema-versioning.md) — the loopback shadow-source skip from the mic list (the epoch invariant that this ADR inverts **only** under `desktop-audio` and must preserve for the ordinary mic list).
- [ADR-0038](0038-generalized-video-sourcetype-taxonomy.md) — generalized video `SourceType` taxonomy; the audio `SourceType` mirrors this pattern (closed enum, typed discriminator, default member for unchanged deserialization).
- [ADR-0040](0040-windows-screen-capture-element-and-addressing.md) — the desktop video source; this ADR is the audio companion of the same Phase 9 desktop-screen-share case.
- [ADR-0053](0053-source-native-audio-capture-working-rate.md) — native audio capture + `audioresample` + working-rate normalization; loopback PCM goes through the same path; `wasapi2src` is already whitelisted.
- [ADR-0036](0036-source-audio-privacy-voice-anonymization.md) — pre-tee voice-anonymizer bridge; applies to loopback audio as to a mic. Also the precedent `Status: Proposed → Accepted` at the gate + deferred CLAUDE.md flip at close.
- [ADR-0026](0026-optional-substream-chains-and-per-substream-runnability.md) — per-substream runnability gate that branches on `AudioSourceType`.
