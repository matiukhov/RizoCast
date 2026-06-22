using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using RizoCast.Contracts.Source;
using Xunit;

namespace RizoCast.Source.IntegrationTests;

/// <summary>
/// RTSP-wire integration tests: spawn Source.Host with a pool+device config, probe the
/// device RTSP mount (DESCRIBE / decode / burst capture).
///
/// <para>
/// All cases run against the ADR-0057 split-pool config shape (<see cref="ConfigBuilder"/> — test-video +
/// test-audio pool sources composited by a 1-up device) and probe the per-device mount
/// <c>/devices/live</c> (ADR-0044 multi-mount). Re-enabled in W10.9 I1 with the DeviceLaunchBuilder
/// rework; HTTP-API surface coverage lives in <see cref="SourceApiTests"/>.
/// </para>
/// </summary>
public sealed class SourceRtspTests
{
    private static readonly string RunId = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");

    /// <summary>
    /// Resolve the per-test output directory. Three layouts in priority order:
    /// <list type="number">
    /// <item><c>RIZOCAST_IT_OUTPUT</c> env var (set by <c>run-tests.ps1</c> to direct
    /// runs into <c>&lt;bundle&gt;\runtime\</c>) — output under
    /// <c>$RIZOCAST_IT_OUTPUT\&lt;runId&gt;\&lt;testName&gt;</c>.</item>
    /// <item>Portable test bundle layout detected via
    /// <see cref="SourceHostFixture.FindBundleRoot"/> — output under
    /// <c>&lt;bundle&gt;\runtime\&lt;runId&gt;\&lt;testName&gt;</c>.</item>
    /// <item>Dev workflow fallback — <c>%TEMP%\rizocast-it\&lt;runId&gt;\&lt;testName&gt;</c>.</item>
    /// </list>
    /// All three keep the same per-test sub-shape so post-hoc tooling (analysis
    /// scripts, log scrapers) doesn't have to branch on layout.
    /// </summary>
    private static string ResolveTestOutputDir(string testName)
    {
        var envBase = Environment.GetEnvironmentVariable("RIZOCAST_IT_OUTPUT");
        if (!string.IsNullOrEmpty(envBase))
        {
            return Path.Combine(envBase, RunId, testName);
        }
        var bundleRoot = SourceHostFixture.FindBundleRoot();
        if (bundleRoot is not null)
        {
            return Path.Combine(bundleRoot, "runtime", RunId, testName);
        }
        return Path.Combine(Path.GetTempPath(), "rizocast-it", RunId, testName);
    }

    [Fact]
    public async Task Smoke_H264Aac_Stereo_Describes()
    {
        // Per-test temp tree: <tmp>/rizocast-it/<runId>/<testName>/. Survives a failed
        // run for post-mortem (host-stdout.log, host-stderr.log, source.config.json
        // all live here).
        var testName = nameof(Smoke_H264Aac_Stereo_Describes);
        var tempRoot = ResolveTestOutputDir(testName);
        Directory.CreateDirectory(tempRoot);
        var configPath = Path.Combine(tempRoot, "source.config.json");

        var adminPort = SourceHostFixture.AllocateFreePort();
        var rtspPort = SourceHostFixture.AllocateFreePort();
        var config = ConfigBuilder.Build(
            layout: AudioLayout.OneByTwo,
            sourceChannelCount: 2,
            videoCodec: DeviceVideoCodec.H264,
            audioCodec: DeviceAudioCodec.Aac,
            adminPort: adminPort,
            rtspPort: rtspPort,
            burstIntervalSec: 0); // smoke doesn't need bursts
        ConfigBuilder.WriteTo(config, configPath);

        using var ctsHard = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var host = await SourceHostFixture.LaunchAsync(testName, configPath, adminPort, ctsHard.Token);

        // NB: /api/runtime/start is a passive status endpoint in Phase 1b+
        // (CLAUDE.md §«demand-driven, ref-counted, producer + per-consumer pipelines»).
        // The RTSP factory is mounted at startup; the state machine only transitions to
        // `running` once a consumer (preview HTTP request or RTSP client) acquires the
        // pipeline. A DESCRIBE alone doesn't acquire — that's a SETUP+PLAY responsibility
        // — so the smoke test stops at the factory-mount level.
        //
        // RTSP DESCRIBE on the dynamic port. The retry loop accommodates the brief
        // window between Source.Host's `/healthz` (Kestrel is bound) and the GStreamer
        // RTSP server having finished its own bind + factory mount — usually a few
        // hundred milliseconds, occasionally up to several seconds on a cold machine
        // because hardware-detection bootstrap runs on the same start-up path.
        RtspDescribe.DescribeResult? describe = null;
        Exception? lastError = null;
        var rtspDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < rtspDeadline)
        {
            try
            {
                describe = await RtspDescribe.DescribeAsync("127.0.0.1", rtspPort, "/devices/live", ctsHard.Token);
                break;
            }
            catch (Exception ex) when (DateTime.UtcNow < rtspDeadline)
            {
                lastError = ex;
                await Task.Delay(250, ctsHard.Token);
            }
        }

