using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace RizoCast.MediaCore.Receiver.Dash;

/// <summary>
/// Single source of truth for on-disk layout of LL-DASH artefacts under
/// <c>wwwroot/&lt;dash.root&gt;/</c>. Pure static helper — no I/O, no state. Callers own
/// <c>Directory.CreateDirectory</c> at write time and path-traversal guarding via
/// <see cref="IsValidSessionId"/> at the HTTP boundary.
///
/// <para>
/// <b>Layout (ADR-0030):</b>
/// <list type="bullet">
///   <item><description><c>&lt;dashRoot&gt;/&lt;session&gt;/manifest.mpd</c></description></item>
///   <item><description><c>&lt;dashRoot&gt;/&lt;session&gt;/&lt;rep&gt;/init.mp4</c> — NOT sharded (one per session).</description></item>
///   <item><description><c>&lt;dashRoot&gt;/&lt;session&gt;/&lt;bucket:D4&gt;/&lt;rep&gt;/&lt;seg&gt;.m4s</c> —
///     sharded by <c>bucket = floor(segmentNumber / SegmentsPerBucket)</c>.</description></item>
/// </list>
/// </para>
///
/// <para>
/// <b>Why per-session folders.</b> Each <c>runtime/start</c> gets a new immutable folder:
/// prior recordings preserved, no cleanup-at-start, cache-bust-unique URLs, one-URL replay.
/// Format <c>yyyy-MM-dd-HH-mm-ss</c> (no ISO separators — filesystem-portable + compact).
/// </para>
///
/// <para>
/// <b>Why sharded segments.</b> A 24 h session at 1 s segments emits 86 400 segments/rep;
/// 2×4 multi-track pushes past 770 k files. NTFS directory b-tree degrades past ~100 k
/// entries/folder, so 1 000-segment buckets keep per-folder counts low and push mkdir to
/// once per ~16 min. <see cref="IsBucketBoundary"/> lets writers elide per-segment mkdir.
/// </para>
///
/// <para>
/// <b>Why init not sharded.</b> One init per rep per session. Keeping it at
/// <c>&lt;session&gt;/&lt;rep&gt;/init.mp4</c> (sibling to bucket folders) keeps the URL template
/// identical to pre-sharding and avoids a needless <c>0000/</c> component for a single file.
/// </para>
/// </summary>
public static class DashStorageLayout
{
    /// <summary>
    /// Segments per bucket. 1 000 keeps per-folder counts under NTFS's ~100 k degradation
    /// threshold while emitting a new bucket only every ~16 min at 1 s segments — balancing
    /// mkdir cost against per-folder file count.
    /// </summary>
    public const int SegmentsPerBucket = 1000;

