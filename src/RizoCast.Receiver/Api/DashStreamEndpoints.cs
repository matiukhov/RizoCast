using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Logging;
using RizoCast.MediaCore.Receiver.Dash;

namespace RizoCast.Receiver.Api;

/// <summary>
/// Per-segment LL-DASH delivery endpoint. Registered BEFORE the static-files middleware so its
/// route pattern wins for in-flight segments and the per-session MPD. Historical (closed-on-disk)
/// sessions are served by the same handler via <see cref="ServeFromDisk"/>; the per-session
/// folder layout (ADR-0030) keeps each session's artefacts in its own subtree, so historical
/// playback is one URL away with no cross-session bleed-through.
///
/// <para>
/// <b>Three routes:</b>
/// <list type="bullet">
///   <item><description><c>GET /dash/{session}/manifest.mpd</c> — per-session MPD with
///     <c>Cache-Control: no-store</c> (explicit endpoint guarantees the no-cache contract the
///     static-files middleware wouldn't add).</description></item>
///   <item><description><c>GET /dash/{session}/{rep}/init.mp4</c> — init segment from disk.</description></item>
///   <item><description><c>GET /dash/{session}/{rep}/{N}.m4s</c> — media segment. Live fast path
///     when <c>{session}</c> == <see cref="IDashSegmentRegistry.CurrentSessionId"/> AND the
///     segment is in <see cref="IDashSegmentRegistry.TryGetLive"/>: chunks stream out via
///     <c>Transfer-Encoding: chunked</c> as <see cref="DashBranch"/> appends. Otherwise on-disk
///     with byte-range support.</description></item>
/// </list>
/// </para>
///
/// <para>
/// <b>Path-traversal defence.</b> <c>{session}</c> via
/// <see cref="DashStorageLayout.IsValidSessionId"/> (regex-anchored to runtime-* naming);
/// <c>{rep}</c>/<c>{name}</c> via explicit blacklist of <c>..</c> / <c>/</c> / <c>\</c> / <c>:</c>.
/// Resolved paths are <see cref="Path.GetFullPath"/>-canonicalised and checked to stay under
/// <c>wwwroot/dash/</c> as a final guard.
/// </para>
///
/// <para>
/// <b>Range + chunked are mutually exclusive (RFC 9110 §15.3.7).</b> For live segments we ignore
/// any request <c>Range:</c> and reply full 200 chunked (dash.js sends <c>Range: bytes=0-</c> on
/// live segments by spec but accepts a full 200). Closed segments use <c>Content-Length</c> +
/// bytes via <see cref="ServeFromDisk"/>.
/// </para>
/// </summary>
public static class DashStreamEndpoints
{
    /// <summary>
    /// Max wait for an imminent segment before giving up and 404'ing. 2 s ≈ one segment-duration
    /// (2× the 1 s ADR-0029 default) — the natural ceiling: if the next styp hasn't arrived,
    /// the muxer is genuinely wrong (RTSP disconnect, encoder stall) and 404 + Retry-After lets
    /// dash.js back off rather than hammer.
    /// </summary>
    private static readonly TimeSpan LongPollTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Logger category for the per-segment serve diagnostics (event id 7700).</summary>
    private const string LogCategory = "RizoCast.Receiver.Api.DashStreamEndpoints";
    private static readonly EventId DashServeEvent = new(7700, "Dash-serve");

    private static readonly FileExtensionContentTypeProvider ContentTypes = CreateContentTypeProvider();

