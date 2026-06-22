using System;
using System.IO;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RizoCast.Contracts.Source;
using Xunit;

namespace RizoCast.Source.IntegrationTests;

/// <summary>
/// Black-box integration test for the <c>/api/state/ws</c> single-state WebSocket
/// (ADR-0065, Task 1.5). Spawns a real <see cref="SourceHostFixture"/>, connects a
/// <see cref="ClientWebSocket"/>, reads the first frame and asserts it is a valid
/// <c>snapshot</c> envelope carrying all eight state slices.
///
/// <para>Follows the same per-test fixture-spawn pattern as <see cref="SourceApiTests"/>
/// — no shared collection fixture; each case owns its own host subprocess.</para>
/// </summary>
public sealed class StateFeedTests
{
    private static readonly string RunId = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");

    /// <summary>Three-layout resolution identical to <see cref="SourceApiTests.ResolveTestOutputDir"/>
    /// — kept local so the class is a self-contained post-mortem unit.</summary>
    private static string ResolveTestOutputDir(string testName)
    {
        var envBase = Environment.GetEnvironmentVariable("RIZOCAST_IT_OUTPUT");
        if (!string.IsNullOrEmpty(envBase))
            return Path.Combine(envBase, RunId, testName);
        var bundleRoot = SourceHostFixture.FindBundleRoot();
        if (bundleRoot is not null)
            return Path.Combine(bundleRoot, "runtime", RunId, testName);
        return Path.Combine(Path.GetTempPath(), "rizocast-it", RunId, testName);
    }

    /// <summary>
    /// Connects to <c>/api/state/ws</c> on a freshly-spawned Source.Host and asserts that
    /// the first WebSocket frame is a <c>snapshot</c> message whose <c>data</c> object
    /// carries all eight state slices: <c>config</c>, <c>sources</c>, <c>devices</c>,
    /// <c>catalog</c>, <c>monitors</c>, <c>detection</c>, <c>runtime</c> and <c>capture</c>.
    ///
    /// <para>Timeout is 15 s for the connect+receive — generous because the host needs to
    /// start GStreamer and run hardware detection before wiring the endpoint.</para>
    /// </summary>
    [Fact]
    public async Task StateWs_OnConnect_SendsSnapshotWithAllSlices()
    {
        var testName = nameof(StateWs_OnConnect_SendsSnapshotWithAllSlices);
        var tempRoot = ResolveTestOutputDir(testName);
        Directory.CreateDirectory(tempRoot);
        var configPath = Path.Combine(tempRoot, "source.config.json");

        var adminPort = SourceHostFixture.AllocateFreePort();
        var rtspPort = SourceHostFixture.AllocateFreePort();
        // Minimal test-source config — a single test-video + test-audio source composited
        // into one device (same shape that SourceApiTests uses; keeps the host lightweight).
        var config = ConfigBuilder.Build(
            layout: AudioLayout.OneByTwo,
            sourceChannelCount: 1,
            videoCodec: DeviceVideoCodec.H264,
            audioCodec: DeviceAudioCodec.Aac,
            adminPort: adminPort,
            rtspPort: rtspPort,
            burstIntervalSec: 0);
        ConfigBuilder.WriteTo(config, configPath);

        // Hard outer CTS covers host startup + WS connect + first frame.
        using var ctsHard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var host = await SourceHostFixture.LaunchAsync(testName, configPath, adminPort, ctsHard.Token);

        // Build the ws:// URI from the HttpClient's BaseAddress (http://127.0.0.1:<port>).
        // Replace scheme only — keep host and port as-is.
        var httpBase = host.Http.BaseAddress!.ToString().TrimEnd('/');
        var wsUri = new Uri(httpBase.Replace("http://", "ws://") + "/api/state/ws");

        // Allow 15 s for the WS handshake; the host is already healthy at this point so
        // the endpoint should respond immediately.
        using var ctsConnect = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(wsUri, ctsConnect.Token);

        // Accumulate the first message across fragments until EndOfMessage is true.
        // A single ReceiveAsync call is not guaranteed to return the entire message; a large
        // snapshot could arrive in multiple chunks, and JsonDocument.Parse would throw on a partial buffer.
        var buffer = new byte[64 * 1024];
        using var accumulated = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, ctsConnect.Token);
            if (result.MessageType == WebSocketMessageType.Close)
                Assert.Fail("WebSocket closed before the snapshot frame was received.");
            accumulated.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);

        Assert.Equal(WebSocketMessageType.Text, result.MessageType);
        Assert.True(accumulated.Length > 0, "First WebSocket frame was empty.");

        using var doc = JsonDocument.Parse(accumulated.ToArray());
        var root = doc.RootElement;

        // The envelope must carry type=snapshot.
        Assert.Equal("snapshot", root.GetProperty("type").GetString());

        // The data object must include all eight state slices.
        Assert.True(root.TryGetProperty("data", out var data),
            "snapshot frame is missing the 'data' property.");
        foreach (var slice in new[] { "config", "sources", "devices", "catalog", "monitors", "detection", "runtime", "capture" })
        {
            Assert.True(data.TryGetProperty(slice, out _),
                $"snapshot 'data' is missing the '{slice}' slice.");
        }

        // Clean close.
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "test done", CancellationToken.None);
    }
}
