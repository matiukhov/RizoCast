using System;
using System.Collections.Generic;

namespace RizoCast.Contracts.Source;

/// <summary>
/// DTO emitted by <c>GET /api/devices/{name}/levels</c>
/// (<see href="../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057</see> (d)).
/// Snapshot of the device's concatenated audio levels, measured POST-processing (after the
/// per-device voice-anon / burst bridges, before the encoder feed) so bars reflect what RTSP
/// clients receive.
/// <para>
/// Channel order follows the device's track concatenation (ADR-0043: audio source add-order,
/// chunked into ≤4-channel tracks). Concatenated channels carry no speaker geometry
/// (ADR-0057 (i) deleted <c>audio.layout</c>) → neutral <c>ch1..chN</c> labels.
/// </para>
/// <para>
/// Idle (no preview/RTSP client pumping, or 300 ms snapshot TTL expired): <see cref="Channels"/>
/// empty and <see cref="GeneratedAt"/> <c>null</c> → UI renders "idle". Endpoint stays 200
/// (passive read; runnability problems are a 409).
/// </para>
/// </summary>
public sealed record DeviceLevelsResponse
{
    /// <summary>UTC instant of the newest underlying <c>level</c> bus message, or <c>null</c> when idle (no fresh snapshot within the 300 ms TTL).</summary>
    public DateTimeOffset? GeneratedAt { get; init; }

    /// <summary>Per-channel reading in device track-concatenation order. Empty when the device is idle.</summary>
    public required IReadOnlyList<LevelsChannel> Channels { get; init; }
}

/// <summary>
/// One channel's peak + RMS reading. Labels are <c>chN</c> — device audio is an unpositioned
/// concatenation (ADR-0057 (i)), so no speaker-name mapping exists.
/// </summary>
public sealed record LevelsChannel
{
    /// <summary>Neutral channel label (<c>"ch1"</c>, <c>"ch2"</c>, …) in concatenation order.</summary>
    public required string Label { get; init; }

    /// <summary>Peak dBFS in this poll window. Range typically [-90, 0]; clipping reads ~0 dBFS or just over.</summary>
    public required double Peak { get; init; }

    /// <summary>RMS dBFS in this poll window. Always &lt;= <see cref="Peak"/>.</summary>
    public required double Rms { get; init; }
}
