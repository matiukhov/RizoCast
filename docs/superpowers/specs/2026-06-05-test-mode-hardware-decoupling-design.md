# Test-mode hardware decoupling + test profiles — design

**Date:** 2026-06-05
**Status:** Approved (operator, 2026-06-05)
**Scope:** Source process — `RizoCast.Contracts`, `RizoCast.MediaCore.Source`, `RizoCast.Source` (seeder), `SourceAdminClient`, integration tests, docs.

## Problem

Test mode (`testMode.enabled`) replaces physical capture with `videotestsrc` / `audiotestsrc`,
but the synthetic source still derives its shape from the **physical device config**:

- **Video:** `videotestsrc` caps (width/height/framerate/pixel-format) come from `capture.video.format`;
  the RTSP consumer ingress caps and the encoder GOP (`ceil(1.6 × fps)`) read the same field.
- **Audio:** `BuildMultichannelTestAudio` reads `capture.audio.format.SampleRate` for the appsrc rate.
  (Channel count was partially fixed in commit `deac0b8` — producer now reads `testMode.AudioChannelCount`.)

This makes test output depend on whichever device the operator happened to select, which is wrong:
test mode exists precisely to run **without** physical hardware.

### Latent inconsistency introduced by `deac0b8`

`deac0b8` made the **producer** emit `testMode.AudioChannelCount` channels on the inter-channel,
but the **RTSP consumer** (`RtspLaunchBuilder.cs:172,206`) still pins
`capture.audio.format.channelCount`. If an operator sets those two differently, the gst `inter`
pipe caps mismatch → no audio. Integration tests keep them equal, so the suite is green and the
bug is latent. Full decoupling must route producer and consumer through **one** shared format.

### Absent capture hardware (operator constraint, 2026-06-05)

`capture.video.format` / `capture.audio.format` (and the device IDs) are legitimately **empty/null
when the machine has no camera/mic** — test mode exists precisely to run there. But today the
runnability gate (`CheckVideoRunnability` / `CheckAudioRunnability`) requires
`deviceId + format + encoder.element` **even in test mode**, so a hardware-less box would refuse to
build the corresponding chain. The gate must become test-mode-aware (see §Runnability). Several
`capture.*.format!` dereferences would also NPE in test mode when the format is null; those move to
the effective format / fresh construction (see §Pipeline null-safety).

The auto-seeder already supports this: `SourceStartupHostedService.BuildSeededConfig` fills
`encoder.video/audio.element` from the **codec map** (`FirstAvailable`), which is independent of the
device catalog — so on a hardware-less box with the GStreamer bundle, the software encoders
(`x264enc` / `avenc_aac`) seed while `capture.*` stays empty. That is exactly the state in which
test mode must be runnable.

## Principle: single "effective format"

All caps-bearing consumers resolve the test-vs-real decision through **one** helper, so the
producer pipeline and the per-client RTSP consumer pipeline can never disagree.

```csharp
// RizoCast.Contracts.Source, alongside SourceConfigRunnability
EffectiveVideoFormat(VideoCaptureConfig capture, TestModeConfig testMode)
    => testMode.Enabled ? (testMode.Video ?? TestModeDefaults.Video) : capture.Format;

EffectiveAudioChannelCount(AudioCaptureConfig capture, TestModeConfig testMode)
    => testMode.Enabled ? Math.Max(1, testMode.AudioChannelCount) : capture.Format!.ChannelCount;
```

- `EffectiveVideoFormat` returns `VideoFormat?` with the same nullability semantics as today:
  in real mode it returns `capture.Format` (callers keep their `!` assertion after the runnability
  gate); in test mode it always returns non-null (test config or the default constant).
- `TestModeDefaults.Video` = `1280×720 @ 30/1, NV12, 8-bit` — a static constant in Contracts.
- **No** effective audio sample rate: the test source generates directly at
  `AudioPathRates.WorkingRate(encoder)` (downstream resamples anyway), removing any dependency on
  `capture.audio.format.SampleRate`.

