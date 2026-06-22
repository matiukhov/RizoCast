using System;

namespace RizoCast.Contracts.Receiver;

/// <summary>
/// Wire shape returned by <c>GET /api/dash/status</c>. Distinct from <see cref="DashBranchStatus"/>
/// (a branch sub-status inside <see cref="ReceiverRuntimeStatus"/>) so the browser-facing endpoint
/// stays flat and pollable. Carries enough for the WebClient to decide "is LL-DASH live, and how
/// stale is the last fragment". <see cref="State"/> is a lower-cased string
/// (<c>"idle"</c>/<c>"running"</c>/<c>"failed"</c>) mirroring the Receiver wire's JSON enum naming.
/// </summary>
public sealed record DashStatusResponse
{
    /// <summary>Whether the LL-DASH branch is enabled in <c>config.dash.enabled</c>. Independent from <see cref="State"/> — a disabled branch is always <c>"idle"</c>.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Lower-cased <see cref="ReceiverBranchStateValue"/> value. The WebClient uses the string form for hard-coded equality checks rather than reflecting on the enum.</summary>
    public required string State { get; init; }

    /// <summary>Wwwroot-relative MPD path (e.g. <c>"dash/manifest.mpd"</c>) when running; <c>null</c> when idle/failed.</summary>
    public required string? ManifestPath { get; init; }

    /// <summary>UTC timestamp of the most recently emitted CMAF segment. Drives the WebClient's "live" / "stale" indicator and the operator-facing health badge.</summary>
    public required DateTimeOffset? LastSegmentAt { get; init; }
}
