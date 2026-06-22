using System;

namespace RizoCast.Contracts.Receiver;

/// <summary>
/// One entry in the <c>GET /api/recordings</c> response. Built by enumerating
/// <c>wwwroot/&lt;Recording.Root&gt;/</c> at request time — no recordings index; the filesystem is
/// the source of truth, so deleting files via Explorer updates the list on next refresh.
/// <see cref="FinalizedAt"/> is <c>null</c> for the active (still-open) recording so the UI renders
/// the in-progress row distinctly.
/// </summary>
public sealed record RecordingFileInfo
{
    /// <summary>Bare filename (e.g. <c>"recording-2026-05-18T10-00-00Z.mkv"</c>).</summary>
    public required string Name { get; init; }

    /// <summary>Wwwroot-relative path including the <see cref="ReceiverConfig.Recording"/> root prefix — directly servable to the browser by Kestrel's static-file middleware.</summary>
    public required string RelativePath { get; init; }

    /// <summary>File size in bytes. Grows live for the active recording; UI may poll for updates.</summary>
    public required long SizeBytes { get; init; }

    /// <summary>File creation timestamp (UTC, from <c>FileInfo.CreationTimeUtc</c>).</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Last-write timestamp (UTC) when the file is no longer being appended to. <c>null</c> for the active recording — UI checks this to distinguish in-progress from completed.</summary>
    public required DateTimeOffset? FinalizedAt { get; init; }
}
