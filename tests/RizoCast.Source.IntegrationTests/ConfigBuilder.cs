using System.IO;
using System.Text.Json;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Source;

namespace RizoCast.Source.IntegrationTests;

/// <summary>
/// Programmatic <see cref="SourceConfig"/> builder for integration tests, on the ADR-0057
/// split-pool contract: a <c>test-video</c> + <c>test-audio</c> pool (or placeholder
/// local-capture/mic sources for live hardware) composited by one 1-up virtual device
/// mounted at <c>/devices/live</c>.
///
/// <para>
/// <b>Rework status (W10.8 H3):</b> the fixture is fully migrated to the split-pool shape and
/// the RTSP probe call sites target <c>/devices/live</c>; the RTSP-wire tests themselves stay
/// skipped until the W10.9 I1 device-mount rework un-stubs <c>DeviceLaunchBuilder</c> (see
/// <see cref="SourceRtspTests"/>). The <c>layout</c> parameter is retained ONLY for
/// run-source-tests.ps1 call-site compatibility and is intentionally ignored — the
/// <c>audio.layout</c> contract died with ADR-0057 (i); the device's audio shape is now the
/// plain concatenation of its source channel counts (<paramref name="sourceChannelCount"/>),
/// chunked into ≤4-ch tracks by the composition layer.
/// </para>
///
/// <para>
/// <b>Software-only encoders.</b> <c>x264enc</c> (H.264), <c>rav1enc</c> (AV1),
/// <c>avenc_aac</c> (AAC) and <c>opusenc</c> (Opus) are pinned so the encode path is
/// deterministic across machines — GPU encoder availability varies by host hardware and
/// would make CI runs non-reproducible.
/// </para>
/// </summary>
internal static class ConfigBuilder
{
    /// <summary>
    /// Build a <see cref="SourceConfig"/> for the given test parameters. The returned
    /// document is serialised via <see cref="WriteTo"/>.
    ///
    /// <para>
    /// <b>Live-hardware variant.</b> When <paramref name="liveHardware"/> is <c>true</c>, the
    /// pool carries placeholder local-capture/mic sources instead of test sources, and the
    /// device's processing block enables overlay + burst instrumentation. Device IDs stay as
    /// <c>test:</c>-prefixed placeholders; the run fails at mount unless the operator's
    /// config/seeder pre-populated real device IDs (see <c>run-source-tests.ps1 -LiveHardware</c>).
    /// </para>
    /// </summary>
    /// <param name="layout">Legacy layout token — retained for run-source-tests.ps1 call-site
    /// compatibility, intentionally ignored (ADR-0057 (i) deleted <c>audio.layout</c>; the device
    /// audio shape derives from the source channel counts).</param>
    /// <param name="sourceChannelCount">Channel count of the synthetic test-audio source (or the placeholder mic profile).</param>
    /// <param name="videoCodec">Device video codec (ADR-0057 (f) — replaces the deleted <c>EncoderPreset</c> video lane).</param>
    /// <param name="audioCodec">Device audio codec (the audio lane; any mix with <paramref name="videoCodec"/> is valid).</param>
    /// <param name="adminPort">Dynamic admin (Kestrel) port allocated by the fixture. Source.Host
    /// reads the listener binding from the config file (Program.cs ReadListenerBinding), so a
    /// per-test port avoids colliding with an operator bundle holding the default 5444.</param>
    /// <param name="rtspPort">Dynamic RTSP port allocated by the fixture.</param>
    /// <param name="burstIntervalSec">Device-level burst instrumentation interval; 0 = off (ADR-0057 (c): burst is per-device, no test-mode-native burst).</param>
    /// <param name="liveHardware">Use placeholder real-hardware sources instead of test sources.
    /// When <c>false</c> (default), the config is hardware-free by construction: test-source kinds
    /// never carry a deviceId or capture format (ADR-0057 (b)).</param>
    /// <param name="audioOnly">When <c>true</c>, the device carries 0 video sources (its
    /// <see cref="VirtualDevice.VideoSourceIds"/> is empty) and only the test-audio source — exercising
    /// the audio-only mount (ADR-0058): the RTSP launch has no video lane and audio occupies pay0..N-1,
    /// so DESCRIBE yields exactly one <c>m=audio</c> and zero <c>m=video</c>. The video pool source is
    /// still declared (unreferenced) so the rest of the config shape is unchanged.</param>
    public static SourceConfig Build(
        AudioLayout layout,
        int sourceChannelCount,
        DeviceVideoCodec videoCodec,
        DeviceAudioCodec audioCodec,
        int adminPort,
        int rtspPort,
        int burstIntervalSec,
        bool liveHardware = false,
        bool audioOnly = false)
    {
        _ = layout; // Intentionally ignored — see the <param name="layout"/> note (ADR-0057 (i)).

        var channels = sourceChannelCount > 0 ? sourceChannelCount : 2;

        // Video pool: a synthetic test-video source (always runnable), or a placeholder
        // local-capture source for the live-hardware variant.
        VideoPoolSource videoSource = liveHardware
            ? new VideoPoolSource
            {
                Id = "vs-it01",
                Name = "IT live video",
                Kind = VideoSourceKind.LocalCapture,
                DeviceId = "test:video:0",
                VideoFormat = TestSourceDefaults.Video,
            }
            : new VideoPoolSource
            {
                Id = "vs-it01",
                Name = "Test video 1",
                Kind = VideoSourceKind.TestVideo,
                // 1280×720@30 NV12 — the suite baseline (TestSourceDefaults mirrors the old test-mode default).
                TestVideo = new TestVideoConfig { Video = TestSourceDefaults.Video },
            };

        AudioPoolSource audioSource = liveHardware
            ? new AudioPoolSource
            {
                Id = "as-it01",
                Name = "IT live mic",
                Kind = AudioSourceKind.Mic,
                DeviceId = "test:audio:0",
                AudioFormat = new AudioFormat
                {
                    SampleRate = 48000,
                    ChannelCount = channels,
                    SampleFormat = SampleFormat.S16Le,
                },
            }
            : new AudioPoolSource
            {
                Id = "as-it01",
                Name = "Test audio 1",
                Kind = AudioSourceKind.TestAudio,
                TestAudio = new TestAudioConfig { ChannelCount = channels },
            };

        return new SourceConfig
        {
            Listener = new ListenerConfig
            {
                // Per-test dynamic admin port — Source.Host binds Kestrel from this config slice
                // (Program.cs ReadListenerBinding), so the suite no longer competes for the default
                // 5444 with an operator bundle running on the same machine. Tests stay serial via
                // xunit.runner.json anyway (each case spawns a full host + GStreamer runtime).
                BindAddress = "127.0.0.1",
                Port = adminPort,
            },
            Auth = new AuthConfig { Mode = AuthMode.Disabled },
            Tls = null,
            VideoSources = new[] { videoSource },
            AudioSources = new[] { audioSource },
            Devices = new[]
            {
                new VirtualDevice
                {
                    // Mounted at /devices/live (ADR-0044 multi-mount) — the RTSP probe call sites
                    // already target this mount; they re-green when W10.9 I1 un-stubs the factory.
                    Name = "live",
                    // Audio-only device (ADR-0058): 0 video sources (valid iff ≥1 audio) → the RTSP
                    // launch has no video lane and audio occupies pay0..N-1; SDP carries one m=audio,
                    // zero m=video. Otherwise the nominal mixed device (video pay0 + audio pay1).
                    VideoSourceIds = audioOnly ? System.Array.Empty<string>() : new[] { "vs-it01" },
                    AudioSourceIds = new[] { "as-it01" },
                    Video = new DeviceVideoSettings
                    {
                        Codec = videoCodec,
                        // 4 Mbps H.264 / 6 Mbps AV1 mirror the pre-rework suite bitrates.
                        BitrateKbps = videoCodec == DeviceVideoCodec.Av1 ? 6000 : 4000,
                        FrameRateFps = 30,
                        GopSeconds = 1.6, // ADR-0029 LL-DASH cadence alignment.
                    },
                    Audio = new DeviceAudioSettings
                    {
                        Codec = audioCodec,
                        // AAC at ≥ 128 kbps keeps the 8 kHz burst tone clearly above the
                        // psychoacoustic noise floor (test plan §F risk 5); fine for Opus too.
                        BitrateKbps = 128,
                        // Encode at the 48 kHz working rate (ADR-0064): the encoder feed's resample is a
                        // no-op, so the launch string matches the pre-feature form the wire tests assert.
                        SampleRate = 48000,
                    },
                    Output = new DeviceOutput { Width = 1280, Height = 720 },
                    // Device-level instrumentation (ADR-0057 (c)): the burst/overlay markers the old
                    // test-mode source emitted natively are now per-device processing.
                    Processing = burstIntervalSec > 0 || liveHardware
                        ? new DeviceProcessingConfig
                        {
                            Instrumentation = new InstrumentationConfig
                            {
                                Overlay = new InstrumentationOverlayConfig { Enabled = true },
                                Burst = new InstrumentationBurstConfig
                                {
                                    Enabled = burstIntervalSec > 0,
                                    IntervalSec = burstIntervalSec > 0 ? burstIntervalSec : 10,
                                },
                            },
                        }
                        : null,
                },
            },
            // Element-per-codec map (ADR-0057 (f)) — all four pinned to software for determinism.
            Encoder = new EncoderConfig
            {
                H264 = new EncoderElementConfig { Element = "x264enc" },
                Av1 = new EncoderElementConfig { Element = "rav1enc" },
                Aac = new EncoderElementConfig { Element = "avenc_aac" },
                Opus = new EncoderElementConfig { Element = "opusenc" },
            },
            Rtsp = new RtspConfig
            {
                // Dynamic port allocated by the test fixture to avoid a port-in-use collision
                // against any operator GStreamer session still bound from prior dev work.
                // BindAddress deliberately omitted (null) — the server defaults to 127.0.0.1
                // (loopback); every IT probe connects to 127.0.0.1, so remote probing is
                // out of contract for this fixture.
                Port = rtspPort,
                MountPoint = "/live",
                Credentials = new RtspCredentials { Mode = CredentialsMode.Anonymous },
            },
        };
    }

    /// <summary>
    /// Serialise the <paramref name="config"/> to <paramref name="path"/> using the
    /// canonical source-generated <see cref="RizoCastJsonContext"/>. Parent directory
    /// must already exist (the fixture creates it).
    /// </summary>
    public static void WriteTo(SourceConfig config, string path)
    {
        var json = JsonSerializer.Serialize(config, RizoCastJsonContext.Default.SourceConfig);
        File.WriteAllText(path, json);
    }
}
