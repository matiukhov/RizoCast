using System;
using System.Collections.Generic;

namespace RizoCast.Source.IntegrationTests;

/// <summary>
/// Bounded circular buffer of decoded video frames, keyed by RTP PTS. The probe's
/// video appsink pushes one entry per decoded frame; the burst-capture orchestrator
/// queries <see cref="FindClosestByPts"/> when a burst is detected on the audio side
/// to pick the video frame whose PTS is nearest the burst sample.
///
/// <para>
/// <b>Memory.</b> 1280×720 RGB frame = 2.7 MB raw. Default capacity 60 frames covers
/// 2 s @ 30 fps — long enough to bracket any reasonable producer-side video PTS lag
/// without keeping unbounded history in memory. 60 × 2.7 MB ≈ 162 MB working set,
/// stable across a 60-min run.
/// </para>
///
/// <para>
/// <b>Thread model.</b> Single producer (the video appsink callback) + single consumer
/// (the burst-capture orchestrator on the audio thread). All public methods take a lock
/// — contention is negligible at 30 fps writes + ≤ 0.1 Hz reads.
/// </para>
/// </summary>
internal sealed class VideoFrameRingBuffer
{
    public sealed record Frame(long RtpPtsNs, DateTimeOffset ArrivedAtUtc, byte[] RgbPixels, int Width, int Height);

    private readonly int _capacity;
    private readonly Queue<Frame> _queue;
    private readonly object _lock = new();

    public VideoFrameRingBuffer(int capacity = 60)
    {
        _capacity = capacity;
        _queue = new Queue<Frame>(capacity);
    }

    public void Push(Frame frame)
    {
        lock (_lock)
        {
            while (_queue.Count >= _capacity)
            {
                _queue.Dequeue();
            }
            _queue.Enqueue(frame);
        }
    }

    /// <summary>
    /// Return the frame whose <see cref="Frame.RtpPtsNs"/> is closest to
    /// <paramref name="ptsNs"/>. Returns null when the buffer is empty.
    /// </summary>
    public Frame? FindClosestByPts(long ptsNs)
    {
        lock (_lock)
        {
            if (_queue.Count == 0) return null;
            Frame? best = null;
            long bestDelta = long.MaxValue;
            foreach (var f in _queue)
            {
                var delta = Math.Abs(f.RtpPtsNs - ptsNs);
                if (delta < bestDelta)
                {
                    bestDelta = delta;
                    best = f;
                }
            }
            return best;
        }
    }

    public int Count
    {
        get { lock (_lock) return _queue.Count; }
    }
}