## Contract changes (`RizoCast.Contracts`)

`TestModeConfig` gains an optional `Video` (reusing the existing `VideoFormat` record):

```csharp
public sealed record TestModeConfig
{
    public required bool Enabled { get; init; }
    public VideoFormat? Video { get; init; }     // NEW. null → TestModeDefaults.Video
    public int AudioChannelCount { get; init; }  // existing (0/1 = mono; 2+ = routing appsrc)
    public int BurstIntervalSec { get; init; }
}
```

- `Video` is non-`required` + nullable so a hand-authored minimal JSON deserializes (the helper
  falls back to the default). This is the standard new-field shape, not a backward-compat shim.
- Contract stays **granular** (full `VideoFormat` + integer channel count) so integration tests
  and JSON power-users retain arbitrary control. A profile-id enum was rejected for this reason.
- New static helper class `SourceConfigEffectiveFormat` (extension methods on the config pieces)
  next to `SourceConfigRunnability`, plus `TestModeDefaults` holding `Video`.
- `RizoCastJsonContext` already covers `VideoFormat`; no new source-gen entry required beyond the
  field appearing on `TestModeConfig`.

## Runnability gate (test-mode-aware) — `SourceConfigRunnability`

In test mode the synthetic source supplies both substreams, so capture `deviceId`/`format` are
irrelevant (they may be empty/null on a hardware-less box). The only field still required is the
**encoder element** — test mode keeps the operator's configured encoder and still encodes.

```csharp
public static SubstreamRunnability CheckVideoRunnability(this SourceConfig config)
{
    var missing = new List<string>(capacity: 3);
    if (config.TestMode.Enabled)
    {
        // Synthetic source supplies video; capture device/format are irrelevant (may be
        // null when no video hardware is present). Only the encoder is still required.
        if (string.IsNullOrEmpty(config.Encoder.Video.Element)) missing.Add("encoder.video.element");
    }
    else
    {
        if (string.IsNullOrEmpty(config.Capture.Video.DeviceId)) missing.Add("capture.video.deviceId");
        if (config.Capture.Video.Format is null)                 missing.Add("capture.video.format");
        if (string.IsNullOrEmpty(config.Encoder.Video.Element))  missing.Add("encoder.video.element");
    }
    return new SubstreamRunnability { IsRunnable = missing.Count == 0, MissingFields = missing };
}
// CheckAudioRunnability: symmetric (encoder.audio.element only, in test mode).
```

- This is the **single** behavioural change to runnability; every consumer
  (`RtspServerHost.IsConfigRunnable`/`TryMountFactory`, `PreviewEndpoints`, `LevelsEndpoint`,
  `RtspLaunchBuilder.Build`, `CapturePipelineHost.OpenAsync`, `SourceStartupHostedService.IsRunnable`)
  goes through these methods, so they all pick it up.
- Effect: hardware-less box + test mode + seeded encoders → both chains runnable → synthetic A/V.
  A `ConfigChanged` write toggling test mode re-evaluates the RTSP boot gate via the existing
  orchestrator (ADR-0019), mounting the factory without a restart.
- Update the XML-doc on `CheckVideoRunnability`/`CheckAudioRunnability`, the
  `SubstreamRunnability`/`SourceConfigRunnability` class docs, and the `ConfigBuilder` placeholder
  comment (which currently claims the gate "doesn't peek at the test-mode flag" — no longer true).

## Pipeline null-safety (test mode with absent capture format)

With capture format legitimately null in test mode, remove every `capture.*.format!` deref on the
test path:

- `CaptureSourceFactory.CreateVideo` / `CreateAudio`: move the `if (cfg.Format is null) throw` guard
  **after** the test-mode branch (real-mode only). The test branches use the effective/test format
  and `testMode.AudioChannelCount`, never `cfg.Format`.
