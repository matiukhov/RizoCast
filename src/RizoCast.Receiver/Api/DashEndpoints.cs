using System;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Receiver;
using RizoCast.Receiver.Config;
using RizoCast.Receiver.Runtime;

namespace RizoCast.Receiver.Api;

/// <summary>
/// <c>GET /api/dash/status</c> — flat, browser-friendly projection of the LL-DASH branch
/// sub-status in <see cref="ReceiverRuntimeStatus.Dash"/>. Separate from
/// <c>GET /api/runtime/status</c> so the playback page can poll frequently without the full
/// runtime snapshot. <see cref="DashStatusResponse.LastSegmentAt"/> is derived from the
/// filesystem (most recent <c>.m4s</c> mtime under <c>wwwroot/&lt;dash.root&gt;/</c>) rather
/// than a cross-layer publish — same "filesystem is source of truth" idiom as
/// <see cref="RecordingsEndpoints"/>; <c>null</c> when idle or no fragments yet.
/// </summary>
internal static class DashEndpoints
{
    public static RouteGroupBuilder MapDash(this RouteGroupBuilder group)
    {
        group.MapGet("/status", GetStatus);
        return group;
    }

    private static IResult GetStatus(
        IReceiverRuntimeStateProvider runtime,
        IReceiverConfigStore cfgStore)
    {
        var dash = runtime.Current.Dash;
        var response = new DashStatusResponse
        {
            Enabled = dash.Enabled,
            // Lower-case to match the wire's JSON enum naming ("idle"/"running"/"failed").
            State = dash.State.ToString().ToLowerInvariant(),
            ManifestPath = dash.ManifestPath,
            LastSegmentAt = ResolveLastSegmentAt(dash, cfgStore.Current.Dash.Root),
        };
        return Results.Json(response, RizoCastJsonContext.Default.DashStatusResponse, statusCode: 200);
    }

    /// <summary>
    /// Most-recent <c>.m4s</c> <c>LastWriteTimeUtc</c> under <c>wwwroot/&lt;dashRoot&gt;/**</c>
    /// (recursive — segments live under per-Representation sub-dirs <c>v0/</c>, <c>a0/</c>, ...).
    /// Null when: branch not running (short-circuit avoids a scan on the polling path),
    /// root missing, or no <c>.m4s</c> yet.
    /// </summary>
    private static DateTimeOffset? ResolveLastSegmentAt(DashBranchStatus dash, string dashRoot)
    {
        if (dash.State != ReceiverBranchStateValue.Running)
        {
            return null;
        }

        var rootAbs = Path.Combine(AppContext.BaseDirectory, "wwwroot", dashRoot);
        if (!Directory.Exists(rootAbs))
        {
            return null;
        }

        try
        {
            // Project to nullable so DefaultIfEmpty()→null when no .m4s exist, rather than
            // DateTimeOffset.MinValue (a 0001-01-01 stamp instead of "no segments yet").
            return new DirectoryInfo(rootAbs)
                .EnumerateFiles("*.m4s", SearchOption.AllDirectories)
                .Select(fi => (DateTimeOffset?)fi.LastWriteTimeUtc)
                .DefaultIfEmpty(null)
                .Max();
        }
        catch (IOException)
        {
            // Concurrent retention prune may delete a file mid-enumeration; treat as "no
            // recent segment" rather than 500-ing.
            return null;
        }
    }
}