        Assert.True(describe is not null,
            $"RTSP DESCRIBE never succeeded within timeout. Last error: {lastError?.GetType().Name}: {lastError?.Message}");
        Assert.Equal(200, describe!.StatusCode);
        Assert.Equal(1, describe.VideoTrackCount);
        // Layout 1x2 → 1 audio track. Multi-track layouts (2x4, 4x4, ...) emit more, but
        // Wave 3 only smoke-tests the simplest case.
        Assert.Equal(1, describe.AudioTrackCount);
        // SDP should announce the H.264 RTP profile name (case-insensitive — gst-rtsp-
        // server emits uppercase but consumer parsers are lenient).
        Assert.Contains("H264", describe.Sdp, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Audio-only virtual device (ADR-0058, W10.12): a device with 0 video sources + 1 test-audio
    /// source mounts at <c>/devices/live</c> with an audio-only RTSP launch — no compositor / video
    /// encoder, audio occupies <c>pay0</c>. Asserts (1) the device projects runnable with 0 video
    /// sources via <c>GET /api/devices</c>; (2) DESCRIBE yields exactly one <c>m=audio</c> and zero
    /// <c>m=video</c>; (3) PLAY decodes audio RTP caps (encoding + channel count). Hardware-independent
    /// (synthetic test-audio — same as the testmode cases).
    /// </summary>
    [Fact]
    public async Task AudioOnly_TestAudio_Mounts_AudioOnlySdp()
    {
        var testName = nameof(AudioOnly_TestAudio_Mounts_AudioOnlySdp);
        var tempRoot = ResolveTestOutputDir(testName);
        Directory.CreateDirectory(tempRoot);
        var configPath = Path.Combine(tempRoot, "source.config.json");

        var adminPort = SourceHostFixture.AllocateFreePort();
        var rtspPort = SourceHostFixture.AllocateFreePort();
        var config = ConfigBuilder.Build(
            layout: AudioLayout.OneByTwo,
            sourceChannelCount: 2,
            videoCodec: DeviceVideoCodec.H264,
            audioCodec: DeviceAudioCodec.Aac,
            adminPort: adminPort,
            rtspPort: rtspPort,
            burstIntervalSec: 0,
            audioOnly: true); // ADR-0058: device.VideoSourceIds = [] → audio-only mount.
        ConfigBuilder.WriteTo(config, configPath);

        using var ctsHard = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        await using var host = await SourceHostFixture.LaunchAsync(testName, configPath, adminPort, ctsHard.Token);

        // 1. GET /api/devices — the audio-only device must project runnable (the runnability floor
        //    relaxed to "≥1 of video/audio" in AO.1) with 0 video sources and ≥1 audio source.
        using (var devicesResp = await host.Http.GetAsync("/api/devices", ctsHard.Token))
        {
            Assert.Equal(System.Net.HttpStatusCode.OK, devicesResp.StatusCode);
            var body = await devicesResp.Content.ReadAsStringAsync(ctsHard.Token);
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var device = doc.RootElement.GetProperty("devices")[0];
            Assert.True(device.GetProperty("runnable").GetBoolean(),
                $"Audio-only device should be runnable; missingFields=[{device.GetProperty("missingFields")}]. Body: {body}");
            Assert.Equal(0, device.GetProperty("device").GetProperty("videoSourceIds").GetArrayLength());
            Assert.Equal(1, device.GetProperty("device").GetProperty("audioSourceIds").GetArrayLength());
        }

        // 2. DESCRIBE — audio-only SDP: exactly one m=audio, zero m=video.
        RtspDescribe.DescribeResult? describe = null;
        Exception? lastError = null;
        var rtspDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < rtspDeadline)
        {
            try
            {
                describe = await RtspDescribe.DescribeAsync("127.0.0.1", rtspPort, "/devices/live", ctsHard.Token);
                break;
            }
            catch (Exception ex) when (DateTime.UtcNow < rtspDeadline)
            {
                lastError = ex;
                await Task.Delay(250, ctsHard.Token);
            }
        }

        Assert.True(describe is not null,
            $"RTSP DESCRIBE never succeeded for audio-only mount. Last error: {lastError?.GetType().Name}: {lastError?.Message}");
        Assert.Equal(200, describe!.StatusCode);
        Assert.Equal(0, describe.VideoTrackCount); // No video lane (ADR-0058) → no m=video.
        Assert.Equal(1, describe.AudioTrackCount); // 2-channel test-audio → one ≤4-ch track at pay0.
        // Independent line-anchored check on the raw SDP — "m=video" only matters as a media line start
        // (CRLF-prefixed per RFC 4566), not as an incidental substring inside an a=/description line.
        Assert.DoesNotContain("\r\nm=video", describe.Sdp, StringComparison.Ordinal);

        // 3. PLAY — decode the audio RTP caps (no video stream present).
        await using var probe = new RtspProbe($"rtsp://127.0.0.1:{rtspPort}/devices/live");
        await probe.StartAsync(TimeSpan.FromSeconds(20), ctsHard.Token);
        // Poll for the audio caps: an audio-only mount has no video-keyframe gate (ADR-0033 audio
        // probe self-latches), but rtspsrc still needs to negotiate the single audio stream — give it
        // up to ~10 s rather than a fixed sleep so a cold pipeline doesn't flake.
        var audioDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < audioDeadline && probe.AudioEncoding is null)
        {
            await Task.Delay(250, ctsHard.Token);
        }
        await Task.Delay(TimeSpan.FromSeconds(1), ctsHard.Token); // let a few channel buffers accumulate
        await probe.StopAsync();