- `BuildMultichannelTestAudio`: drop the `AudioFormat` parameter entirely — it only needs
  `channelCount` + `workingSampleRate` now; no `format.SampleRate` read remains.
- `CapturePipelineHost.OpenAsync`: build `canonicalAudioFormat` **fresh**
  (`new AudioFormat { SampleRate = workingRate, ChannelCount = effectiveChannels, SampleFormat = F32Le }`)
  instead of `cfg.Capture.Audio.Format! with { … }`, so the voice-anon bridge works with null capture
  format. `PreviewBranchBuilder` dims come from the effective video format.
- `RtspLaunchBuilder.AppendVideoBranch` / `AppendAudioBranches`: read the effective format instead of
  `config.Capture.Video.Format!` / `Audio.Format!`.
- Fix the **stale** `RtspLaunchBuilder` class-doc (the paragraph claiming `videotestsrc`/`audiotestsrc`
  replace the inter sources in test mode): the consumer **always** reads the producer's inter channel;
  the test source lives in the producer. The comment misdescribes the topology and must be corrected
  per the doc-maintenance protocol.

## Pipeline changes (`RizoCast.MediaCore.Source`)

1. **`CaptureSourceFactory.CreateVideo` / `BuildTestModeVideoSource`** — build the test capsfilter
   from the effective video format instead of `cfg.Format`.
2. **`CaptureSourceFactory.BuildMultichannelTestAudio`** — generate at `workingSampleRate`
   (parameter already passed in); delete the `var sampleRate = format.SampleRate` read. The
   appsrc caps, burst-frequency Nyquist clamp, and sample step all use the working rate. The mono
   `audiotestsrc` path already negotiates rate via the working-rate capsfilter — no change.
3. **`CapturePipelineHost.OpenAsync`**
   - `canonicalAudioFormat` (fed to the voice-anonymizer bridge, which **runs** in test mode per
     ADR-0036) — set `ChannelCount` to the effective channel count.
   - `LevelsCollector` channel count — use the effective helper (replaces the inline conditional
     from `deac0b8` so there is one source of truth).
   - `PreviewBranchBuilder` source dimensions — use the effective video format W/H.
4. **`RtspLaunchBuilder`**
   - `AppendVideoBranch` — ingress caps (`width/height/framerate`) and the `fmt.FrameRate` passed
     to `EncoderLaunchBuilder` (GOP) come from the effective video format.
   - `AppendAudioBranches` / `AppendAudioMatrixForTrack` — `channels` ingress caps and
     `srcChannels` matrix input come from the effective audio channel count.
   - **This is the fix for the `deac0b8` latent inconsistency.**

### Encoder — unchanged (operator decision 2026-06-05)

The encoder layer (`encoder.video/audio.element`, including hardware NVENC/QSV) is taken from the
Encoding tab as-is. Test mode replaces only the capture source. Test profiles control source
format only. Face-blur is already skipped in test mode — untouched.

## Test profiles + UI (`SourceAdminClient`)

UI is a **presets-only dropdown** (operator decision 2026-06-05). The contract stays granular; the
dropdown maps each preset → granular `testMode.video` + `testMode.audioChannelCount`. When the
stored values match no preset (hand-edited JSON), the dropdown shows a read-only `Custom (from JSON)`
entry — same `match*Preset → 'custom'` idiom as `privacyPresets.ts`.

- Add `video` + `audioChannelCount` to the TS `TestModeConfig` mirror in `api/contracts.ts`.
- New `lib/testProfiles.ts` (parallels `lib/privacyPresets.ts`): preset table + `matchTestProfile`.
- `pages/Capture/CapturePage.tsx`: render the dropdown inside the test-mode block (near
  `burstIntervalSec`). The physical video/audio device sections stay `form-section--muted` when
  test mode is on; raw resolution/channel fields are **not** exposed.

Preset table (all NV12, 8-bit):

