using System;
using System.Collections.Generic;
using RizoCast.Contracts.Receiver;

namespace RizoCast.MediaCore.Receiver.Dash;

/// <summary>
/// Immutable per-Representation descriptor built once from <see cref="MediaFactsSnapshot"/> at
/// <see cref="DashBranch"/> AttachStream time. Carries what <see cref="MpdWriter"/> needs to emit
/// a stable <c>&lt;Representation&gt;</c>: id, codec string, MIME, bandwidth, and video w/h or audio
/// channels + sample rate.
///
/// <para>
/// Per ADR-0025 the topology is one <c>&lt;AdaptationSet&gt;</c> per Representation (multi-track audio =
/// N AdaptationSets). So <see cref="AdaptationSetId"/> mirrors <see cref="Id"/> via the
/// <c>video</c> / <c>audio-&lt;i&gt;</c> convention.
/// </para>
/// </summary>
internal sealed record DashRepresentationDescriptor
{
    /// <summary>Stable Representation id (<c>v0</c> for video, <c>a&lt;i&gt;</c> for audio[i]). Used in filesystem layout (<c>wwwroot/&lt;dash.root&gt;/&lt;Id&gt;/</c>) AND in MPD attributes.</summary>
    public required string Id { get; init; }

    /// <summary>AdaptationSet id wrapping this Representation. <c>video</c> for the video rep, <c>audio-&lt;i&gt;</c> per audio rep.</summary>
    public required string AdaptationSetId { get; init; }

    /// <summary><c>video</c> or <c>audio</c> — drives MPD <c>contentType</c> attribute + chooses MIME root.</summary>
    public required string ContentType { get; init; }

    /// <summary><c>video/mp4</c> or <c>audio/mp4</c>. Kept explicit (not derived from <see cref="ContentType"/>) so a future subtitle/other variant can override.</summary>
    public required string MimeType { get; init; }

    /// <summary>Codec string per <c>RFC 6381 / DASH-IF IOP §6</c> conventions: <c>av01.0.NNM.BD.0.110.01.01.01.0</c> for AV1, <c>avc1.PPCCLL</c> for H.264, <c>opus</c>, <c>mp4a.40.2</c>.</summary>
    public required string Codecs { get; init; }

    /// <summary>
    /// Bandwidth in bits/sec, or <see langword="null"/> when unavailable. RTSP/SDP carries no
    /// bitrate, so a live-pull-only session stays null and the MPD omits <c>@bandwidth</c>. dash.js
    /// tolerates this for a single Representation (no ABR); multi-Rep sessions will need a real
    /// source (Source config proxy or per-output byte-counting).
    /// </summary>
    public required int? Bandwidth { get; init; }

    /// <summary>Video pixel width — populated only when <see cref="ContentType"/>=<c>video</c>. Null otherwise.</summary>
    public required int? Width { get; init; }

    /// <summary>Video pixel height — null for audio reps.</summary>
    public required int? Height { get; init; }

    /// <summary>Audio channel count — null for video reps. <c>1</c> for mono, <c>2</c> for stereo. Drives the MPD's <c>&lt;AudioChannelConfiguration value="..."&gt;</c>.</summary>
    public required int? ChannelCount { get; init; }

    /// <summary>Audio sample rate in Hz — null for video reps. Drives <c>audioSamplingRate</c> MPD attribute.</summary>
    public required int? SampleRate { get; init; }

    /// <summary>
    /// Audio ordering key = RTP payload type (pt) — null for video and until refined. The MPD
    /// writer sorts audio AdaptationSets by this so document order is DETERMINISTIC and matches the
    /// Source's payloader order (lower pt = earlier track), not the nondeterministic rtspsrc
    /// pad-arrival order — fixing the "Track 1/2 swapped" display. Set later via
    /// <see cref="MpdWriter.RefineRepresentationFacts"/> once pt is known.
    /// </summary>
    public int? AudioOrderKey { get; init; }

    /// <summary>True when this descriptor describes the single video rep — short-circuit for ContentType comparisons.</summary>
    public bool IsVideo => string.Equals(ContentType, "video", StringComparison.Ordinal);
}

/// <summary>
/// Mutable per-Representation timeline state, updated by <see cref="DashBranch"/> on each
/// fragment boundary and consumed by <see cref="MpdWriter"/> when re-emitting the MPD.
/// Stored alongside <see cref="DashRepresentationDescriptor"/> in <see cref="MpdWriter"/>'s
/// representation table; one-instance-per-rep, lifetime-tied to the session.
/// </summary>
internal sealed class DashRepresentationState
{
    /// <summary>
    /// Per-rep descriptor. Mutable so <see cref="MpdWriter.RefineRepresentationCodecs"/> can swap
    /// in a precise codec string from the on-the-wire init segment (<see cref="InitSegmentCodecParser"/>)
    /// — at AttachStream time only the RTP encoding-name (H264/AV1) is known, not profile/level/tier.
    /// Replaced via <c>descriptor with { Codecs = ... }</c>.
    /// </summary>
    public required DashRepresentationDescriptor Descriptor { get; set; }

    /// <summary>True once the init segment has been written to disk. Until then the MPD is held back from publishing this rep (would advertise an init URL the browser would 404 on).</summary>
    public bool InitSegmentWritten { get; set; }

    /// <summary>Monotonic segment number (1-based). Incremented as fragments close; matches <c>$Number$</c> substitution in the MPD <c>media</c> template.</summary>
    public long NextSegmentNumber { get; set; } = 1;

    /// <summary>Rolling window of live segments — pruned when older than <see cref="DashConfig.TimeShiftBufferDepthSeconds"/>. Each entry: segment number + presentation start (relative to <see cref="MpdWriter._availabilityStartUtc"/>) + duration.</summary>
    public List<DashSegmentTimelineEntry> Timeline { get; } = new();

    /// <summary>
    /// Monotonic high-water-mark of this rep's presentation live edge (ms). Unlike
    /// <see cref="Timeline"/>, NEVER pruned, so it gives the true total length at session end.
    /// <see cref="MpdWriter"/>'s <c>type="static"</c> finalize takes the max across reps for
    /// <c>@mediaPresentationDuration</c> — without it dash.js rejects a static $Number$+duration
    /// timeline (no SegmentTimeline) with error 31. Zero before the first fragment closes.
    /// </summary>
    public long MaxPresentationEndMs { get; set; }

    /// <summary>
    /// Diagnostic-only. Stopwatch timestamp at this rep's first <c>NotifyFragmentWritten</c> —
    /// the MpdWriter rate-heartbeat uses it to compute <c>avgSegsPerSec</c> over the rep's
    /// lifetime. Zero before the first fragment closes.
    /// </summary>
    public long FirstFragmentTimestamp { get; set; }
}

/// <summary>One entry in a Representation's <c>&lt;SegmentTimeline&gt;</c>. Durations stored in milliseconds (matches the MPD <c>timescale="1000"</c> we write in MpdWriter).</summary>
internal readonly record struct DashSegmentTimelineEntry(long SegmentNumber, long PresentationStartMs, long DurationMs);
