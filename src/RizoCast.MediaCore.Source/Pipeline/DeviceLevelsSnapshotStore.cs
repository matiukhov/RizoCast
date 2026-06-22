using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// DI-singleton latch for DEVICE-scoped audio levels
/// (<see href="../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057</see> (d)).
/// Readings are keyed by (device name, track index) because a device's audio is chunked into
/// ≤4-channel tracks (ADR-0043), each carrying its own <c>level</c> element
/// (<c>dev_level_t&lt;k&gt;</c>, <see cref="DeviceLaunchBuilder.LevelName"/>).
///
/// <para>
/// <b>Two writers, one truth.</b> Both the RTSP media (via <see cref="DeviceLevelTap"/>) and the
/// standalone preview pipeline (<see cref="DevicePreviewHost"/>) measure the same post-processing
/// signal of the same device, so last-writer-wins per track is correct.
/// </para>
///
/// <para>
/// <b>TTL instead of explicit clear.</b> Reads drop track readings older than <see cref="Ttl"/>
/// (matches the level element's <c>peak-ttl</c>), so a stopped pipeline goes "idle" within one UI poll
/// without any teardown hook. Entries for deleted devices linger as a few stale doubles per name
/// (bounded by the operator-authored device set) — accepted over wiring a clear into every teardown
/// path, where a concurrent preview + RTSP pair would erase each other's live readings.
/// </para>
/// </summary>
public sealed class DeviceLevelsSnapshotStore
{
    /// <summary>Freshness window for a track reading. Matches the launch-declared <c>peak-ttl=300ms</c> so the UI's "idle" and the element's peak-hold agree.</summary>
    private static readonly TimeSpan Ttl = TimeSpan.FromMilliseconds(300);

    /// <summary>One track's most recent reading (timestamped for TTL filtering).</summary>
    private sealed record TrackReading(DateTimeOffset At, double[] Peak, double[] Rms);

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<int, TrackReading>> _byDevice =
        new(StringComparer.Ordinal);

    /// <summary>Publish one track's reading. Called from a GStreamer streaming thread (the bus sync-message path) — must stay allocation-light and lock-free.</summary>
    internal void Set(string deviceName, int trackIndex, double[] peak, double[] rms)
    {
        var tracks = _byDevice.GetOrAdd(deviceName, static _ => new ConcurrentDictionary<int, TrackReading>());
        tracks[trackIndex] = new TrackReading(DateTimeOffset.UtcNow, peak, rms);
    }

    /// <summary>
    /// Read the device's concatenated levels: fresh (≤ <see cref="Ttl"/>) track readings in
    /// ascending track order, channels flattened in-order. Returns <c>null</c> when the device has
    /// no fresh reading at all — the endpoint maps that to the idle <c>{ "channels": [] }</c> shape.
    /// </summary>
    public DeviceLevelsSnapshot? TryRead(string deviceName)
    {
        if (!_byDevice.TryGetValue(deviceName, out var tracks) || tracks.IsEmpty)
        {
            return null;
        }

        var cutoff = DateTimeOffset.UtcNow - Ttl;
        // Tracks are few (channelTotal/4, ≤ a handful) — sort a small snapshot rather than
        // maintaining ordered state on the hot write path.
        var fresh = new List<KeyValuePair<int, TrackReading>>(tracks.Count);
        foreach (var kvp in tracks)
        {
            if (kvp.Value.At >= cutoff)
            {
                fresh.Add(kvp);
            }
        }
        if (fresh.Count == 0)
        {
            return null;
        }
        fresh.Sort(static (a, b) => a.Key.CompareTo(b.Key));

        var total = 0;
        var newest = DateTimeOffset.MinValue;
        foreach (var (_, reading) in fresh)
        {
            total += Math.Min(reading.Peak.Length, reading.Rms.Length);
            if (reading.At > newest) newest = reading.At;
        }
        var peak = new double[total];
        var rms = new double[total];
        var at = 0;
        foreach (var (_, reading) in fresh)
        {
            var n = Math.Min(reading.Peak.Length, reading.Rms.Length);
            Array.Copy(reading.Peak, 0, peak, at, n);
            Array.Copy(reading.Rms, 0, rms, at, n);
            at += n;
        }
        return new DeviceLevelsSnapshot { GeneratedAt = newest, Peak = peak, Rms = rms };
    }
}

/// <summary>
/// A device's concatenated level reading (all fresh tracks flattened in track order). Pure data —
/// the API layer maps it onto the wire <c>DeviceLevelsResponse</c>.
/// </summary>
public sealed record DeviceLevelsSnapshot
{
    /// <summary>UTC instant of the newest contributing track reading.</summary>
    public required DateTimeOffset GeneratedAt { get; init; }

    /// <summary>Per-channel peak dBFS in device concatenation order.</summary>
    public required double[] Peak { get; init; }

    /// <summary>Per-channel RMS dBFS; index-aligned with <see cref="Peak"/>.</summary>
    public required double[] Rms { get; init; }
}