    /// <summary>
    /// One structured serve-diagnostic line per current-session media-segment request, so the
    /// operator can tell WHY a track stutters (segment already on disk vs. not yet produced).
    /// <c>outcome</c> values:
    /// <list type="bullet">
    ///   <item><description><c>disk-closed</c> — finalised on disk, served immediately (healthy:
    ///     player behind the edge by the live delay).</description></item>
    ///   <item><description><c>live-inflight</c> — currently being written, chunked stream
    ///     (player exactly at the live edge).</description></item>
    ///   <item><description><c>longpoll-hit</c> — didn't exist at request time; blocked
    ///     <c>waitMs</c> until cmafmux opened it (player AHEAD of production — the stutter symptom).</description></item>
    ///   <item><description><c>longpoll-timeout</c> — waited full <see cref="LongPollTimeout"/>,
    ///     gave up (404). Server stalled or player far ahead.</description></item>
    ///   <item><description><c>future-reject</c> — registry rejected immediately (segment &gt;
    ///     max+2; player asking far into the future).</description></item>
    /// </list>
    /// </summary>
    private static void LogServe(ILogger logger, string rep, long seg, string outcome, double waitMs) =>
        LogServe(logger, rep, seg, outcome, waitMs, bytesServed: -1, liveBuffer: null, streamMs: -1);

    /// <summary>
    /// Serve-trace overload: one structured line per segment request (keyed by segNo+rep+outcome)
    /// carrying the live-buffer's chunk count + open/close timestamps and bytes written to the
    /// client. The harness joins this against the client's buffered-gap log by (rep, segNo) to
    /// locate WHERE a live tail chunk is lost in the server→client handoff.
    /// <paramref name="liveBuffer"/> is null on disk/historical paths (chunk/timestamp fields
    /// then report sentinels -1/null).
    /// <para>
    /// <paramref name="waitMs"/> is PRE-STREAM time-to-availability ONLY; <paramref name="streamMs"/>
    /// is the subsequent chunked-drain duration (live only; <c>-1</c> on disk/timeout). Keeping
    /// them separate is load-bearing: a fused total makes an 1800 ms <c>longpoll-hit</c> ambiguous
    /// between "200 ms ahead + 1600 ms healthy stream" and "1800 ms ahead (sick)".
    /// </para>
    /// </summary>
    private static void LogServe(ILogger logger, string rep, long seg, string outcome, double waitMs,
        long bytesServed, SegmentBuffer? liveBuffer, double streamMs) =>
        logger.Log(LogLevel.Information, DashServeEvent, exception: null,
            state: (rep, seg, outcome, waitMs, streamMs, bytesServed,
                liveBuffer?.ChunkCount ?? -1, liveBuffer?.FirstChunkAtUtc, liveBuffer?.ClosedAtUtc),
            formatter: (s, _) =>
                $"dash-serve · rep={s.Item1} seg={s.Item2} outcome={s.Item3} waitMs={s.Item4:F0} streamMs={s.Item5:F0} " +
                $"bytes={s.Item6} chunks={s.Item7} firstChunkUtc={s.Item8:O} closedUtc={s.Item9:O} servedUtc={DateTimeOffset.UtcNow:O}");

    private static FileExtensionContentTypeProvider CreateContentTypeProvider()
    {
        var p = new FileExtensionContentTypeProvider();
        // Mirror Receiver.Host.Program's mappings so static-files + this endpoint agree.
        p.Mappings[".mpd"] = "application/dash+xml";
        p.Mappings[".m4s"] = "video/mp4";
        p.Mappings[".mp4"] = "video/mp4";
        return p;
    }

    /// <summary>
    /// Map the LL-DASH endpoints onto <paramref name="app"/>. Three routes (see class
    /// XML-doc). Must be called BEFORE <c>app.UseStaticFiles()</c> so the route
    /// patterns win.
    /// </summary>
    public static IEndpointRouteBuilder MapDashStream(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Manifest gets its own literal-segment route so we can attach Cache-Control: no-store
        // explicitly. ASP.NET routing prefers the literal "manifest.mpd" over the two-parameter
        // media route — no ambiguity.
        app.MapGet("/dash/{session}/manifest.mpd", HandleManifest);

        // Init + media segments through one handler — dispatch by {name} pattern.
        app.MapGet("/dash/{session}/{rep}/{name}", HandleSegment);

        return app;
    }