| Profile label        | Video           | Audio  |
| -------------------- | --------------- | ------ |
| 480p30 · Mono        | 854×480 @ 30/1  | 1 ch   |
| 720p30 · Mono        | 1280×720 @ 30/1 | 1 ch   |
| 720p30 · Stereo      | 1280×720 @ 30/1 | 2 ch   |
| 1080p30 · Stereo     | 1920×1080 @ 30/1| 2 ch   |
| 1080p60 · Stereo     | 1920×1080 @ 60/1| 2 ch   |
| 1080p30 · 8-channel  | 1920×1080 @ 30/1| 8 ch   |

The first-run seeder default (720p30 NV12, `audioChannelCount = 0` → mono) matches the
`720p30 · Mono` preset, so a fresh config shows that preset selected rather than `Custom`.

## Seeder (`RizoCast.Source`)

`SourceConfigDefaults.FirstRun` populates `TestMode.Video` with `TestModeDefaults.Video`
(720p30 NV12) and keeps `AudioChannelCount = 0`. A minimal/legacy doc that omits `Video` still
works via the helper's null-fallback.

## Tests

- `ConfigBuilder.cs` sets `TestMode.Video` to the test resolution (1280×720 @ 30/1, NV12, 8-bit)
  so the suite drives video through the test config. With the test-mode-aware gate the capture
  device/format are no longer required for test mode, but `ConfigBuilder` keeps populating them
  (harmless; still needed for the `liveHardware=true` path).
- Add an optional `ConfigBuilder` switch (e.g. `bool noCaptureHardware`) that nulls
  `capture.*.deviceId`/`format`, plus one integration test asserting test mode still serves RTSP in
  that state — proves acceptance criterion #5 (absent hardware). This is an integration test
  (black-box subprocess), not a unit test, so it fits the suite and the operator's no-unit-tests
  directive.
- `Configurable_FromEnv` flexibility (1..8 channels, 7 layout tokens) is preserved because the
  contract remains granular.
- Existing assertions (smoke DESCRIBE, FFT routing 300/500 Hz, burst capture) are unaffected —
  same effective values flow through.
- No unit tests added (operator standing directive for Source feature work); verification is
  build 0/0 + `pwsh tests/run-source-tests.ps1 -Suite default` + operator host-smoke.

## Docs

- `docs/contracts.md`: document `testMode.video`; refresh the `testMode.enabled` row to state that
  video shape comes from `testMode.video` (default 720p30 NV12), independent of
  `capture.video.format`.
- `CLAUDE.md`: update the test-mode mention if needed (invariant: test mode is hardware-independent).
- This design doc committed under `docs/superpowers/specs/`.

## Out of scope

- Encoder/codec selection in test mode (operator keeps configured encoder).
- Configurable test audio sample rate (always working rate).
- Editable raw test-format fields in the UI (presets-only).
- Any change to the real-hardware capture path.

## Acceptance

1. `dotnet build` of Contracts + MediaCore.Source + IntegrationTests + Source: 0 warnings / 0 errors.
2. With test mode on and a stereo physical audio device selected: preview shows the channel count
   from the **profile**, not the device (mono profile → 1 bar; stereo profile → 2 bars).
3. Switching the selected video device with test mode on does **not** change the synthetic video
   resolution/fps — only the chosen test profile does.
4. RTSP `DESCRIBE`/decode in test mode reports the profile's channel count and resolution
   (producer and consumer agree; no caps mismatch even when `capture.audio.format.channelCount`
   differs from `testMode.audioChannelCount`).
5. **Absent hardware:** with `capture.video.deviceId`/`capture.audio.deviceId` empty and
   `capture.*.format` null (no camera/mic), but encoders seeded, enabling test mode makes both
   substreams runnable and produces synthetic A/V over RTSP — no NPE, no `config_not_runnable`.
6. `pwsh tests/run-source-tests.ps1 -Suite default` passes.