    /// <summary>
    /// Regex for <see cref="IsValidSessionId"/>. Accepts base form
    /// (<c>runtime-YYYY-MM-DD-HH-mm-ss</c>) and collision-suffixed form (<c>…-NNN</c>). Anchored
    /// to literal hyphens + digits only, so <c>..</c>, separators, and non-ASCII reject by
    /// construction. Compiled for the hot HTTP-handler path.
    /// </summary>
    private static readonly Regex SessionIdPattern = new(
        @"^runtime-\d{4}-\d{2}-\d{2}-\d{2}-\d{2}-\d{2}(?:-\d{3})?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Generate a session ID for a new <c>runtime/start</c>: <c>runtime-yyyy-MM-dd-HH-mm-ss</c>
    /// (UTC). Second precision means rapid stop→start within a second collides — the orchestrator
    /// MUST check <c>Directory.Exists</c> and call <see cref="AppendCollisionSuffix"/> if needed.
    /// DASH requires this (multiple writers into one folder interleave incoherently); recording
    /// doesn't (single file, last-writer-wins is harmless).
    /// </summary>
    public static string NewSessionId(DateTimeOffset utcNow) =>
        $"runtime-{utcNow.UtcDateTime:yyyy-MM-dd-HH-mm-ss}";

    /// <summary>
    /// Append a collision suffix (<c>-NNN</c>, D3) to a base session ID. Throws if
    /// <paramref name="suffix"/> is outside [1, 999] — 1000+ collisions in one second is
    /// pathological; fail fast rather than emit an unparseable ID.
    /// </summary>
    public static string AppendCollisionSuffix(string baseSessionId, int suffix)
    {
        ArgumentException.ThrowIfNullOrEmpty(baseSessionId);
        if (suffix < 1 || suffix > 999)
        {
            throw new ArgumentOutOfRangeException(nameof(suffix), suffix,
                "Collision suffix must be in [1, 999]; >= 1000 collisions per second indicates a clock or restart-loop bug.");
        }
        return $"{baseSessionId}-{suffix.ToString("D3", CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// Absolute path to a session root: <c>&lt;dashRootAbsolute&gt;/&lt;sessionId&gt;</c>.
    /// Does NOT create the directory — caller's responsibility.
    /// </summary>
    public static string GetSessionRoot(string dashRootAbsolute, string sessionId)
    {
        ArgumentException.ThrowIfNullOrEmpty(dashRootAbsolute);
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        return Path.Combine(dashRootAbsolute, sessionId);
    }

    /// <summary>
    /// Absolute path to the MPD manifest: <c>&lt;sessionRoot&gt;/manifest.mpd</c>. Lives at the
    /// session root (not a rep folder) because it references all reps and the browser resolves
    /// segment URLs relative to it.
    /// </summary>
    public static string GetManifestPath(string sessionRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionRoot);
        return Path.Combine(sessionRoot, "manifest.mpd");
    }

    /// <summary>
    /// Absolute path to a media segment:
    /// <c>&lt;sessionRoot&gt;/&lt;bucket:D4&gt;/&lt;rep&gt;/&lt;segmentNumber&gt;.m4s</c>, bucket =
    /// <c>floor(segmentNumber / SegmentsPerBucket)</c> (D4, 0000..9999). Segment numbers past
    /// <c>9 999 × SegmentsPerBucket</c> (~115 days at 1 s) overflow D4 — widen to D6 if retention
    /// windows grow.
    /// </summary>
    public static string GetSegmentPath(string sessionRoot, string rep, long segmentNumber)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionRoot);
        ArgumentException.ThrowIfNullOrEmpty(rep);
        if (segmentNumber < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(segmentNumber), segmentNumber, "Segment number must be non-negative.");
        }
        var bucket = segmentNumber / SegmentsPerBucket;
        var bucketStr = bucket.ToString("D4", CultureInfo.InvariantCulture);
        return Path.Combine(sessionRoot, bucketStr, rep, $"{segmentNumber.ToString(CultureInfo.InvariantCulture)}.m4s");
    }

    /// <summary>
    /// Absolute path to an init segment: <c>&lt;sessionRoot&gt;/&lt;rep&gt;/init.mp4</c>.
    /// NOT sharded — one init per rep per session.
    /// </summary>
    public static string GetInitPath(string sessionRoot, string rep)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionRoot);
        ArgumentException.ThrowIfNullOrEmpty(rep);
        return Path.Combine(sessionRoot, rep, "init.mp4");
    }

    /// <summary>
    /// Absolute path to the bucket directory for <paramref name="segmentNumber"/>:
    /// <c>&lt;sessionRoot&gt;/&lt;bucket:D4&gt;</c>. Writers mkdir this on bucket-crossing; the per-rep
    /// subfolder is created implicitly by <c>Directory.CreateDirectory</c> on
    /// <see cref="GetSegmentPath"/>'s parent. The split lets writers mkdir once per bucket, not
    /// per segment.
    /// </summary>
    public static string GetBucketDirectory(string sessionRoot, long segmentNumber)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionRoot);
        if (segmentNumber < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(segmentNumber), segmentNumber, "Segment number must be non-negative.");
        }
        var bucket = segmentNumber / SegmentsPerBucket;
        return Path.Combine(sessionRoot, bucket.ToString("D4", CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// True iff <paramref name="segmentNumber"/> is the first segment of its bucket (0, 1000,
    /// 2000, …). Lets writers cache the last-created bucket and skip mkdir except on boundary.
    /// </summary>
    public static bool IsBucketBoundary(long segmentNumber)
    {
        if (segmentNumber < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(segmentNumber), segmentNumber, "Segment number must be non-negative.");
        }
        return segmentNumber % SegmentsPerBucket == 0;
    }

    /// <summary>
    /// Validate a session ID for path-traversal defense at the HTTP boundary. Accepts base form
    /// <c>runtime-YYYY-MM-DD-HH-mm-ss</c> and collision-suffixed <c>…-NNN</c>; rejects everything
    /// else (empty, <c>..</c>, separators, drive letters, non-ASCII).
    /// </summary>
    public static bool IsValidSessionId(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return false;
        // Anchored ^…$, digits + literal hyphens only → traversal chars / non-ASCII reject
        // automatically; no extra Contains-check needed.
        return SessionIdPattern.IsMatch(sessionId);
    }
}
