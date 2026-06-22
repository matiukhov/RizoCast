# Test-mode hardware decoupling + test profiles — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make Source test mode fully independent of physical capture hardware — synthetic video/audio shape comes from `TestModeConfig`, runnability ignores capture device/format in test mode, and the admin UI exposes a presets-only test-profile dropdown.

**Architecture:** A single "effective format" helper in `RizoCast.Contracts` resolves the test-vs-real decision; both the producer (`CapturePipelineHost`/`CaptureSourceFactory`) and the RTSP consumer (`RtspLaunchBuilder`) read through it so their inter-pipe caps can never disagree. The runnability gate becomes test-mode-aware (encoder-only). The encoder stays operator-configured.

**Tech Stack:** .NET 10 / C# (Contracts + MediaCore.Source + Source), xUnit integration tests, React 19 + Vite + TypeScript (SourceAdminClient).

**Spec:** `docs/superpowers/specs/2026-06-05-test-mode-hardware-decoupling-design.md`

> **TDD note (operator directive overrides the skill's test-first default):** No C# unit tests for Source feature work (standing operator directive; build 0/0 + integration suite + host-smoke is the verification path). Each C# task verifies with `dotnet build` (expect 0 warnings / 0 errors). Task 8 adds one *integration* test (black-box subprocess — allowed). Frontend tasks verify with `npm run build` (tsc + vite).

---

## File structure

**Contracts (`src/RizoCast.Contracts/Source/`)**
- `SourceConfig.cs` — add `TestModeConfig.Video` (modify)
- `TestModeDefaults.cs` — default synthetic video format (create)
- `SourceConfigEffectiveFormat.cs` — effective video/audio helpers (create)
- `SourceConfigRunnability.cs` — test-mode-aware gate (modify)

**MediaCore.Source (`src/RizoCast.MediaCore.Source/`)**
- `Pipeline/CaptureSourceFactory.cs` — effective video format, null-guard relocation, drop `format` from test audio (modify)
- `Pipeline/CapturePipelineHost.cs` — fresh canonical audio format, effective levels/preview (modify)
- `Rtsp/RtspLaunchBuilder.cs` — effective format for ingress caps, fix stale doc (modify)

**Source (`src/RizoCast.Source/`)**
- `Config/SourceConfigDefaults.cs` — seed `TestMode.Video` (modify)

**Integration tests (`tests/RizoCast.Source.IntegrationTests/`)**
- `ConfigBuilder.cs` — `TestMode.Video` + `noCaptureHardware` switch (modify)
- `SourceRtspTests.cs` — absent-hardware test (modify)

**SourceAdminClient (`clients/SourceAdminClient/src/`)**
- `api/contracts.ts` — `TestModeConfig.video` + `audioChannelCount` (modify)
- `lib/testProfiles.ts` — preset table + match/resolve (create)
- `lib/configDefaults.ts` — `TEST_MODE_DEFAULT` + normalize (modify)
- `pages/Capture/CapturePage.tsx` — profile dropdown (modify)

**Docs**
- `docs/contracts.md` — `testMode.video` row (modify)
- `CLAUDE.md` — test-mode invariant mention (modify)

---

## Task 1: Contracts — `TestModeConfig.Video` + `TestModeDefaults`

**Files:**
- Modify: `src/RizoCast.Contracts/Source/SourceConfig.cs` (TestModeConfig record)
- Create: `src/RizoCast.Contracts/Source/TestModeDefaults.cs`

- [ ] **Step 1: Add the `Video` field to `TestModeConfig`**

In `SourceConfig.cs`, the record currently starts with `Enabled` then `AudioChannelCount`. Insert `Video` between them. Replace:

```csharp
    public required bool Enabled { get; init; }

    /// <summary>
    /// Audio channel count for the synthetic test source. <c>0</c> or <c>1</c> = mono
```

with:

```csharp
    public required bool Enabled { get; init; }

    /// <summary>
    /// Synthetic video format for the test source (resolution / fps / pixel-format / bit-depth).
    /// <c>null</c> → <see cref="TestModeDefaults.Video"/> (720p30 NV12). Drives the
    /// <c>videotestsrc</c> capsfilter, the RTSP consumer ingress caps, and the encoder GOP when
    /// <see cref="Enabled"/> is true. Deliberately independent of <c>capture.video.format</c>,
    /// which may be null when no video hardware is present — test mode must run without a camera.
    /// Resolved everywhere through <see cref="SourceConfigEffectiveFormat.EffectiveVideoFormat"/>.
    /// Only meaningful when <see cref="Enabled"/> is true; ignored when test mode is off.
    /// </summary>
    public VideoFormat? Video { get; init; }

    /// <summary>
    /// Audio channel count for the synthetic test source. <c>0</c> or <c>1</c> = mono
```

- [ ] **Step 2: Create `TestModeDefaults.cs`**

```csharp
namespace RizoCast.Contracts.Source;

/// <summary>
/// Static defaults for the <see cref="TestModeConfig"/> synthetic source shape. Used by the
/// effective-format helper (<see cref="SourceConfigEffectiveFormat"/>) when
/// <see cref="TestModeConfig.Video"/> is null, and by the first-run seeder
/// (<c>SourceConfigDefaults.FirstRun</c>). 720p30 NV12 is the historical test baseline — it
/// matches the integration suite's hardcoded resolution and the UI's "720p30 · Mono" preset.
/// </summary>
public static class TestModeDefaults
{
    /// <summary>Default synthetic video format: 1280×720 @ 30/1, NV12, 8-bit.</summary>
    public static VideoFormat Video { get; } = new()
    {
        Width = 1280,
        Height = 720,
        FrameRate = "30/1",
        PixelFormat = "NV12",
        BitDepth = VideoBitDepth.Eight,
    };
}
```

- [ ] **Step 3: Build Contracts**

Run: `dotnet build src/RizoCast.Contracts/RizoCast.Contracts.csproj --nologo`
Expected: `Build succeeded.` — 0 warnings / 0 errors. (`VideoFormat` is already covered by `RizoCastJsonContext`; the new optional field needs no source-gen change.)

- [ ] **Step 4: Commit**

```bash
git add src/RizoCast.Contracts/Source/SourceConfig.cs src/RizoCast.Contracts/Source/TestModeDefaults.cs
git commit -m "feat(contracts): TestModeConfig.Video + TestModeDefaults (test-source video shape)"
```

---

## Task 2: Contracts — `SourceConfigEffectiveFormat` helper

**Files:**
- Create: `src/RizoCast.Contracts/Source/SourceConfigEffectiveFormat.cs`

- [ ] **Step 1: Create the helper**

```csharp
using System;

namespace RizoCast.Contracts.Source;

/// <summary>
/// Single source of truth for "what video/audio shape does the pipeline actually use right now?".
/// In test mode the synthetic source supplies the media, so the shape comes from
/// <see cref="TestModeConfig"/> (never from <c>capture.*.format</c>, which may be null when no
/// hardware is present). In real mode it is the operator-selected capture format. Both the
/// producer (<c>CapturePipelineHost</c> / <c>CaptureSourceFactory</c>) and the RTSP consumer
/// (<c>RtspLaunchBuilder</c>) resolve through here so their inter-pipe caps can never disagree.
/// Lives in Contracts alongside <see cref="SourceConfigRunnability"/> so the API layer can call
/// it without depending on the media-plane assembly.
/// </summary>
public static class SourceConfigEffectiveFormat
{
    /// <summary>
    /// Effective video format. Test mode → <see cref="TestModeConfig.Video"/>, or
    /// <see cref="TestModeDefaults.Video"/> when that is null. Real mode →
    /// <paramref name="capture"/>.<see cref="VideoCaptureConfig.Format"/> (may be null; callers
    /// guard after the runnability gate, exactly as before). Non-null in test mode.
    /// </summary>
    public static VideoFormat? EffectiveVideoFormat(this VideoCaptureConfig capture, TestModeConfig testMode)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(testMode);
        return testMode.Enabled ? (testMode.Video ?? TestModeDefaults.Video) : capture.Format;
    }

    /// <summary>
    /// Effective audio channel count. Test mode → <see cref="TestModeConfig.AudioChannelCount"/>
    /// clamped to ≥ 1 (0 = mono). Real mode → <paramref name="capture"/>.Format!.ChannelCount —
    /// non-null because callers only invoke this when the audio substream is runnable.
    /// </summary>
    public static int EffectiveAudioChannelCount(this AudioCaptureConfig capture, TestModeConfig testMode)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(testMode);
        return testMode.Enabled
            ? Math.Max(1, testMode.AudioChannelCount)
            : capture.Format!.ChannelCount;
    }
}
```

- [ ] **Step 2: Build Contracts**

Run: `dotnet build src/RizoCast.Contracts/RizoCast.Contracts.csproj --nologo`
Expected: `Build succeeded.` — 0/0.

- [ ] **Step 3: Commit**

```bash
git add src/RizoCast.Contracts/Source/SourceConfigEffectiveFormat.cs
git commit -m "feat(contracts): SourceConfigEffectiveFormat — single test-vs-real shape resolver"
```

---

## Task 3: Contracts — test-mode-aware runnability gate

**Files:**
- Modify: `src/RizoCast.Contracts/Source/SourceConfigRunnability.cs` (`CheckVideoRunnability`, `CheckAudioRunnability`)

- [ ] **Step 1: Replace `CheckVideoRunnability`**

Replace the whole method (currently the "Three-field gate for the video substream…" doc + body) with:

```csharp
    /// <summary>Video-substream gate. <b>Real mode:</b> <c>capture.video.deviceId</c> non-empty,
    /// <c>capture.video.format</c> non-null, <c>encoder.video.element</c> non-empty. <b>Test mode:</b>
    /// the synthetic source supplies video, so capture device/format are ignored (they may be null
    /// when no video hardware is present) and only <c>encoder.video.element</c> is required — test
    /// mode keeps the operator's configured encoder and still encodes/payloads.</summary>
    public static SubstreamRunnability CheckVideoRunnability(this SourceConfig config)
    {
        var missing = new List<string>(capacity: 3);
        if (config.TestMode.Enabled)
        {
            // Synthetic source supplies video; capture device/format are irrelevant and may be
            // null on a hardware-less box. Only the encoder is still required.
            if (string.IsNullOrEmpty(config.Encoder.Video.Element))
            {
                missing.Add("encoder.video.element");
            }
            return new SubstreamRunnability { IsRunnable = missing.Count == 0, MissingFields = missing };
        }
        // Order matches the dotted JSON path's natural reading order (capture.* then encoder.*)
        // so log lines and 409 details have grouped output.
        if (string.IsNullOrEmpty(config.Capture.Video.DeviceId))
        {
            missing.Add("capture.video.deviceId");
        }
        if (config.Capture.Video.Format is null)
        {
            missing.Add("capture.video.format");
        }
        if (string.IsNullOrEmpty(config.Encoder.Video.Element))
        {
            missing.Add("encoder.video.element");
        }
        return new SubstreamRunnability
        {
            IsRunnable = missing.Count == 0,
            MissingFields = missing,
        };
    }
```

- [ ] **Step 2: Replace `CheckAudioRunnability`**

Replace the whole method with:

```csharp
    /// <summary>Audio-substream gate. <b>Real mode:</b> <c>capture.audio.deviceId</c> non-empty,
    /// <c>capture.audio.format</c> non-null, <c>encoder.audio.element</c> non-empty. <b>Test mode:</b>
    /// the synthetic source supplies audio, so capture device/format are ignored (may be null with no
    /// audio hardware) and only <c>encoder.audio.element</c> is required.</summary>
    public static SubstreamRunnability CheckAudioRunnability(this SourceConfig config)
    {
        var missing = new List<string>(capacity: 3);
        if (config.TestMode.Enabled)
        {
            if (string.IsNullOrEmpty(config.Encoder.Audio.Element))
            {
                missing.Add("encoder.audio.element");
            }
            return new SubstreamRunnability { IsRunnable = missing.Count == 0, MissingFields = missing };
        }
        if (string.IsNullOrEmpty(config.Capture.Audio.DeviceId))
        {
            missing.Add("capture.audio.deviceId");
        }
        if (config.Capture.Audio.Format is null)
        {
            missing.Add("capture.audio.format");
        }
        if (string.IsNullOrEmpty(config.Encoder.Audio.Element))
        {
            missing.Add("encoder.audio.element");
        }
        return new SubstreamRunnability
        {
            IsRunnable = missing.Count == 0,
            MissingFields = missing,
        };
    }
```

- [ ] **Step 3: Build Contracts**

Run: `dotnet build src/RizoCast.Contracts/RizoCast.Contracts.csproj --nologo`
Expected: `Build succeeded.` — 0/0.

- [ ] **Step 4: Commit**

```bash
git add src/RizoCast.Contracts/Source/SourceConfigRunnability.cs
git commit -m "feat(contracts): test-mode runnability requires only encoder (capture hw optional)"
```

---

## Task 4: CaptureSourceFactory — decouple test source from capture format

**Files:**
- Modify: `src/RizoCast.MediaCore.Source/Pipeline/CaptureSourceFactory.cs` (`CreateVideo`, `CreateAudio`, `BuildMultichannelTestAudio`)

- [ ] **Step 1: `CreateVideo` — test branch first, real-mode null-guard after**

Replace:

```csharp
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(testMode);
        // VideoCaptureConfig.Format is nullable (null = "not yet configured" per the
        // first-run-seed convention). Reaching CreateVideo with null is a bug in the
        // upstream runnability gate (RtspServerHost.TryMountFactory) — fail loudly so
        // the operator sees a clear error rather than a downstream caps-build NRE.
        if (cfg.Format is null)
        {
            throw new InvalidOperationException("VideoCaptureConfig.Format is null. The capture pipeline cannot be built until the format is selected (either by the operator via /admin or by the auto-seeder after hardware detection).");
        }

        if (testMode.Enabled)
        {
            return BuildTestModeVideoSource(cfg.Format);
        }
```

with:

```csharp
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(testMode);

        if (testMode.Enabled)
        {
            // Test mode supplies a synthetic source; the shape comes from the EFFECTIVE video
            // format (TestModeConfig.Video or the default), NEVER from cfg.Format — which may be
            // null when no video hardware is present (the runnability gate allows that in test
            // mode). The cfg.Format null-guard below is therefore real-mode only.
            return BuildTestModeVideoSource(cfg.EffectiveVideoFormat(testMode)!);
        }

        // VideoCaptureConfig.Format is nullable (null = "not yet configured" per the
        // first-run-seed convention). Reaching real-mode CreateVideo with null is a bug in the
        // upstream runnability gate (RtspServerHost.TryMountFactory) — fail loudly so the
        // operator sees a clear error rather than a downstream caps-build NRE.
        if (cfg.Format is null)
        {
            throw new InvalidOperationException("VideoCaptureConfig.Format is null. The capture pipeline cannot be built until the format is selected (either by the operator via /admin or by the auto-seeder after hardware detection).");
        }
```

- [ ] **Step 2: `CreateAudio` — test branch first (no `cfg.Format`), real-mode null-guard after**

Replace:

```csharp
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(testMode);
        if (cfg.Format is null)
        {
            throw new InvalidOperationException("AudioCaptureConfig.Format is null. Same rationale as the video-side check in CreateVideo.");
        }

        if (testMode.Enabled)
        {
            // Test source channel count comes from TestModeConfig.AudioChannelCount, never from
            // capture.audio.format.channelCount — the physical device config must not influence
            // what the synthetic source produces (preview levels would otherwise change when the
            // operator switches between mono/stereo device configs with test mode on). 0 and 1
            // both map to mono (field default when absent from JSON).
            var testChannelCount = testMode.AudioChannelCount > 1 ? testMode.AudioChannelCount : 1;

            // The routing-tone appsrc kicks in when there's something to verify beyond
            // "audio is flowing": either multiple channels (cyclic-fill routing assertion,
            // TestModeConfig.AudioChannelCount > 1) or burst-emitting mode (A/V drift
            // measurement, BurstIntervalSec > 0). Mono + no-bursts stays on the classic
            // 440 Hz audiotestsrc path so Phase 1b smoke tests see an unchanged waveform.
            if (testChannelCount > 1 || testMode.BurstIntervalSec > 0)
            {
                return BuildMultichannelTestAudio(cfg.Format, testChannelCount, testMode.BurstIntervalSec, workingSampleRate);
            }
```

with:

```csharp
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(testMode);

        if (testMode.Enabled)
        {
            // Test source channel count comes from TestModeConfig.AudioChannelCount, never from
            // capture.audio.format (which may be null when no audio hardware is present). The
            // physical device config must not influence what the synthetic source produces
            // (preview levels would otherwise change when the operator switches device configs
            // with test mode on). 0 and 1 both map to mono.
            var testChannelCount = testMode.AudioChannelCount > 1 ? testMode.AudioChannelCount : 1;

            // The routing-tone appsrc kicks in when there's something to verify beyond
            // "audio is flowing": either multiple channels (cyclic-fill routing assertion,
            // TestModeConfig.AudioChannelCount > 1) or burst-emitting mode (A/V drift
            // measurement, BurstIntervalSec > 0). Mono + no-bursts stays on the classic
            // 440 Hz audiotestsrc path so Phase 1b smoke tests see an unchanged waveform.
            if (testChannelCount > 1 || testMode.BurstIntervalSec > 0)
            {
                return BuildMultichannelTestAudio(testChannelCount, testMode.BurstIntervalSec, workingSampleRate);
            }
```

Then, immediately AFTER the test-mode block's closing `}` (the line right before `var (elementName, propertyKey, propertyValue) = ResolveAudioElement(cfg.DeviceId);`), insert the real-mode null-guard. Replace:

```csharp
            return new CaptureSource(test, BuildCanonicalAudioCaps(1, workingSampleRate));
        }

        var (elementName, propertyKey, propertyValue) = ResolveAudioElement(cfg.DeviceId);
```

with:

```csharp
            return new CaptureSource(test, BuildCanonicalAudioCaps(1, workingSampleRate));
        }

        // Real-mode: capture format required (runnability gate guarantees it when audio runnable).
        if (cfg.Format is null)
        {
            throw new InvalidOperationException("AudioCaptureConfig.Format is null. Same rationale as the video-side check in CreateVideo.");
        }

        var (elementName, propertyKey, propertyValue) = ResolveAudioElement(cfg.DeviceId);
```

- [ ] **Step 3: `BuildMultichannelTestAudio` — drop the `AudioFormat` parameter**

Replace the param-doc + signature:

```csharp
    /// <param name="format">Audio capture format. Drives sample rate (channel count is passed separately via <paramref name="channelCount"/>).</param>
    /// <param name="channelCount">Number of synthetic channels to emit. Taken from <see cref="TestModeConfig.AudioChannelCount"/>, NOT from <paramref name="format"/> — test mode is independent of the physical device channel config.</param>
    /// <param name="burstIntervalSec">Running-time burst period in seconds (anchored at producer PLAYING — see Burst alignment paragraph). <c>0</c> = no bursts (routing tones only).</param>
    private CaptureSource BuildMultichannelTestAudio(AudioFormat format, int channelCount, int burstIntervalSec, int workingSampleRate)
    {
```

with:

```csharp
    /// <param name="channelCount">Number of synthetic channels to emit. Taken from <see cref="TestModeConfig.AudioChannelCount"/> — test mode is independent of the physical device channel config (which may be absent entirely).</param>
    /// <param name="burstIntervalSec">Running-time burst period in seconds (anchored at producer PLAYING — see Burst alignment paragraph). <c>0</c> = no bursts (routing tones only).</param>
    /// <param name="workingSampleRate">Pipeline working rate (<see cref="Encoding.AudioPathRates.WorkingRate"/>). The appsrc generates directly at this rate so the producer's downstream resampler is a no-op and nothing depends on the (possibly absent) device sample rate.</param>
    private CaptureSource BuildMultichannelTestAudio(int channelCount, int burstIntervalSec, int workingSampleRate)
    {
```

- [ ] **Step 4: `BuildMultichannelTestAudio` — generate at the working rate, not the device rate**

Replace:

```csharp
        // channelCount comes from TestModeConfig.AudioChannelCount, not format.ChannelCount —
        // decouples the synthetic source from the physical device configuration.
        var channels = channelCount;
        var sampleRate = format.SampleRate;
```

with:

```csharp
        // channelCount + sampleRate come from TestModeConfig.AudioChannelCount + the pipeline
        // working rate — fully decoupled from the physical device config (which may be absent).
        // Generating at the working rate makes the producer's downstream audioresample a no-op.
        var channels = channelCount;
        var sampleRate = workingSampleRate;
```

- [ ] **Step 5: `BuildMultichannelTestAudio` — return canonical caps from `channelCount`**

Replace:

```csharp
        return new CaptureSource(appsrc, BuildCanonicalAudioCaps(format.ChannelCount, workingSampleRate), OnPipelineClosing: onClosing, OnPipelineReady: onReady);
```

with:

```csharp
        return new CaptureSource(appsrc, BuildCanonicalAudioCaps(channelCount, workingSampleRate), OnPipelineClosing: onClosing, OnPipelineReady: onReady);
```

- [ ] **Step 6: Build MediaCore.Source**

Run: `dotnet build src/RizoCast.MediaCore.Source/RizoCast.MediaCore.Source.csproj --nologo`
Expected: `Build succeeded.` — 0/0. (If the compiler flags an unused `AudioFormat` using or `format` reference, you missed a `BuildMultichannelTestAudio` body reference — re-grep `format\.` inside that method.)

- [ ] **Step 7: Commit**

```bash
git add src/RizoCast.MediaCore.Source/Pipeline/CaptureSourceFactory.cs
git commit -m "feat(source): test source reads effective video format + working-rate audio (no device deps)"
```

---

## Task 5: CapturePipelineHost — fresh canonical audio, effective levels + preview

**Files:**
- Modify: `src/RizoCast.MediaCore.Source/Pipeline/CapturePipelineHost.cs`

- [ ] **Step 1: Build `canonicalAudioFormat` fresh (null-safe in test mode)**

Replace:

```csharp
            var canonicalAudioFormat = cfg.Capture.Audio.Format! with { SampleRate = workingRate, SampleFormat = SampleFormat.F32Le };
```

with:

```csharp
            // Built fresh (not `capture.audio.format with {...}`) so it is null-safe in test mode,
            // where capture.audio.format may be absent (no audio hardware). ChannelCount is the
            // EFFECTIVE count (test → TestModeConfig.AudioChannelCount; real → device format),
            // matching what CreateAudio publishes on the inter-channel (ADR-0053). The pre-tee
            // bridges (voice-anon, burst) describe this canonical stream.
            var effectiveAudioChannels = cfg.Capture.Audio.EffectiveAudioChannelCount(cfg.TestMode);
            var canonicalAudioFormat = new AudioFormat
            {
                SampleRate = workingRate,
                ChannelCount = effectiveAudioChannels,
                SampleFormat = SampleFormat.F32Le,
            };
```

- [ ] **Step 2: Levels channel count via the helper**

Replace:

```csharp
            if (audioRun.IsRunnable)
            {
                // In test mode the synthetic source channel count comes from
                // TestModeConfig.AudioChannelCount (0/1 = mono), NOT from the physical
                // device config — matching what CaptureSourceFactory.CreateAudio produces
                // and decoupling the preview level bars from the operator's device setting.
                var levelsChannelCount = cfg.TestMode.Enabled
                    ? (cfg.TestMode.AudioChannelCount > 1 ? cfg.TestMode.AudioChannelCount : 1)
                    : cfg.Capture.Audio.Format!.ChannelCount;
                _levels = new LevelsCollector(pipeline.Bus, levelsChannelCount, _levelsStore, _levelsLogger);
                await _levels.StartAsync().ConfigureAwait(false);
            }
```

with:

```csharp
            if (audioRun.IsRunnable)
            {
                // Effective channel count: test → TestModeConfig.AudioChannelCount (0/1 = mono);
                // real → device format. Single source of truth so the preview level bars match the
                // synthetic source in test mode regardless of the selected physical device.
                var levelsChannelCount = cfg.Capture.Audio.EffectiveAudioChannelCount(cfg.TestMode);
                _levels = new LevelsCollector(pipeline.Bus, levelsChannelCount, _levelsStore, _levelsLogger);
                await _levels.StartAsync().ConfigureAwait(false);
            }
```

- [ ] **Step 3: `BuildPreviewBranch` uses the effective video format**

Replace:

```csharp
        var videoFormat = cfg.Capture.Video.Format
            ?? throw new InvalidOperationException("BuildPreviewBranch reached with Capture.Video.Format=null. Runnability invariant violated.");
```

with:

```csharp
        // Effective video format: test → TestModeConfig.Video (or default); real → capture format.
        // Null-safe in test mode (capture.video.format may be absent with no video hardware).
        var videoFormat = cfg.Capture.Video.EffectiveVideoFormat(cfg.TestMode)
            ?? throw new InvalidOperationException("BuildPreviewBranch reached with no effective video format. Runnability invariant violated.");
```

- [ ] **Step 4: Build MediaCore.Source**

Run: `dotnet build src/RizoCast.MediaCore.Source/RizoCast.MediaCore.Source.csproj --nologo`
Expected: `Build succeeded.` — 0/0.

- [ ] **Step 5: Commit**

```bash
git add src/RizoCast.MediaCore.Source/Pipeline/CapturePipelineHost.cs
git commit -m "feat(source): canonical audio + levels + preview use effective format (null-safe test mode)"
```

---

## Task 6: RtspLaunchBuilder — effective format ingress caps + fix stale doc

**Files:**
- Modify: `src/RizoCast.MediaCore.Source/Rtsp/RtspLaunchBuilder.cs`

- [ ] **Step 1: Fix the stale class-doc "Test mode" paragraph**

Replace:

```csharp
    /// <para>
    /// <b>Test mode.</b> When <c>testMode.enabled=true</c>, <c>videotestsrc</c>/<c>audiotestsrc</c>
    /// replace the inter sources. No hardware open occurs, and <c>CapturePipelineHost.OpenAsync</c>
    /// is still called by lifecycle but its producer feeds nothing useful — that's OK, the
    /// RTSP media factory uses its own test sources here and ignores the producer's inter
    /// channels. Distinction preserved for symmetry with the preview branch which always
    /// pulls from the producer.
    /// </para>
```

with:

```csharp
    /// <para>
    /// <b>Test mode.</b> The consumer pipeline is unchanged: it ALWAYS pulls from the producer's
    /// <c>intervideosrc</c>/<c>interaudiosrc</c>. In test mode the synthetic source lives in the
    /// PRODUCER (<c>CaptureSourceFactory</c> builds <c>videotestsrc</c>/<c>audiotestsrc</c> and
    /// publishes to the same inter channels), so this builder needs no test-mode branch — it only
    /// resolves the EFFECTIVE format (<see cref="SourceConfigEffectiveFormat"/>) for the ingress
    /// caps: <c>TestModeConfig.Video</c>/<c>AudioChannelCount</c> in test mode, the capture format
    /// in real mode. Producer and consumer share that helper so the inter-pipe caps always agree.
    /// </para>
```

- [ ] **Step 2: `AppendVideoBranch` — effective video format**

Replace:

```csharp
        // Build() above null-checks Format and throws; reaching here with null is a bug.
        // The `!` is a deliberate assertion of the invariant rather than another guard.
        var fmt = config.Capture.Video.Format!;
```

with:

```csharp
        // Effective video format: test mode → TestModeConfig.Video (or default); real mode →
        // capture format. MUST match the producer's video_caps (CaptureSourceFactory uses the
        // same helper) so the intervideosrc ingress caps negotiate. Non-null in test mode; in
        // real mode the runnability gate guarantees non-null, so the `!` asserts that invariant.
        var fmt = config.Capture.Video.EffectiveVideoFormat(config.TestMode)!;
```

- [ ] **Step 3: `AppendAudioBranches` — effective source channel count**

Replace:

```csharp
        // Build() guarantees Audio.Format is non-null when audio is runnable.
        var audioFmt = config.Capture.Audio.Format!;
        var layout = config.Audio.Layout;
```

with:

```csharp
        // Effective source channel count: test mode → TestModeConfig.AudioChannelCount (≥1);
        // real mode → capture format. MUST match what the producer publishes on the inter-channel
        // (CapturePipelineHost uses the same helper) so the interaudiosrc ingress caps negotiate.
        var srcChannels = config.Capture.Audio.EffectiveAudioChannelCount(config.TestMode);
        var layout = config.Audio.Layout;
```

- [ ] **Step 4: `AppendAudioBranches` — use `srcChannels` in ingress caps + matrix calls**

Replace:

```csharp
        launch.Append(CultureInfo.InvariantCulture,
            $"interaudiosrc channel=\"{Escape(audioChannel)}\" do-timestamp=true buffer-time={InterAudioBufferTimeNs} latency-time={InterAudioLatencyTimeNs} period-time={InterAudioPeriodTimeNs} ! audio/x-raw,format=F32LE,rate={workingRate},channels={audioFmt.ChannelCount},layout=interleaved ");

        if (tracks == 1)
        {
            // Single-track layout: no tee needed. Matrix directly into the encoder chain.
            AppendAudioMatrixForTrack(launch, audioFmt, channelsPerTrack, trackIndex: 0, encoder: config.Encoder);
```

with:

```csharp
        launch.Append(CultureInfo.InvariantCulture,
            $"interaudiosrc channel=\"{Escape(audioChannel)}\" do-timestamp=true buffer-time={InterAudioBufferTimeNs} latency-time={InterAudioLatencyTimeNs} period-time={InterAudioPeriodTimeNs} ! audio/x-raw,format=F32LE,rate={workingRate},channels={srcChannels},layout=interleaved ");

        if (tracks == 1)
        {
            // Single-track layout: no tee needed. Matrix directly into the encoder chain.
            AppendAudioMatrixForTrack(launch, srcChannels, channelsPerTrack, trackIndex: 0, encoder: config.Encoder);
```

- [ ] **Step 5: `AppendAudioBranches` — multi-track loop matrix call**

Replace:

```csharp
            launch.Append(CultureInfo.InvariantCulture, $"rz_audio_tee. ! queue name=rz_audio_track_{t}_queue max-size-time=1000000000 max-size-buffers=0 max-size-bytes=0 ");
            AppendAudioMatrixForTrack(launch, audioFmt, channelsPerTrack, trackIndex: t, encoder: config.Encoder);
```

with:

```csharp
            launch.Append(CultureInfo.InvariantCulture, $"rz_audio_tee. ! queue name=rz_audio_track_{t}_queue max-size-time=1000000000 max-size-buffers=0 max-size-bytes=0 ");
            AppendAudioMatrixForTrack(launch, srcChannels, channelsPerTrack, trackIndex: t, encoder: config.Encoder);
```

- [ ] **Step 6: `AppendAudioMatrixForTrack` — take `int srcChannels` instead of `AudioFormat`**

Replace:

```csharp
    private static void AppendAudioMatrixForTrack(StringBuilder launch, AudioFormat audioFmt, int channelsPerTrack, int trackIndex, EncoderConfig encoder)
    {
        var preset = encoder.Preset;
        var srcChannels = audioFmt.ChannelCount;
```

with:

```csharp
    private static void AppendAudioMatrixForTrack(StringBuilder launch, int srcChannels, int channelsPerTrack, int trackIndex, EncoderConfig encoder)
    {
        var preset = encoder.Preset;
```

- [ ] **Step 7: Build MediaCore.Source**

Run: `dotnet build src/RizoCast.MediaCore.Source/RizoCast.MediaCore.Source.csproj --nologo`
Expected: `Build succeeded.` — 0/0. (A leftover `audioFmt` reference is the likely failure — grep `audioFmt` in the file; there should be none after this task.)

- [ ] **Step 8: Commit**

```bash
git add src/RizoCast.MediaCore.Source/Rtsp/RtspLaunchBuilder.cs
git commit -m "fix(source): RTSP ingress caps use effective format (producer/consumer agree in test mode)"
```

---

## Task 7: Seeder — populate `TestMode.Video`

**Files:**
- Modify: `src/RizoCast.Source/Config/SourceConfigDefaults.cs`

- [ ] **Step 1: Seed the default test video format**

Replace:

```csharp
        TestMode = new TestModeConfig
        {
            // Real capture by default — test sources are an explicit operator opt-in for
            // verifying RTSP/DASH without physical hardware.
            Enabled = false,
            // Bursts disabled by default — only the integration-test suite turns them on.
            // Continuous routing tones in multichannel test mode are sufficient for ad-hoc
            // operator smoke; bursts are for measurement runs that need an elapsed-time
            // anchor (running-time-aligned per the 2026-05-22 anchor change).
            BurstIntervalSec = 0,
        },
```

with:

```csharp
        TestMode = new TestModeConfig
        {
            // Real capture by default — test sources are an explicit operator opt-in for
            // verifying RTSP/DASH without physical hardware.
            Enabled = false,
            // Synthetic video shape (used only when Enabled=true). 720p30 NV12 + mono
            // (AudioChannelCount=0) matches the "720p30 · Mono" UI preset so a fresh config
            // shows that preset selected rather than "Custom". Independent of capture.*.format,
            // which may stay null when no camera/mic is present.
            Video = TestModeDefaults.Video,
            AudioChannelCount = 0,
            // Bursts disabled by default — only the integration-test suite turns them on.
            // Continuous routing tones in multichannel test mode are sufficient for ad-hoc
            // operator smoke; bursts are for measurement runs that need an elapsed-time
            // anchor (running-time-aligned per the 2026-05-22 anchor change).
            BurstIntervalSec = 0,
        },
```

- [ ] **Step 2: Build Source**

Run: `dotnet build src/RizoCast.Source/RizoCast.Source.csproj --nologo`
Expected: `Build succeeded.` — 0/0.

- [ ] **Step 3: Commit**

```bash
git add src/RizoCast.Source/Config/SourceConfigDefaults.cs
git commit -m "feat(source): seed TestMode.Video default (720p30 NV12) on first run"
```

---

## Task 8: Integration tests — `TestMode.Video` + absent-hardware case

**Files:**
- Modify: `tests/RizoCast.Source.IntegrationTests/ConfigBuilder.cs`
- Modify: `tests/RizoCast.Source.IntegrationTests/SourceRtspTests.cs`

- [ ] **Step 1: `ConfigBuilder.Build` — add `noCaptureHardware`, set `TestMode.Video`**

Replace the signature:

```csharp
    public static SourceConfig Build(
        AudioLayout layout,
        int sourceChannelCount,
        EncoderPreset preset,
        int rtspPort,
        int burstIntervalSec,
        bool liveHardware = false)
    {
```

with:

```csharp
    public static SourceConfig Build(
        AudioLayout layout,
        int sourceChannelCount,
        EncoderPreset preset,
        int rtspPort,
        int burstIntervalSec,
        bool liveHardware = false,
        bool noCaptureHardware = false)
    {
```

- [ ] **Step 2: `ConfigBuilder` — null capture pins when `noCaptureHardware`**

Replace the `Capture = new CaptureConfig { ... }` block:

```csharp
            Capture = new CaptureConfig
            {
                Video = new VideoCaptureConfig
                {
                    // Placeholder device ID — see class XML-doc rationale. The factory's
                    // test-mode branch never consults this string. Format must be non-null
                    // and matches videotestsrc's default emission shape (NV12 raw).
                    DeviceId = "test:video:0",
                    Format = new VideoFormat
                    {
                        Width = 1280,
                        Height = 720,
                        FrameRate = "30/1",
                        PixelFormat = "NV12",
                        BitDepth = VideoBitDepth.Eight,
                    },
                },
                Audio = new AudioCaptureConfig
                {
                    DeviceId = "test:audio:0",
                    Format = new AudioFormat
                    {
                        SampleRate = 48000,
                        // Required non-null by CheckAudioRunnability; not consulted by
                        // CaptureSourceFactory in test mode — channel count is driven by
                        // TestMode.AudioChannelCount below, not this field.
                        ChannelCount = sourceChannelCount,
                        SampleFormat = SampleFormat.S16Le,
                    },
                },
            },
```

with:

```csharp
            Capture = new CaptureConfig
            {
                Video = new VideoCaptureConfig
                {
                    // noCaptureHardware simulates a box with no camera: empty deviceId + null
                    // format. Test mode must still run (runnability gate is test-mode-aware).
                    // Otherwise a placeholder "test:" device ID (never consulted on the test
                    // branch) keeps the real-mode shape for the liveHardware path.
                    DeviceId = noCaptureHardware ? string.Empty : "test:video:0",
                    Format = noCaptureHardware
                        ? null
                        : new VideoFormat
                        {
                            Width = 1280,
                            Height = 720,
                            FrameRate = "30/1",
                            PixelFormat = "NV12",
                            BitDepth = VideoBitDepth.Eight,
                        },
                },
                Audio = new AudioCaptureConfig
                {
                    DeviceId = noCaptureHardware ? string.Empty : "test:audio:0",
                    Format = noCaptureHardware
                        ? null
                        : new AudioFormat
                        {
                            SampleRate = 48000,
                            // Required non-null by real-mode CheckAudioRunnability; not consulted by
                            // CaptureSourceFactory in test mode — channel count is driven by
                            // TestMode.AudioChannelCount below, not this field.
                            ChannelCount = sourceChannelCount,
                            SampleFormat = SampleFormat.S16Le,
                        },
                },
            },
```

- [ ] **Step 3: `ConfigBuilder` — set `TestMode.Video` (synthetic video shape)**

Replace:

```csharp
            TestMode = new TestModeConfig
            {
                // liveHardware=true switches off the synthetic source so the producer
                // pipeline pulls from the operator's configured capture devices instead.
                // Instrumentation flags below add the same overlay + burst the test-mode
                // source emits natively, mixed onto the live stream.
                Enabled = !liveHardware,
```

with:

```csharp
            TestMode = new TestModeConfig
            {
                // liveHardware=true switches off the synthetic source so the producer
                // pipeline pulls from the operator's configured capture devices instead.
                // Instrumentation flags below add the same overlay + burst the test-mode
                // source emits natively, mixed onto the live stream.
                Enabled = !liveHardware,
                // Synthetic video shape — drives the test source independent of capture.video.format
                // (which is null when noCaptureHardware). 1280×720@30 NV12 matches the suite baseline.
                Video = new VideoFormat
                {
                    Width = 1280,
                    Height = 720,
                    FrameRate = "30/1",
                    PixelFormat = "NV12",
                    BitDepth = VideoBitDepth.Eight,
                },
```

- [ ] **Step 4: Add the absent-hardware integration test**

In `SourceRtspTests.cs`, immediately after the closing `}` of `Smoke_H264Aac_Stereo_Describes` (the `}` on the line before the `/// <summary>` of the next test), insert:

```csharp

    [Fact]
    public async Task Smoke_TestMode_NoCaptureHardware_Describes()
    {
        // Operator constraint (2026-06-05): a box may have NO camera/mic — capture.*.deviceId
        // empty and capture.*.format null. Test mode must still serve RTSP because the
        // synthetic source supplies both substreams and the runnability gate is test-mode-aware
        // (encoder-only). This guards the regression where the gate blocked test mode on a
        // missing capture format.
        var testName = nameof(Smoke_TestMode_NoCaptureHardware_Describes);
        var tempRoot = ResolveTestOutputDir(testName);
        Directory.CreateDirectory(tempRoot);
        var configPath = Path.Combine(tempRoot, "source.config.json");

        var rtspPort = SourceHostFixture.AllocateFreePort();
        var config = ConfigBuilder.Build(
            layout: AudioLayout.OneByTwo,
            sourceChannelCount: 2,
            preset: EncoderPreset.H264Aac,
            rtspPort: rtspPort,
            burstIntervalSec: 0,
            noCaptureHardware: true); // empty deviceIds + null capture formats
        ConfigBuilder.WriteTo(config, configPath);

        using var ctsHard = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var host = await SourceHostFixture.LaunchAsync(testName, configPath, ctsHard.Token);

        RtspDescribe.DescribeResult? describe = null;
        Exception? lastError = null;
        var rtspDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < rtspDeadline)
        {
            try
            {
                describe = await RtspDescribe.DescribeAsync("127.0.0.1", rtspPort, "/live", ctsHard.Token);
                break;
            }
            catch (Exception ex) when (DateTime.UtcNow < rtspDeadline)
            {
                lastError = ex;
                await Task.Delay(250, ctsHard.Token);
            }
        }

        Assert.True(describe is not null,
            $"RTSP DESCRIBE never succeeded with no capture hardware + test mode. Last error: {lastError?.GetType().Name}: {lastError?.Message}");
        Assert.Equal(200, describe!.StatusCode);
        Assert.Equal(1, describe.VideoTrackCount);
        Assert.Equal(1, describe.AudioTrackCount);
        Assert.Contains("H264", describe.Sdp, StringComparison.OrdinalIgnoreCase);
    }
```

- [ ] **Step 5: Build the integration test project**

Run: `dotnet build tests/RizoCast.Source.IntegrationTests/RizoCast.Source.IntegrationTests.csproj --nologo`
Expected: `Build succeeded.` — 0/0.

- [ ] **Step 6: Commit**

```bash
git add tests/RizoCast.Source.IntegrationTests/ConfigBuilder.cs tests/RizoCast.Source.IntegrationTests/SourceRtspTests.cs
git commit -m "test(source): drive video via TestMode.Video + absent-capture-hardware smoke"
```

---

## Task 9: Run the integration suite

**Files:** none (verification only)

- [ ] **Step 1: Run the default suite**

Run: `pwsh tests/run-source-tests.ps1 -Suite default`
Expected: all tests pass, including `Smoke_TestMode_NoCaptureHardware_Describes`, `Routing_H264Aac_OneByTwo_Stereo_FftPeaksMatchPlan` (300/500 Hz still detected), and `BurstCapture_*`. Exit code 0.

- [ ] **Step 2: If a test fails, diagnose before proceeding**

Use `superpowers:systematic-debugging`. Most likely failure points and meaning:
- Routing test fails to detect 500 Hz on ch1 → the appsrc channel count / canonical caps mismatch (re-check Task 4 Step 5 uses `channelCount`).
- No audio in DESCRIBE/decode → producer/consumer channel-count disagreement (re-check Task 6 Steps 3–4 use `srcChannels` from the helper).
- Absent-hardware test 404/timeout → runnability gate not test-mode-aware, or a `capture.*.format!` NPE in the host log (re-check Tasks 3 and 5).

Do not continue to the frontend until the suite is green.

---

## Task 10: Frontend — `TestModeConfig` TS mirror

**Files:**
- Modify: `clients/SourceAdminClient/src/api/contracts.ts`

- [ ] **Step 1: Add `video` + `audioChannelCount` to the TS `TestModeConfig`**

Replace:

```typescript
export interface TestModeConfig {
  enabled: boolean;
  /**
   * Running-time-aligned tone-burst interval in seconds. When `enabled` is true and
   * this is > 0, the synthesised audio gains a 100 ms 8 kHz tone burst at every
   * multiple of this value on the producer's running-time clock (anchored at PLAYING,
   * 2026-05-22 anchor change). Sample-precise via the appsrc's monotonic sample-index.
   * Used by integration tests + manual A/V drift measurement.
   * 0 disables bursts (continuous routing tones only). Multichannel synthesiser is
   * still selected when channelCount > 1 OR burstIntervalSec > 0.
   */
  burstIntervalSec: number;
}
```

with:

```typescript
export interface TestModeConfig {
  enabled: boolean;
  /**
   * Synthetic video format for the test source (resolution / fps / pixel-format / bit-depth).
   * `null` → host default (720p30 NV12). Independent of capture.video.format, which may be null
   * when no video hardware is present. The UI writes this from the test-profile dropdown.
   */
  video: VideoFormat | null;
  /**
   * Synthetic audio channel count. 0/1 = mono (audiotestsrc 440 Hz); 2+ = multichannel appsrc
   * with per-channel routing tones. Independent of capture.audio.format.channelCount — drives
   * the preview level-bar count in test mode. The UI writes this from the test-profile dropdown.
   */
  audioChannelCount: number;
  /**
   * Running-time-aligned tone-burst interval in seconds. When `enabled` is true and
   * this is > 0, the synthesised audio gains a 100 ms 8 kHz tone burst at every
   * multiple of this value on the producer's running-time clock (anchored at PLAYING,
   * 2026-05-22 anchor change). Sample-precise via the appsrc's monotonic sample-index.
   * Used by integration tests + manual A/V drift measurement.
   * 0 disables bursts (continuous routing tones only). Multichannel synthesiser is
   * still selected when audioChannelCount > 1 OR burstIntervalSec > 0.
   */
  burstIntervalSec: number;
}
```

- [ ] **Step 2: Commit** (build happens in Task 12 after the consumer exists)

```bash
git add clients/SourceAdminClient/src/api/contracts.ts
git commit -m "feat(admin): TestModeConfig.video + audioChannelCount TS mirror"
```

---

## Task 11: Frontend — `testProfiles.ts`

**Files:**
- Create: `clients/SourceAdminClient/src/lib/testProfiles.ts`

- [ ] **Step 1: Create the preset table + match/resolve (mirrors `privacyPresets.ts`)**

```typescript
/**
 * UI-only test-mode profiles. A profile is a SourceAdminClient convenience: selecting one writes
 * resolved values into the EXISTING TestModeConfig fields (testMode.video + testMode.audioChannelCount).
 * There is no `profile` field in the contract — the host reads the granular fields. The form derives
 * the active profile by matching stored values back against this table, falling back to 'custom' when
 * an operator hand-edited source.config.json to off-profile values.
 *
 * Profiles control the SYNTHETIC source shape only (operator decision 2026-06-05); the encoder stays
 * whatever the Encoding tab selected. All profiles are NV12 8-bit.
 */

import type { VideoFormat } from '../api/contracts';
import { videoFormatKey } from './format';

export type TestProfileId =
  | '480p30-mono'
  | '720p30-mono'
  | '720p30-stereo'
  | '1080p30-stereo'
  | '1080p60-stereo'
  | '1080p30-8ch'
  | 'custom';

/** The selectable profiles in increasing-cost order ('custom' is derived, never picked). */
export const TEST_PROFILE_IDS = [
  '480p30-mono',
  '720p30-mono',
  '720p30-stereo',
  '1080p30-stereo',
  '1080p60-stereo',
  '1080p30-8ch',
] as const;
type SelectableTestProfileId = (typeof TEST_PROFILE_IDS)[number];

export interface TestProfileValues {
  video: VideoFormat;
  audioChannelCount: number;
}

interface TestProfileDef {
  label: string;
  values: TestProfileValues;
}

function video(width: number, height: number, frameRate: string): VideoFormat {
  return { width, height, frameRate, pixelFormat: 'NV12', bitDepth: 8 };
}

const TEST_PROFILES: Record<SelectableTestProfileId, TestProfileDef> = {
  '480p30-mono': { label: '480p30 · Mono', values: { video: video(854, 480, '30/1'), audioChannelCount: 1 } },
  '720p30-mono': { label: '720p30 · Mono', values: { video: video(1280, 720, '30/1'), audioChannelCount: 1 } },
  '720p30-stereo': { label: '720p30 · Stereo', values: { video: video(1280, 720, '30/1'), audioChannelCount: 2 } },
  '1080p30-stereo': { label: '1080p30 · Stereo', values: { video: video(1920, 1080, '30/1'), audioChannelCount: 2 } },
  '1080p60-stereo': { label: '1080p60 · Stereo', values: { video: video(1920, 1080, '60/1'), audioChannelCount: 2 } },
  '1080p30-8ch': { label: '1080p30 · 8-channel', values: { video: video(1920, 1080, '30/1'), audioChannelCount: 8 } },
};

/** Display label for a selectable profile id. */
export function testProfileLabel(id: SelectableTestProfileId): string {
  return TEST_PROFILES[id].label;
}

/** Resolve a profile id to the granular fields it writes (fresh objects). */
export function resolveTestProfile(id: SelectableTestProfileId): TestProfileValues {
  const p = TEST_PROFILES[id];
  return { video: { ...p.values.video }, audioChannelCount: p.values.audioChannelCount };
}

/**
 * Derive the active profile from stored values, or 'custom' if none matches. `audioChannelCount`
 * 0 is treated as 1 (mono) to match the host's clamp. A null video matches the host's 720p30
 * default, i.e. the "720p30 · ..." profiles by resolution.
 */
export function matchTestProfile(video: VideoFormat | null, audioChannelCount: number): TestProfileId {
  const channels = audioChannelCount > 1 ? audioChannelCount : 1;
  // null video → host default 720p30 NV12 (see TestModeDefaults.Video).
  const vf: VideoFormat = video ?? { width: 1280, height: 720, frameRate: '30/1', pixelFormat: 'NV12', bitDepth: 8 };
  const key = videoFormatKey(vf);
  for (const id of TEST_PROFILE_IDS) {
    const p = TEST_PROFILES[id].values;
    if (videoFormatKey(p.video) === key && p.audioChannelCount === channels) {
      return id;
    }
  }
  return 'custom';
}
```

- [ ] **Step 2: Commit** (build in Task 12)

```bash
git add clients/SourceAdminClient/src/lib/testProfiles.ts
git commit -m "feat(admin): test-profile preset table (UI-only, mirrors privacyPresets)"
```

---

## Task 12: Frontend — normalize defaults + profile dropdown

**Files:**
- Modify: `clients/SourceAdminClient/src/lib/configDefaults.ts`
- Modify: `clients/SourceAdminClient/src/pages/Capture/CapturePage.tsx`

- [ ] **Step 1: `configDefaults.ts` — add `TEST_MODE_DEFAULT` + normalize testMode**

Add `TestModeConfig` to the type import. Replace:

```typescript
import type {
  AudioPrivacyConfig,
  ConfidentialityConfig,
  InstrumentationConfig,
  SourceConfig,
} from '../api/contracts';
```

with:

```typescript
import type {
  AudioPrivacyConfig,
  ConfidentialityConfig,
  InstrumentationConfig,
  SourceConfig,
  TestModeConfig,
  VideoFormat,
} from '../api/contracts';
```

Then add the default constant after `AUDIO_PRIVACY_DEFAULT` (before `normalizeSourceConfig`):

```typescript
/**
 * Mirrors TestModeConfig C# first-run seed: 720p30 NV12 video, mono, no bursts. Only used to
 * backfill legacy on-disk configs written before testMode.video/audioChannelCount existed.
 */
export const TEST_MODE_DEFAULT: Pick<TestModeConfig, 'video' | 'audioChannelCount'> = {
  video: { width: 1280, height: 720, frameRate: '30/1', pixelFormat: 'NV12', bitDepth: 8 },
  audioChannelCount: 0,
};
```

Then backfill `testMode` inside `normalizeSourceConfig`. Replace:

```typescript
  if (out.audioPrivacy == null) {
    out = { ...out, audioPrivacy: { ...AUDIO_PRIVACY_DEFAULT } };
  }
  return out;
```

with:

```typescript
  if (out.audioPrivacy == null) {
    out = { ...out, audioPrivacy: { ...AUDIO_PRIVACY_DEFAULT } };
  }
  // testMode.video / audioChannelCount were added 2026-06-05; backfill from the default so the
  // profile dropdown has values to match against on configs written before they existed. Legacy
  // JSON lacks the keys (undefined at runtime even though the contract type says non-optional),
  // so read through a loose view that makes the keys optional — keeps `=== undefined` valid under
  // strict tsc and preserves an explicit null (null = "use host default").
  const tm = out.testMode as { video?: VideoFormat | null; audioChannelCount?: number };
  if (tm.video === undefined || tm.audioChannelCount === undefined) {
    out = {
      ...out,
      testMode: {
        ...out.testMode,
        video: tm.video === undefined ? { ...TEST_MODE_DEFAULT.video } : tm.video,
        audioChannelCount: tm.audioChannelCount ?? TEST_MODE_DEFAULT.audioChannelCount,
      },
    };
  }
  return out;
```

- [ ] **Step 2: `CapturePage.tsx` — import the profile helpers**

Replace:

```typescript
import {
  matchBlurPreset,
  matchVoicePreset,
  resolveBlurPreset,
  resolveVoicePreset,
  type PresetId,
} from '../../lib/privacyPresets';
```

with:

```typescript
import {
  matchBlurPreset,
  matchVoicePreset,
  resolveBlurPreset,
  resolveVoicePreset,
  type PresetId,
} from '../../lib/privacyPresets';
import {
  matchTestProfile,
  resolveTestProfile,
  testProfileLabel,
  TEST_PROFILE_IDS,
  type TestProfileId,
} from '../../lib/testProfiles';
```

- [ ] **Step 3: `CapturePage.tsx` — watch test-mode fields + derive active profile**

Replace:

```typescript
  const testModeEnabled = watch('testMode.enabled');
```

with:

```typescript
  const testModeEnabled = watch('testMode.enabled');
  const testModeVideo = watch('testMode.video');
  const testModeAudioChannels = watch('testMode.audioChannelCount');
  const testProfileId: TestProfileId = matchTestProfile(testModeVideo ?? null, testModeAudioChannels ?? 0);
```

- [ ] **Step 4: `CapturePage.tsx` — render the profile dropdown in the Test mode fieldset**

Replace:

```tsx
        <label className="checkbox">
          <input type="checkbox" {...register('testMode.enabled')} />
          <span>Use videotestsrc / audiotestsrc instead of physical capture</span>
        </label>
        <label className="field">
          <span>Burst interval (sec)</span>
```

with:

```tsx
        <label className="checkbox">
          <input type="checkbox" {...register('testMode.enabled')} />
          <span>Use videotestsrc / audiotestsrc instead of physical capture</span>
        </label>
        <label className="field">
          <span>Test profile</span>
          <select
            disabled={!testModeEnabled}
            value={testProfileId}
            onChange={(e) => {
              const id = e.target.value;
              if ((TEST_PROFILE_IDS as readonly string[]).includes(id)) {
                const v = resolveTestProfile(id as Exclude<TestProfileId, 'custom'>);
                setValue('testMode.video', v.video, { shouldDirty: true });
                setValue('testMode.audioChannelCount', v.audioChannelCount, { shouldDirty: true });
              }
            }}
          >
            {TEST_PROFILE_IDS.map((id) => (
              <option key={id} value={id}>{testProfileLabel(id)}</option>
            ))}
            {testProfileId === 'custom' && <option value="custom">Custom (from source.config.json)</option>}
          </select>
          <small className="field__hint">
            Synthetic source resolution / fps + audio channels. Independent of the physical
            capture device — works even with no camera/mic connected.
          </small>
        </label>
        <label className="field">
          <span>Burst interval (sec)</span>
```

- [ ] **Step 5: Build the admin client**

Run: `npm --prefix clients/SourceAdminClient run build`
Expected: tsc + vite build succeed with no type errors.

- [ ] **Step 6: Commit**

```bash
git add clients/SourceAdminClient/src/lib/configDefaults.ts clients/SourceAdminClient/src/pages/Capture/CapturePage.tsx
git commit -m "feat(admin): test-profile dropdown in Capture tab (presets-only)"
```

---

## Task 13: Docs — contracts.md + CLAUDE.md

**Files:**
- Modify: `docs/contracts.md`
- Modify: `CLAUDE.md`

- [ ] **Step 1: `contracts.md` — add the `testMode.video` row + refresh `testMode.enabled`**

Replace the `testMode.enabled` row (the line starting `| \`testMode.enabled\` | bool |`) and the line after it so the table reads:

```markdown
| `testMode.enabled` | bool | When `true`, capture is not opened and synthetic sources are used. Video — `videotestsrc pattern=18 (ball) → timeoverlay → clockoverlay` with the shape from `testMode.video` (or host-default 720p30 NV12 when `null`). Audio — `audiotestsrc 440 Hz` when `audioChannelCount≤1 && burstIntervalSec==0`; otherwise `appsrc` routing tones (300/500/.../1700 Hz). The shape comes from `testMode.*`, **not** from `capture.*.format` — test mode is independent of the physical hardware and works even with no camera/microphone (in test mode the runnability gate requires only `encoder.*.element`). |
| `testMode.video` | object \| null | Synthetic video format of the test source (`width`/`height`/`frameRate`/`pixelFormat`/`bitDepth` — the same shape as `capture.video.format`). `null` → host-default 720p30 NV12. Sets the videotestsrc resolution/fps, the RTSP consumer's ingress caps, and the encoder GOP in test mode. **Independent** of `capture.video.format`. UI: test-profile dropdown (presets-only). Meaningful only when `testMode.enabled==true`. |
| `testMode.audioChannelCount` | int | Default `0` (= 1, mono). Channel count of the synthetic audio. `0`/`1` → `audiotestsrc` 440 Hz (1 bar in preview levels). `2+` → multichannel `appsrc` routing tones (FFT routing per ADR-0009). **Independent** of `capture.audio.format.channelCount`. Only when `testMode.enabled==true`. |
```

- [ ] **Step 2: `CLAUDE.md` — note the test-mode hardware-independence invariant**

In the §"Architectural invariants" list, find the `Source capture pipeline — demand-driven…` bullet (the long ADR-0031 one). At the end of that bullet, before its closing, append one sentence:

```markdown
 **Test mode hardware-independent:** when `testMode.Enabled`, the source is synthetic (videotestsrc/audiotestsrc), its shape comes from `TestModeConfig.Video`/`AudioChannelCount` (resolved via `SourceConfigEffectiveFormat`), and runnability requires only `encoder.*.element` — `capture.*.deviceId`/`format` may be empty (no camera/microphone). The producer and the RTSP consumer read a single effective format, so the inter-pipe caps always agree.
```

- [ ] **Step 3: Commit**

```bash
git add docs/contracts.md CLAUDE.md
git commit -m "docs(test-mode): document testMode.video + hardware-independence invariant"
```

---

## Final verification

- [ ] **Step 1: Full solution build**

Run: `dotnet build --nologo`
Expected: `Build succeeded.` — 0 warnings / 0 errors across all projects.

- [ ] **Step 2: Integration suite (if not already green from Task 9)**

Run: `pwsh tests/run-source-tests.ps1 -Suite default`
Expected: all pass, exit 0.

- [ ] **Step 3: Operator host-smoke (manual)**

Hand off to the operator: enable test mode, pick each profile, confirm preview level-bar count matches the profile (mono → 1, stereo → 2, 8-ch → 8), confirm switching the physical video/audio device does not change the synthetic resolution/levels, and confirm test mode runs with no capture device selected.
