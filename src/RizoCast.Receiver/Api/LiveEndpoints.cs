using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Receiver;
using RizoCast.Receiver.Runtime;

namespace RizoCast.Receiver.Api;

/// <summary>
/// <c>GET /api/live</c> — single-shot bootstrap snapshot for the playback page, combining DASH
/// availability and recording status into one round-trip. Deliberately carries NO audio shape:
/// the WebClient derives audio tracks/channels from the DASH MPD AdaptationSets via dash.js
/// (ADR-0057 (i)) — media facts come from the media plane only, never Source config (CLAUDE.md
/// §Control vs media plane).
/// </summary>
internal static class LiveEndpoints
{
    public static IEndpointRouteBuilder MapLive(this IEndpointRouteBuilder app)
    {
        // Leaf endpoint — registered directly, not under an /api MapGroup. Symmetric with the
        // WebSocket Map() in ReceiverEndpointMapper.
        app.MapGet("/api/live", GetSnapshot);
        return app;
    }

    private static IResult GetSnapshot(IReceiverRuntimeStateProvider runtime)
    {
        var rcv = runtime.Current;

        // File-existence gate on the MPD. The runtime publishes ManifestPath the moment the
        // DASH branch reaches `running`, but MpdWriter only emits the first MPD AFTER both
        // Representations write their init.mp4 — a 200-500 ms window where Dash.State=running
        // yet the manifest isn't on disk. Without this gate the PlaybackPage hits
        // /dash/manifest.mpd in the gap and dash.js v5 crashes ("Cannot read properties of
        // null (reading 'range')") on the 404. Filesystem-as-source-of-truth, like lastSegmentAt.
        var dashState = rcv.Dash.State == ReceiverBranchStateValue.Running;
        var mpdRelative = dashState ? rcv.Dash.ManifestPath : null;
        var mpdExists = false;
        if (mpdRelative is not null)
        {
            // ManifestPath is wwwroot-relative. Resolve against AppContext.BaseDirectory to
            // match RecordingsEndpoints/DashEndpoints — IWebHostEnvironment.WebRootPath is
            // unreliable in dev when wwwroot/ next to .csproj doesn't exist.
            var mpdAbs = Path.Combine(AppContext.BaseDirectory, "wwwroot", mpdRelative);
            mpdExists = File.Exists(mpdAbs);
        }

        var snapshot = new LiveSnapshot
        {
            Dash = new LiveDashInfo
            {
                // Leading slash so dash.js resolves it as an absolute URL path. Null when
                // branch not running OR manifest not yet on disk — suppress the path until
                // Available flips true so a client can't fetch during the MpdWriter warmup
                // and re-hit the race.
                Mpd = mpdExists ? $"/{mpdRelative}" : null,
                Available = mpdExists,
            },
            Recording = new LiveRecordingInfo
            {
                Enabled = rcv.Recording.Enabled,
                CurrentFile = rcv.Recording.ActivePath,
            },
        };

        return Results.Json(snapshot, RizoCastJsonContext.Default.LiveSnapshot, statusCode: 200);
    }
}
