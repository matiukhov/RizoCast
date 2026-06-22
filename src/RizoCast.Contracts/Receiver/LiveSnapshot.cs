namespace RizoCast.Contracts.Receiver;

/// <summary>
/// Single-shot live snapshot for the WebClient bootstrap. Combines DASH availability and recording
/// status into one round-trip so the WebClient renders the playback page without parallel calls.
/// Deliberately carries NO audio shape: the WebClient derives audio tracks/channels from the DASH
/// MPD AdaptationSets via dash.js (ADR-0057 (i), ADR-0043) — media facts from the media plane only,
/// never from Source config (CLAUDE.md §Control vs media plane).
/// </summary>
public sealed record LiveSnapshot
{
    public required LiveDashInfo Dash { get; init; }

    public required LiveRecordingInfo Recording { get; init; }
}

/// <summary>LL-DASH availability block inside <see cref="LiveSnapshot"/>.</summary>
public sealed record LiveDashInfo
{
    /// <summary>Browser-resolvable URL path for the MPD (e.g. <c>"/dash/manifest.mpd"</c>) when the DASH branch is running; <c>null</c> otherwise. Includes the leading slash so the WebClient can pass it straight to <c>dash.js</c>.</summary>
    public required string? Mpd { get; init; }

    /// <summary>True when DASH is running and the manifest is present; matches Mpd is non-null.</summary>
    public required bool Available { get; init; }
}

/// <summary>Recording branch block inside <see cref="LiveSnapshot"/>.</summary>
public sealed record LiveRecordingInfo
{
    /// <summary>Whether the recording branch is enabled in <c>config.recording.enabled</c>.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Wwwroot-relative path of the active recording file when one is open; <c>null</c> otherwise.</summary>
    public required string? CurrentFile { get; init; }
}
