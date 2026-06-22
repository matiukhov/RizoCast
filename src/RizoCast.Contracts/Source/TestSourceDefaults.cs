namespace RizoCast.Contracts.Source;

/// <summary>
/// Static defaults for synthetic test-source profiles (<see cref="TestVideoConfig"/> —
/// <see href="../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057 (b)</see>).
/// Used by the UI add-flow when seeding a fresh <c>test-video</c> pool source. 720p30 NV12 is
/// the test baseline — matches the integration suite's hardcoded resolution and the UI's
/// "720p30" preset.
/// </summary>
public static class TestSourceDefaults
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