        Assert.Equal("MPEG4-GENERIC", probe.AudioEncoding); // AAC over RTP.
        Assert.Equal(2, probe.AudioChannelCount);
        Assert.Equal(48000, probe.AudioSampleRate);
        Assert.Null(probe.VideoEncoding); // No video stream on an audio-only mount.
    }

    [Fact]
    public async Task Smoke_TestMode_NoCaptureHardware_Describes()
    {
        // Operator constraint (2026-06-05): a box may have NO camera/mic. Under the ADR-0057 (b)
        // pool model, test-source kinds never carry a deviceId or capture format, so the default
        // ConfigBuilder output IS the hardware-free config — there is no separate "no hardware"
        // config path anymore. The case is retained as the no-hardware regression canary: the
        // config is identical to the nominal smoke, but the assertion INTENT is that RTSP serves
        // with zero capture hardware present (guards any future runnability gate regressing into
        // requiring device enumeration for test sources).
        var testName = nameof(Smoke_TestMode_NoCaptureHardware_Describes);
        var tempRoot = ResolveTestOutputDir(testName);
        Directory.CreateDirectory(tempRoot);
        var configPath = Path.Combine(tempRoot, "source.config.json");

        var adminPort = SourceHostFixture.AllocateFreePort();
        var rtspPort = SourceHostFixture.AllocateFreePort();
        var config = ConfigBuilder.Build(
            layout: AudioLayout.OneByTwo,
            sourceChannelCount: 2,
            videoCodec: DeviceVideoCodec.H264,
            audioCodec: DeviceAudioCodec.Aac,
            adminPort: adminPort,
            rtspPort: rtspPort,
            burstIntervalSec: 0); // default (non-live) build = test sources only, no deviceIds (ADR-0057 (b))
        ConfigBuilder.WriteTo(config, configPath);

        using var ctsHard = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var host = await SourceHostFixture.LaunchAsync(testName, configPath, adminPort, ctsHard.Token);

        RtspDescribe.DescribeResult? describe = null;
        Exception? lastError = null;
        var rtspDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < rtspDeadline)
        {
            try
            {
                describe = await RtspDescribe.DescribeAsync("127.0.0.1", rtspPort, "/devices/live", ctsHard.Token);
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

    /// <summary>
    /// Wave 4 routing verification: layout 1x2 with sourceChannelCount=2 is the
    /// passthrough cyclic-fill case — target ch0 should carry the 300 Hz routing tone
    /// (source ch0) and target ch1 should carry 500 Hz (source ch1). Decoded F32LE
    /// samples from the RTSP probe are FFT'd to extract the per-channel dominant
    /// frequency and asserted against expectation within a 20 Hz tolerance.
    /// </summary>
    [Fact]
    public async Task Routing_H264Aac_OneByTwo_Stereo_FftPeaksMatchPlan()
    {
        var testName = nameof(Routing_H264Aac_OneByTwo_Stereo_FftPeaksMatchPlan);
        var tempRoot = ResolveTestOutputDir(testName);
        Directory.CreateDirectory(tempRoot);
        var configPath = Path.Combine(tempRoot, "source.config.json");

        var adminPort = SourceHostFixture.AllocateFreePort();
        var rtspPort = SourceHostFixture.AllocateFreePort();
        var config = ConfigBuilder.Build(
            layout: AudioLayout.OneByTwo,
            sourceChannelCount: 2,
            videoCodec: DeviceVideoCodec.H264,
            audioCodec: DeviceAudioCodec.Aac,
            adminPort: adminPort,
            rtspPort: rtspPort,
            burstIntervalSec: 0);
        ConfigBuilder.WriteTo(config, configPath);

        using var ctsHard = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        await using var host = await SourceHostFixture.LaunchAsync(testName, configPath, adminPort, ctsHard.Token);

        // Open the probe. The act of moving rtspsrc to PLAYING is what triggers the
        // Source's lifecycle to acquire hardware (passive runtime/start aside —
        // the consumer attaches via RTSP SETUP+PLAY inside rtspsrc).
        await using var probe = new RtspProbe($"rtsp://127.0.0.1:{rtspPort}/devices/live");
        await probe.StartAsync(TimeSpan.FromSeconds(20), ctsHard.Token);

        // Accumulate samples. 4 s gives plenty of margin over the 4096-sample FFT
        // window (≈85 ms) and covers any startup audio gating delays (ADR-0023's
        // valve doesn't open until the first video buffer; allow worst-case 1-2 s
        // for that on a cold pipeline).
        await Task.Delay(TimeSpan.FromSeconds(4), ctsHard.Token);
        await probe.StopAsync();

        Assert.Equal("MPEG4-GENERIC", probe.AudioEncoding);
        Assert.Equal(2, probe.AudioChannelCount);
        Assert.Equal(48000, probe.AudioSampleRate);
        Assert.True(probe.VideoFrameCount > 0,
            $"No video frames decoded — expected ≥ 1 over the 4 s capture window. Video encoding={probe.VideoEncoding ?? "<null>"}.");

        var ch0 = probe.GetAudioChannelSamples(0);
        var ch1 = probe.GetAudioChannelSamples(1);
        Assert.True(ch0.Length >= FftAnalyzer.WindowSize,
            $"Channel 0 collected only {ch0.Length} samples — need ≥ {FftAnalyzer.WindowSize}.");
        Assert.True(ch1.Length >= FftAnalyzer.WindowSize,
            $"Channel 1 collected only {ch1.Length} samples — need ≥ {FftAnalyzer.WindowSize}.");

        var freq0 = FftAnalyzer.DetectDominantFrequency(ch0, probe.AudioSampleRate);
        var freq1 = FftAnalyzer.DetectDominantFrequency(ch1, probe.AudioSampleRate);

        // Routing plan: TestModeFrequencies[k mod 2] for target k. Source channels
        // = 2 so target ch0 = freq[0] = 300 Hz, target ch1 = freq[1] = 500 Hz.
        // Tolerance 20 Hz comfortably accommodates FFT bin width (~12 Hz) +
        // AAC quantization wobble.
        Assert.InRange(freq0, 280.0, 320.0);
        Assert.InRange(freq1, 480.0, 520.0);
    }

    /// <summary>
    /// Wave 5 burst-aligned frame capture. Runs ~25 seconds with bursts every 5 s on
    /// wall-clock boundaries (0/5/10/15/20/25/30/35/40/45/50/55 seconds of each
    /// minute), expects ≥ 3 bursts captured, verifies the BMP files exist on disk and
    /// the JSON-Lines metadata has consistent record count + correctly-shaped fields.
    ///
    /// <para>
    /// 5-second interval (not the suite default 10) is chosen for the test so we get
    /// multiple bursts in a single ~25 s test run regardless of where the wall clock
    /// happens to land at startup. The host's burst injector reads the same wall clock
    /// → bursts emit on exact 5-second boundaries, so the probe sees 3-5 bursts in any
    /// 25-second window.
    /// </para>
    /// </summary>
    [Fact]
    public async Task BurstCapture_H264Aac_OneByTwo_Stereo_CapturesFramesAndJsonl()
    {
        var testName = nameof(BurstCapture_H264Aac_OneByTwo_Stereo_CapturesFramesAndJsonl);
        var tempRoot = ResolveTestOutputDir(testName);
        Directory.CreateDirectory(tempRoot);
        var configPath = Path.Combine(tempRoot, "source.config.json");
        var outputDir = Path.Combine(tempRoot, "bursts");
        Directory.CreateDirectory(outputDir);

        var adminPort = SourceHostFixture.AllocateFreePort();
        var rtspPort = SourceHostFixture.AllocateFreePort();
        var config = ConfigBuilder.Build(
            layout: AudioLayout.OneByTwo,
            sourceChannelCount: 2,
            videoCodec: DeviceVideoCodec.H264,
            audioCodec: DeviceAudioCodec.Aac,
            adminPort: adminPort,
            rtspPort: rtspPort,
            burstIntervalSec: 5);
        ConfigBuilder.WriteTo(config, configPath);

        using var ctsHard = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var host = await SourceHostFixture.LaunchAsync(testName, configPath, adminPort, ctsHard.Token);

        var ringBuffer = new VideoFrameRingBuffer(capacity: 60);
        var capture = new BurstCapture(outputDir, ringBuffer);
        await using var probe = new RtspProbe(
            $"rtsp://127.0.0.1:{rtspPort}/devices/live",
            videoRingBuffer: ringBuffer,
            burstCapture: capture);
        await probe.StartAsync(TimeSpan.FromSeconds(20), ctsHard.Token);

        // 25 s capture window — at 5 s burst interval, covers at least 3 full burst
        // cycles regardless of where the wall clock lands at startup. Margin allows
        // for the first 1-2 s of producer-pipeline warmup where no buffers flow.
        await Task.Delay(TimeSpan.FromSeconds(25), ctsHard.Token);
        await probe.StopAsync();

        Assert.True(capture.BurstCount >= 3,
            $"Expected ≥ 3 bursts captured over 25 s @ 5 s interval, observed {capture.BurstCount}.");

        // BMP files: one per burst, sequentially numbered.
        for (var i = 1; i <= capture.BurstCount; i++)
        {
            var bmpPath = Path.Combine(outputDir, $"burst-{i:D4}.bmp");
            Assert.True(File.Exists(bmpPath), $"Expected BMP file {bmpPath} for burst #{i}.");
            // Minimum BMP size: header (54) + at least one row. A 1280x720 BGR raw is
            // ≈ 2.7 MB; we just check it's non-trivial.
            Assert.True(new FileInfo(bmpPath).Length > 1024,
                $"BMP file {bmpPath} is suspiciously small ({new FileInfo(bmpPath).Length} bytes).");
        }

        // JSON-Lines metadata: one record per burst, lines are valid JSON.
        var jsonlPath = Path.Combine(outputDir, "bursts.jsonl");
        Assert.True(File.Exists(jsonlPath), $"bursts.jsonl not written at {jsonlPath}.");
        var lines = await File.ReadAllLinesAsync(jsonlPath, ctsHard.Token);
        Assert.Equal(capture.BurstCount, lines.Length);
        foreach (var line in lines)
        {
            Assert.StartsWith("{\"burstIndex\":", line);
            Assert.Contains("\"audio\":", line);
            Assert.Contains("\"video\":", line);
            Assert.Contains("\"drift\":", line);
        }
    }

    /// <summary>
    /// Wave 6 configurable entry: reads test parameters from environment variables so
    /// the <c>tests/run-source-tests.ps1</c> wrapper can drive any (layout, preset,
    /// duration, burst-interval) combination without recompiling. When invoked outside
    /// the wrapper (env vars unset) the test is a no-op that reports "skipped via Skip".
    /// </summary>
    /// <remarks>
    /// Environment variables (all optional unless noted):
    /// <list type="bullet">
    /// <item><c>RIZOCAST_IT_LAYOUT</c>: layout token (e.g. <c>1x2</c>, <c>2x4</c>). Required.</item>
    /// <item><c>RIZOCAST_IT_PRESET</c>: <c>h264-aac</c> or <c>av1-opus</c>. Required.</item>
    /// <item><c>RIZOCAST_IT_SOURCE_CHANNELS</c>: int 1..8. Default 2.</item>
    /// <item><c>RIZOCAST_IT_DURATION_SEC</c>: int. Default 5.</item>
    /// <item><c>RIZOCAST_IT_BURST_INTERVAL_SEC</c>: int. Default 0 (no bursts).</item>
    /// <item><c>RIZOCAST_IT_OUTPUT</c>: output dir for BMP + JSONL artifacts. Default = temp tree.</item>
    /// <item><c>RIZOCAST_IT_MAX_DRIFT_MS</c>: optional pass/fail threshold for |ptsDeltaMs|.</item>
    /// <item><c>RIZOCAST_IT_LIVE_HARDWARE</c>: <c>true</c>/<c>1</c> = switch off test-mode source and enable real-hardware instrumentation (overlay + burst). Operator must have valid device IDs in the source config — see <c>run-source-tests.ps1 -LiveHardware</c> docstring.</item>
    /// </list>
    /// </remarks>
    [Fact]
    public async Task Configurable_FromEnv()
    {
        var layoutToken = Environment.GetEnvironmentVariable("RIZOCAST_IT_LAYOUT");
        var presetToken = Environment.GetEnvironmentVariable("RIZOCAST_IT_PRESET");
        if (string.IsNullOrEmpty(layoutToken) || string.IsNullOrEmpty(presetToken))
        {
            // No env-driven run requested → no-op. xUnit's Skip API would be cleaner but
            // the test name still appears in CI output as "no env config — skipped"
            // which is good signal for operators that the wrapper isn't wired up.
            return;
        }

        var layout = layoutToken switch
        {
            "1x2" => AudioLayout.OneByTwo,
            "1x4" => AudioLayout.OneByFour,
            "1x8" => AudioLayout.OneByEight,
            "2x4" => AudioLayout.TwoByFour,
            "2x8" => AudioLayout.TwoByEight,
            "4x4" => AudioLayout.FourByFour,
            "4x8" => AudioLayout.FourByEight,
            _ => throw new ArgumentException($"Unsupported RIZOCAST_IT_LAYOUT '{layoutToken}'. Valid: 1x2,1x4,1x8,2x4,2x8,4x4,4x8."),
        };
        // ADR-0057 (f): the coupled EncoderPreset is deleted — the wrapper's preset token maps
        // onto the per-device codec pair (any mix is valid in the contract; the wrapper keeps
        // offering the two canonical pairs).
        var (videoCodec, audioCodec) = presetToken switch
        {
            "h264-aac" => (DeviceVideoCodec.H264, DeviceAudioCodec.Aac),
            "av1-opus" => (DeviceVideoCodec.Av1, DeviceAudioCodec.Opus),
            _ => throw new ArgumentException($"Unsupported RIZOCAST_IT_PRESET '{presetToken}'. Valid: h264-aac, av1-opus."),
        };
        var sourceChannels = int.Parse(Environment.GetEnvironmentVariable("RIZOCAST_IT_SOURCE_CHANNELS") ?? "2", CultureInfo.InvariantCulture);
        var durationSec = int.Parse(Environment.GetEnvironmentVariable("RIZOCAST_IT_DURATION_SEC") ?? "5", CultureInfo.InvariantCulture);
        var burstIntervalSec = int.Parse(Environment.GetEnvironmentVariable("RIZOCAST_IT_BURST_INTERVAL_SEC") ?? "0", CultureInfo.InvariantCulture);
        var maxDriftMsEnv = Environment.GetEnvironmentVariable("RIZOCAST_IT_MAX_DRIFT_MS");
        double? maxDriftMs = string.IsNullOrEmpty(maxDriftMsEnv) ? null : double.Parse(maxDriftMsEnv, CultureInfo.InvariantCulture);
        // Live-hardware mode: switches off the test-mode synthetic source and enables
        // instrumentation overlay + burst on the real producer pipeline. Operator must
        // have a valid source config (real device IDs from a prior detection run); see
        // the run-source-tests.ps1 -LiveHardware docstring for the workflow. Accepts
        // 'true' / '1' (case-insensitive) so both shell idioms work.
        var liveHardwareEnv = Environment.GetEnvironmentVariable("RIZOCAST_IT_LIVE_HARDWARE");
        var liveHardware = string.Equals(liveHardwareEnv, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(liveHardwareEnv, "1", StringComparison.Ordinal);

        // Per-case output dir: <resolved-base>\<caseName>\. ResolveTestOutputDir lands
        // us in either RIZOCAST_IT_OUTPUT (PS wrapper), bundle's runtime\, or %TEMP%
        // — the caseName subfolder differentiates multiple Configurable_FromEnv runs
        // within a single RunId.
        var caseName = $"{layoutToken}-{presetToken}-src{sourceChannels}-dur{durationSec}s-burst{burstIntervalSec}s";
        var outputDir = Path.Combine(ResolveTestOutputDir("Configurable_FromEnv"), caseName);
        Directory.CreateDirectory(outputDir);

        var tempRoot = outputDir;
        var configPath = Path.Combine(tempRoot, "source.config.json");

        var adminPort = SourceHostFixture.AllocateFreePort();
        var rtspPort = SourceHostFixture.AllocateFreePort();
        var config = ConfigBuilder.Build(layout, sourceChannels, videoCodec, audioCodec, adminPort, rtspPort, burstIntervalSec, liveHardware: liveHardware);
        ConfigBuilder.WriteTo(config, configPath);

        // Hard timeout = duration + 2 minutes for startup + teardown overhead. Long
        // measurement runs (60 min) inherit the same +2 min overhead bound.
        using var ctsHard = new CancellationTokenSource(TimeSpan.FromSeconds(durationSec) + TimeSpan.FromMinutes(2));
        await using var host = await SourceHostFixture.LaunchAsync("Configurable_FromEnv", configPath, adminPort, ctsHard.Token);

        VideoFrameRingBuffer? ringBuffer = null;
        BurstCapture? capture = null;
        if (burstIntervalSec > 0)
        {
            ringBuffer = new VideoFrameRingBuffer(capacity: 60);
            capture = new BurstCapture(outputDir, ringBuffer);
        }

        await using var probe = new RtspProbe($"rtsp://127.0.0.1:{rtspPort}/devices/live", ringBuffer, capture);
        await probe.StartAsync(TimeSpan.FromSeconds(20), ctsHard.Token);
        await Task.Delay(TimeSpan.FromSeconds(durationSec), ctsHard.Token);
        await probe.StopAsync();

        // Basic invariants the wrapper relies on for exit-code-driven CI gating.
        Assert.True(probe.AudioChannelCount > 0,
            $"No audio decoded — encoding={probe.AudioEncoding ?? "<null>"}.");

        // Drift assertion only when explicitly requested. Default is data-collection
        // only (always PASS if probe drained without exceptions) per test plan §F.3.
        if (maxDriftMs.HasValue && capture is not null && File.Exists(Path.Combine(outputDir, "bursts.jsonl")))
        {
            var lines = await File.ReadAllLinesAsync(Path.Combine(outputDir, "bursts.jsonl"), ctsHard.Token);
            foreach (var line in lines)
            {
                // Extract drift.ptsDeltaMs via regex-free substring scan — the field is
                // always the last numeric value in the line per our hand-rolled writer.
                var marker = "\"ptsDeltaMs\":";
                var idx = line.IndexOf(marker, StringComparison.Ordinal);
                if (idx < 0) continue;
                var start = idx + marker.Length;
                var end = line.IndexOf('}', start);
                if (end < 0) continue;
                var driftStr = line[start..end];
                var drift = double.Parse(driftStr, CultureInfo.InvariantCulture);
                Assert.True(Math.Abs(drift) <= maxDriftMs.Value,
                    $"Drift {drift:F1} ms exceeded RIZOCAST_IT_MAX_DRIFT_MS={maxDriftMs:F1} ms. Line: {line}");
            }
        }
    }
}
