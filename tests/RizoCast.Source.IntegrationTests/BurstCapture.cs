using System;
using System.Globalization;
using System.IO;
using System.Threading;

namespace RizoCast.Source.IntegrationTests;

/// <summary>
/// Glues <see cref="BurstDetector"/> + <see cref="VideoFrameRingBuffer"/> together.
/// On each detected burst:
/// <list type="number">
/// <item>Finds the video frame nearest the burst's audio PTS</item>
/// <item>Writes a 24-bit BGR BMP to <c>&lt;OutputDir&gt;/burst-NNNN.bmp</c></item>
/// <item>Appends a JSON-Lines record to <c>&lt;OutputDir&gt;/bursts.jsonl</c> with all
/// PTS and wall-clock fields needed for drift analysis</item>
/// </list>
///
/// <para>
/// <b>JSON-Lines format.</b> One self-contained record per line, no array brackets, no
/// commas between records. Operator-side analysis (Wave 6+ PS scripts) reads the file
/// line-by-line. Includes:
/// <list type="bullet">
/// <item><c>burstIndex</c>: sequential 1-based counter</item>
/// <item><c>audio.rtpPtsNs</c>: PTS of the audio sample where Goertzel triggered</item>
/// <item><c>audio.detectedAtUtc</c>: probe-side wall clock at trigger time</item>
/// <item><c>video.rtpPtsNs</c>: PTS of the captured frame</item>
/// <item><c>video.arrivedAtUtc</c>: probe-side wall clock when the frame was decoded</item>
/// <item><c>video.frameFile</c>: BMP filename (relative to OutputDir)</item>
/// <item><c>drift.ptsDeltaMs</c>: (audioPts − videoPts) in ms</item>
/// </list>
/// </para>
/// </summary>
internal sealed class BurstCapture
{
    private readonly string _outputDir;
    private readonly string _jsonlPath;
    private readonly VideoFrameRingBuffer _frames;
    private readonly Lock _writerLock = new();
    private int _burstIndex;

    public BurstCapture(string outputDir, VideoFrameRingBuffer frames)
    {
        _outputDir = outputDir;
        _jsonlPath = Path.Combine(outputDir, "bursts.jsonl");
        _frames = frames;
        Directory.CreateDirectory(_outputDir);
    }

    public int BurstCount => Volatile.Read(ref _burstIndex);

    /// <summary>
    /// Record a burst. <paramref name="audioPtsNs"/> is the PTS at the start of the
    /// integration window that fired the Goertzel filter. <paramref name="detectedAtUtc"/>
    /// is the probe-side wall clock when the burst was observed.
    /// </summary>
    public void Record(long audioPtsNs, DateTimeOffset detectedAtUtc)
    {
        var idx = Interlocked.Increment(ref _burstIndex);
        var nearest = _frames.FindClosestByPts(audioPtsNs);
        var bmpFileName = $"burst-{idx:D4}.bmp";
        var bmpPath = Path.Combine(_outputDir, bmpFileName);

        if (nearest is not null)
        {
            try
            {
                BmpWriter.Write(bmpPath, nearest.RgbPixels, nearest.Width, nearest.Height);
            }
            catch (Exception ex)
            {
                // BMP write failure is non-fatal — the JSON-Lines record still goes out
                // with frameFile pointing at the (now missing) file. Operators see the
                // file-not-found and know to look at the next test rerun. Crashing the
                // capture would lose ALL records, which is worse.
                System.Console.Error.WriteLine($"[BurstCapture] BMP write failed for {bmpFileName}: {ex.Message}");
            }
        }

        var videoPts = nearest?.RtpPtsNs ?? -1;
        var videoArrivedUtc = nearest?.ArrivedAtUtc ?? DateTimeOffset.MinValue;
        var ptsDeltaMs = nearest is null ? 0.0 : (audioPtsNs - nearest.RtpPtsNs) / 1_000_000.0;

        // Hand-rolled JSON to avoid pulling System.Text.Json source-gen for one record
        // shape. Strings here are ASCII / ISO-8601 — no escaping required.
        var line = string.Format(CultureInfo.InvariantCulture,
            "{{\"burstIndex\":{0},\"audio\":{{\"rtpPtsNs\":{1},\"detectedAtUtc\":\"{2}\"}},\"video\":{{\"rtpPtsNs\":{3},\"arrivedAtUtc\":\"{4}\",\"frameFile\":\"{5}\"}},\"drift\":{{\"ptsDeltaMs\":{6:F3}}}}}",
            idx,
            audioPtsNs,
            detectedAtUtc.ToString("o", CultureInfo.InvariantCulture),
            videoPts,
            videoArrivedUtc == DateTimeOffset.MinValue ? "" : videoArrivedUtc.ToString("o", CultureInfo.InvariantCulture),
            bmpFileName,
            ptsDeltaMs);

        lock (_writerLock)
        {
            File.AppendAllText(_jsonlPath, line + Environment.NewLine);
        }
    }
}