    private static async Task HandleManifest(
        HttpContext ctx,
        string session,
        IDashSegmentRegistry registry)
    {
        if (!DashStorageLayout.IsValidSessionId(session))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // Current session: prefer the registry's canonical path (single source of truth).
        // Historical sessions have no registry record → compute the disk path via
        // DashStorageLayout from the wwwroot base.
        string? absolutePath = null;
        if (string.Equals(session, registry.CurrentSessionId, StringComparison.Ordinal))
        {
            absolutePath = registry.CurrentManifestPath;
        }
        absolutePath ??= DashStorageLayout.GetManifestPath(
            DashStorageLayout.GetSessionRoot(GetWwwrootDashRoot(), session));

        if (!File.Exists(absolutePath))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await ServeFromDisk(ctx, absolutePath, contentType: "application/dash+xml").ConfigureAwait(false);
    }

    private static async Task HandleSegment(
        HttpContext ctx,
        string session,
        string rep,
        string name,
        IDashSegmentRegistry registry,
        ILoggerFactory loggerFactory)
    {
        var ct = ctx.RequestAborted;

        // Path-traversal defence — session validated by regex, rep + name by explicit blacklist.
        // The router won't URL-decode a "/" into a segment so cross-segment traversal is
        // structurally impossible; the '..'/drive-letter checks are cheap belt-and-braces.
        if (!DashStorageLayout.IsValidSessionId(session)
            || rep.Contains("..") || rep.Contains('/') || rep.Contains('\\') || rep.Contains(':')
            || name.Contains("..") || name.Contains('/') || name.Contains('\\') || name.Contains(':'))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var sessionIsCurrent = string.Equals(session, registry.CurrentSessionId, StringComparison.Ordinal);

        // init segments are never "live" — written once at session start, never updated.
        // Route directly to disk regardless of current/historical session.
        if (string.Equals(name, "init.mp4", StringComparison.Ordinal))
        {
            var initPath = sessionIsCurrent
                ? registry.GetInitFilePath(rep)
                : DashStorageLayout.GetInitPath(
                    DashStorageLayout.GetSessionRoot(GetWwwrootDashRoot(), session),
                    rep);
            if (initPath is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (!File.Exists(initPath))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await ServeFromDisk(ctx, initPath, contentType: "video/mp4").ConfigureAwait(false);
            return;
        }

        // Parse the segment number out of "{N}.m4s".
        long segmentNumber;
        if (!TryParseSegmentNumber(name, out segmentNumber))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // Historical session: no live writer can produce a segment, so skip the long-poll
        // dance and serve straight from disk (404 if genuinely missing).
        if (!sessionIsCurrent)
        {
            var historicalPath = DashStorageLayout.GetSegmentPath(
                DashStorageLayout.GetSessionRoot(GetWwwrootDashRoot(), session), rep, segmentNumber);
            if (!File.Exists(historicalPath))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await ServeFromDisk(ctx, historicalPath, contentType: "video/mp4").ConfigureAwait(false);
            return;
        }

        // Current session — live fast path possible. Time-to-availability is measured from here
        // so the serve-diagnostic distinguishes "ready" (disk-closed, ~0 ms) from "player ahead"
        // (longpoll-hit, hundreds of ms) — see LogServe.
        var serveLogger = loggerFactory.CreateLogger(LogCategory);
        var serveSw = Stopwatch.StartNew();
        // Resolved live outcome; the live-path serve-trace is emitted ONCE after streaming so it
        // can carry the bytes pushed + the buffer's final chunk count (tail-chunk correlation).
        string liveOutcome;
        var liveBuffer = registry.TryGetLive(rep, segmentNumber);
        if (liveBuffer is null)
        {
            // Segment isn't currently live. Three cases:
            //   (a) already closed → file is on disk → ServeFromDisk returns 200
            //   (b) hasn't started yet but imminent → long-poll up to LongPollTimeout
            //   (c) far future → registry returns null immediately, ServeFromDisk 404s
            //
            // Long-poll is the key LL-DASH primitive: dash.js's prefetch (driven by
            // availabilityTimeOffset) fires the request the moment wall-clock crosses
            // the "segment N is available" threshold, which the spec defines as
            // (AST + N*duration - ATO). cmafmux's actual styp emission may lag that
            // threshold by 50-500 ms because of RTSP jitter + encoder packaging. Without
            // a server-side wait, dash.js sees 404 and slams the endpoint with retries
            // until the segment appears. Long-poll absorbs the race silently.
            //
            // Closed-segment fast path: if the file already exists, skip the wait — it's
            // a rewind / seek, not a future segment.
            var closedPath = registry.GetSegmentFilePath(rep, segmentNumber);
            if (closedPath is not null && File.Exists(closedPath))
            {
                // Serve first, then trace with the byte count — disk path has no live buffer,
                // so chunk/timestamp fields report sentinels (the file was finalised earlier).
                var diskBytes = await ServeFromDisk(ctx, closedPath, contentType: "video/mp4").ConfigureAwait(false);
                LogServe(serveLogger, rep, segmentNumber, "disk-closed", serveSw.Elapsed.TotalMilliseconds,
                    bytesServed: diskBytes, liveBuffer: null, streamMs: -1);
                return;
            }

            liveBuffer = await registry.WaitForSegmentAsync(rep, segmentNumber, LongPollTimeout, ct).ConfigureAwait(false);
            if (liveBuffer is null)
            {
                // Either timed out (segment never started in 2 s — server probably
                // stopped, or player is asking too far ahead) or registry rejected
                // (segment > max+2, too-far-future). Distinguish by elapsed: a near-full
                // wait = genuine timeout; a near-instant null = far-future reject.
                var rejectFast = serveSw.Elapsed < (LongPollTimeout - TimeSpan.FromMilliseconds(200));
                LogServe(serveLogger, rep, segmentNumber,
                    rejectFast ? "future-reject" : "longpoll-timeout", serveSw.Elapsed.TotalMilliseconds);
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                // Retry-After hint so dash.js's segment-loader backs off instead of
                // hammering. 1 second is roughly one chunk-duration plus jitter — gives
                // the muxer time to produce something.
                ctx.Response.Headers["Retry-After"] = "1";
                return;
            }

            // Got here via long-poll: the segment did NOT exist when the request arrived and
            // we blocked until cmafmux opened it. waitMs quantifies how far ahead of production
            // the player is — the core "segment not ready yet" signal.
            liveOutcome = "longpoll-hit";
        }
        else
        {
            // Segment was already being written when the request arrived — player is exactly
            // at the live edge (streaming chunks as they are produced).
            liveOutcome = "live-inflight";
        }

        // Latch the PRE-STREAM wait now (before any streaming) so the serve-trace reports
        // time-to-availability separately from the chunked-drain duration. serveSw keeps
        // running through the stream; streamMs = (final elapsed − preStreamWaitMs). Without
        // this split, waitMs would fold in the whole segment's streaming time (review #1).
        var preStreamWaitMs = serveSw.Elapsed.TotalMilliseconds;

        // Live path — stream chunks via Transfer-Encoding: chunked.
        var res = ctx.Response;
        res.StatusCode = StatusCodes.Status200OK;
        res.ContentType = "video/mp4";
        res.Headers.CacheControl = "no-store";
        // Range + chunked are mutually exclusive; advertise honestly even though dash.js
        // sends Range: bytes=0- — it accepts a full 200 in response.
        res.Headers.AcceptRanges = "none";

        // Do NOT set Content-Length — Kestrel automatically picks Transfer-Encoding:
        // chunked when the response body is unbounded.
        await res.StartAsync(ct);

        // Bytes actually pushed to the client over the chunked stream — surfaced to the
        // serve-trace so the harness can detect a truncated tail (server pushed N chunks but
        // the client buffered fewer bytes than ChunkCount implies) on the live handoff.
        long liveBytesServed = 0;
        try
        {
            await foreach (var chunk in liveBuffer.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (chunk.IsEmpty) continue;
                await res.Body.WriteAsync(chunk, ct).ConfigureAwait(false);
                liveBytesServed += chunk.Length;
                // FlushAsync forces the chunked-transfer chunk onto the wire immediately;
                // without it Kestrel may coalesce multiple chunks before pushing, defeating
                // the LL latency goal.
                await res.Body.FlushAsync(ct).ConfigureAwait(false);
            }

            // Send the terminating 0-length chunk + any trailers via the response-body
            // feature. Without explicit CompleteAsync, the connection stays open until
            // Kestrel times out the response stream.
            var bodyFeature = ctx.Features.Get<IHttpResponseBodyFeature>();
            if (bodyFeature is not null)
            {
                await bodyFeature.CompleteAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnected mid-stream — RequestAborted fired. SegmentBuffer's
            // ReadAllAsync finally-block unsubscribes the channel automatically. Still emit
            // the trace below (in finally) so a client abort mid-tail is observable.
        }
        finally
        {
            // ONE serve-trace per live request, after the stream drains (or aborts) — carries
            // the bytes pushed + the buffer's final chunk count/open-close timestamps for the
            // (rep, segNo) join against the client's buffered-gap log (Wave-1 tail-chunk hunt).
            LogServe(serveLogger, rep, segmentNumber, liveOutcome, preStreamWaitMs,
                bytesServed: liveBytesServed, liveBuffer: liveBuffer,
                streamMs: serveSw.Elapsed.TotalMilliseconds - preStreamWaitMs);
        }
    }

    /// <summary>
    /// Serve <paramref name="absolutePath"/> with <c>Cache-Control: no-store</c>. Path
    /// must already be canonicalised + traversal-checked by the caller (the route
    /// handlers do this via <see cref="DashStorageLayout"/> which builds paths from
    /// the validated session ID — there's no escape).
    /// </summary>
    private static async Task<long> ServeFromDisk(HttpContext ctx, string absolutePath, string? contentType)
    {
        // Belt-and-braces final guard: even though the caller built the path from
        // validated inputs via DashStorageLayout, ensure the canonicalised path stays
        // under wwwroot/dash/. Prevents any future helper bug from turning into a
        // wwwroot escape.
        var dashRoot = GetWwwrootDashRoot();
        var canonical = Path.GetFullPath(absolutePath);
        if (!canonical.StartsWith(dashRoot, StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return 0;
        }

        if (contentType is null)
        {
            ContentTypes.TryGetContentType(Path.GetFileName(canonical), out contentType);
            contentType ??= "application/octet-stream";
        }

        var res = ctx.Response;
        res.StatusCode = StatusCodes.Status200OK;
        res.ContentType = contentType;
        // no-store across the board — closed segments could in principle be cached
        // for the full timeShiftBufferDepth, but no-store avoids stale-segment confusion
        // when the operator switches sessions or upgrades. The cost is negligible —
        // LAN bandwidth dwarfs the marginal cache benefit for a few-MB-per-second
        // LL-DASH stream.
        res.Headers.CacheControl = "no-store";

        var fileInfo = new FileInfo(canonical);
        res.ContentLength = fileInfo.Length;

        await res.StartAsync(ctx.RequestAborted).ConfigureAwait(false);
        using var fs = new FileStream(
            canonical,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await fs.CopyToAsync(res.Body, ctx.RequestAborted).ConfigureAwait(false);
        // Bytes served = the declared Content-Length (the full file copied to the body);
        // surfaced to the serve-trace so disk paths report the same byte metric as live.
        return fileInfo.Length;
    }

    /// <summary>
    /// Resolve <c>&lt;baseDirectory&gt;/wwwroot/dash</c> as an absolute, canonicalised
    /// path. Result is used as the upper bound of the traversal guard in
    /// <see cref="ServeFromDisk"/> and as the base for path derivation in the
    /// historical-session fallback. The "dash" segment is hardcoded here matching the
    /// pre-session-layout convention; switching to operator-configurable
    /// <c>cfg.Dash.Root</c> would require DI access to <see cref="ReceiverConfig"/>
    /// inside the static handler and is out of scope for this PR.
    /// </summary>
    private static string GetWwwrootDashRoot() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "wwwroot", "dash"));

    private static bool TryParseSegmentNumber(string name, out long segmentNumber)
    {
        segmentNumber = 0;
        if (!name.EndsWith(".m4s", StringComparison.Ordinal)) return false;
        var span = name.AsSpan(0, name.Length - ".m4s".Length);
        return long.TryParse(span, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out segmentNumber);
    }
}
