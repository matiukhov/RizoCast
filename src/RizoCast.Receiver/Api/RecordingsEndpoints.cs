using System;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Receiver;
using RizoCast.Receiver.Config;

namespace RizoCast.Receiver.Api;

/// <summary>
/// <c>GET /api/recordings</c> file-list. Filesystem is the source of truth: every call
/// enumerates <c>wwwroot/&lt;Recording.Root&gt;/</c> at request time (no in-memory index to
/// drift), so deletions via Explorer reflect on the next refresh.
/// Returns 200 + <see cref="RecordingFileInfo"/>[] newest-first; 404 +
/// <see cref="ErrorCodes.RecordingRootMissing"/> when the directory is gone.
/// <see cref="RecordingFileInfo.FinalizedAt"/> is <c>null</c> for the file the recording
/// branch is currently writing (UI renders an in-progress row). See
/// <see href="../../../docs/api.md">api.md §Receiver</see>.
/// </summary>
internal static class RecordingsEndpoints
{
    /// <summary>
    /// Heuristic "still being written" threshold: <c>LastWriteTimeUtc</c> within 1 s of
    /// <c>CreationTimeUtc</c> ⇒ in-progress. matroskamux's streamable mode advances
    /// LastWriteTime mid-recording; the authoritative "active recording" signal is the
    /// WebClient's join against <c>runtime/status.recording.activePath</c>.
    /// </summary>
    private static readonly TimeSpan ActiveThreshold = TimeSpan.FromSeconds(1);

    public static RouteGroupBuilder MapRecordings(this RouteGroupBuilder group)
    {
        group.MapGet("/", List);
        return group;
    }

    private static IResult List(IReceiverConfigStore cfgStore)
    {
        var cfg = cfgStore.Current;
        // recording.root is wwwroot-relative (contracts.md §receiver.config.json). Resolve
        // wwwroot under AppContext.BaseDirectory, not IWebHostEnvironment.WebRootPath —
        // the latter is null in dev when wwwroot/ next to the .csproj doesn't exist
        // (Program.cs creates it under bin/.../wwwroot to match the bundle layout). Same
        // idiom as RecordingBranch's filesink path.
        var rootAbs = Path.Combine(AppContext.BaseDirectory, "wwwroot", cfg.Recording.Root);
        var dir = new DirectoryInfo(rootAbs);
        if (!dir.Exists)
        {
            return ErrorResults.Json(
                ErrorCodes.RecordingRootMissing,
                $"Recording root '{cfg.Recording.Root}' is not present under wwwroot.",
                statusCode: 404);
        }

        // EnumerateFiles (not GetFiles) — lazy, avoids allocating the whole FileInfo[].
        // TOCTOU window between enumeration and each FileInfo.Length read is harmless:
        // the enumerator silently skips entries deleted mid-iteration.
        var infos = dir.EnumerateFiles()
            .Where(fi => fi.Extension is ".mkv" or ".mp4")
            .OrderByDescending(fi => fi.CreationTimeUtc)
            .Select(fi => new RecordingFileInfo
            {
                Name = fi.Name,
                RelativePath = $"{cfg.Recording.Root}/{fi.Name}",
                SizeBytes = fi.Length,
                CreatedAt = fi.CreationTimeUtc,
                FinalizedAt = fi.LastWriteTimeUtc > fi.CreationTimeUtc.Add(ActiveThreshold)
                    ? fi.LastWriteTimeUtc
                    : null,
            })
            .ToArray();

        return Results.Json(infos, RizoCastJsonContext.Default.RecordingFileInfoArray, statusCode: 200);
    }
}
