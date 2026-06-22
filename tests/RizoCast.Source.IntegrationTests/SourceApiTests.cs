using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RizoCast.Contracts.Source;
using Xunit;

namespace RizoCast.Source.IntegrationTests;

/// <summary>
/// HTTP-API surface tests on the ADR-0057 split-pool contract: spawn Source.Host with a
/// pool+device config and probe <c>GET/PUT /api/config</c>, <c>GET /api/sources</c> and
/// <c>GET /api/devices</c> (projection + runnability verdict).
///
/// <para>
/// Pure config-projection coverage, independent of the media plane: the API surfaces never
/// require a mounted RTSP factory, so these cases stay green even when a device is not
/// runnable. The RTSP-wire coverage lives in <see cref="SourceRtspTests"/>.
/// </para>
/// </summary>
public sealed class SourceApiTests
{
    private static readonly string RunId = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");

    /// <summary>Same three-layout resolution as <c>SourceRtspTests.ResolveTestOutputDir</c> —
    /// kept locally (not shared) so each class stays a self-contained post-mortem unit.</summary>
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

    /// <summary>
    /// One end-to-end pass over the admin API on the split-pool config shape:
    /// <list type="number">
    /// <item><c>GET /api/config</c> round-trips the written pool + device document (full-document
    /// reads, ADR-0010).</item>
    /// <item><c>GET /api/sources</c> projects both pools with kinds <c>test-video</c>/<c>test-audio</c>
    /// (ADR-0057 (a)/(b) wire tokens).</item>
    /// <item><c>GET /api/devices</c> derives <c>/devices/&lt;name&gt;</c> mount path, computed
    /// <c>1-up</c> layout (ADR-0057 (e)) and a runnable=true verdict (test sources + pinned
    /// software encoder elements satisfy every <c>CheckDeviceRunnability</c> rule).</item>
    /// <item><c>PUT /api/config</c> with the read-back document → 200 <c>{}</c> (full-document
    /// write path stays alive against the reworked contract).</item>
    /// </list>
    /// </summary>
    [Fact]
    public async Task HttpApi_ConfigSourcesDevices_ProjectSplitPoolShape()
    {
        var testName = nameof(HttpApi_ConfigSourcesDevices_ProjectSplitPoolShape);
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

        using var ctsHard = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var host = await SourceHostFixture.LaunchAsync(testName, configPath, adminPort, ctsHard.Token);

        // 1. GET /api/config — the persisted document round-trips with the split pools intact.
        using var cfgResp = await host.Http.GetAsync("/api/config", ctsHard.Token);
        Assert.Equal(HttpStatusCode.OK, cfgResp.StatusCode);
        var cfgBody = await cfgResp.Content.ReadAsStringAsync(ctsHard.Token);
        using (var doc = JsonDocument.Parse(cfgBody))
        {
            var root = doc.RootElement;
            var videoSources = root.GetProperty("videoSources");
            Assert.Equal(1, videoSources.GetArrayLength());
            Assert.Equal("vs-it01", videoSources[0].GetProperty("id").GetString());
            Assert.Equal("test-video", videoSources[0].GetProperty("kind").GetString());
            var audioSources = root.GetProperty("audioSources");
            Assert.Equal(1, audioSources.GetArrayLength());
            Assert.Equal("as-it01", audioSources[0].GetProperty("id").GetString());
            Assert.Equal("test-audio", audioSources[0].GetProperty("kind").GetString());
            Assert.Equal(2, audioSources[0].GetProperty("testAudio").GetProperty("channelCount").GetInt32());
            var devices = root.GetProperty("devices");
            Assert.Equal(1, devices.GetArrayLength());
            Assert.Equal("live", devices[0].GetProperty("name").GetString());
            // Element-per-codec map (ADR-0057 (f)) — the deterministic software pins survive.
            Assert.Equal("x264enc", root.GetProperty("encoder").GetProperty("h264").GetProperty("element").GetString());
        }

        // 2. GET /api/sources — the split-pool projection (SourceListResponse envelope).
        using var sourcesResp = await host.Http.GetAsync("/api/sources", ctsHard.Token);
        Assert.Equal(HttpStatusCode.OK, sourcesResp.StatusCode);
        var sourcesBody = await sourcesResp.Content.ReadAsStringAsync(ctsHard.Token);
        using (var doc = JsonDocument.Parse(sourcesBody))
        {
            var root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("videoSources").GetArrayLength());
            Assert.Equal("vs-it01", root.GetProperty("videoSources")[0].GetProperty("id").GetString());
            Assert.Equal(1, root.GetProperty("audioSources").GetArrayLength());
            Assert.Equal("as-it01", root.GetProperty("audioSources")[0].GetProperty("id").GetString());
        }

        // 3. GET /api/devices — derived mount path + computed layout + runnability verdict.
        using var devicesResp = await host.Http.GetAsync("/api/devices", ctsHard.Token);
        Assert.Equal(HttpStatusCode.OK, devicesResp.StatusCode);
        var devicesBody = await devicesResp.Content.ReadAsStringAsync(ctsHard.Token);
        using (var doc = JsonDocument.Parse(devicesBody))
        {
            var entries = doc.RootElement.GetProperty("devices");
            Assert.Equal(1, entries.GetArrayLength());
            var entry = entries[0];
            Assert.Equal("/devices/live", entry.GetProperty("mountPath").GetString());
            // One video source → computed "1-up" wire token (ADR-0057 (e): layout derived, not stored).
            Assert.Equal("1-up", entry.GetProperty("computedLayout").GetString());
            // Test sources are hardware-free and the encoder elements are pinned, so the device
            // must be runnable (runnability is a config verdict, not a pipeline build).
            Assert.True(entry.GetProperty("runnable").GetBoolean(),
                $"Device expected runnable; missingFields={entry.GetProperty("missingFields").GetRawText()}");
            Assert.Equal(0, entry.GetProperty("missingFields").GetArrayLength());
        }

        // 4. PUT /api/config — full-document write of the read-back body answers 200 {}.
        using var putContent = new StringContent(cfgBody, Encoding.UTF8, "application/json");
        using var putResp = await host.Http.PutAsync("/api/config", putContent, ctsHard.Token);
        Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);
        Assert.Equal("{}", await putResp.Content.ReadAsStringAsync(ctsHard.Token));
    }
}
