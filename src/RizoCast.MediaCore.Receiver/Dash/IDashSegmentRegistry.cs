using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace RizoCast.MediaCore.Receiver.Dash;

/// <summary>
/// Singleton bridge between the LL-DASH muxer (writer side, <see cref="DashBranch"/>) and
/// the HTTP endpoint (reader side, <c>DashStreamEndpoints</c> in <c>RizoCast.Receiver</c>).
/// Lives in MediaCore.Receiver so the writer publishes without referencing the higher
/// RizoCast.Receiver layer (CLAUDE.md §Library-first); the reader consumes via DI.
///
/// <para>
/// Live vs closed: while a segment is being written, <see cref="TryGetLive"/> returns its
/// <see cref="SegmentBuffer"/> for chunked streaming. Once the fragment closes the buffer
/// is removed and requests fall through to on-disk service under the per-session sharded
/// layout (<see cref="DashStorageLayout"/>, ADR-0030) via <see cref="GetSegmentFilePath"/>
/// / <see cref="GetInitFilePath"/>.
/// </para>
///
/// <para>
/// Session scoping: <see cref="CurrentSessionId"/> reflects the latest
/// <see cref="IDashSegmentRegistryWriter.BeginSession"/> (null when none active). The HTTP
/// endpoint compares the request's <c>{session}</c> to it to choose the live long-poll path
/// (matching session) vs straight-from-disk (historical — no live writer can produce it).
/// </para>
/// </summary>
public interface IDashSegmentRegistry
{
    /// <summary>
    /// Live <see cref="SegmentBuffer"/> for a (rep, segment-number) pair, or <c>null</c>
    /// when not currently being written (caller falls back to on-disk service).
    /// </summary>
    SegmentBuffer? TryGetLive(string repId, long segmentNumber);

    /// <summary>
    /// Returns the absolute MPD path for the current session, or <c>null</c> when no
    /// session is active. Computed as
    /// <see cref="DashStorageLayout.GetManifestPath"/> of the session root.
    /// </summary>
    string? CurrentManifestPath { get; }

    /// <summary>
    /// The active session ID (e.g. <c>runtime-2026-05-23-18-47-00</c>), or <c>null</c>
    /// when no session is active. HTTP endpoint compares to the URL's <c>{session}</c>
    /// path parameter to gate the live long-poll path.
    /// </summary>
    string? CurrentSessionId { get; }

    /// <summary>
    /// Absolute disk path of a media segment in the current session (sharded by bucket via
    /// <see cref="DashStorageLayout.GetSegmentPath"/>), or <c>null</c> if no session is active
    /// or <paramref name="repId"/> is unknown. Does NOT check file existence — caller does.
    /// </summary>
    string? GetSegmentFilePath(string repId, long segmentNumber);

    /// <summary>
    /// Absolute disk path of a rep's init segment in the current session (via
    /// <see cref="DashStorageLayout.GetInitPath"/>, not sharded — one per rep per session),
    /// or <c>null</c> if no session is active or <paramref name="repId"/> is unknown.
    /// </summary>
    string? GetInitFilePath(string repId);

    /// <summary>
    /// Long-poll variant of <see cref="TryGetLive"/> — block up to <paramref name="timeout"/>
    /// for <paramref name="segmentNumber"/> to start being written.
    /// Already live → returns immediately. More than <c>max+2</c> ahead of the current
    /// max-opened segment → returns <c>null</c> immediately (caps the worst case so a player
    /// asking for segment 100 when only 5 exist doesn't hold the request). Otherwise registers
    /// a waiter; <c>null</c> on timeout, the new buffer on <c>OpenSegment</c>.
    /// </summary>
    Task<SegmentBuffer?> WaitForSegmentAsync(string repId, long segmentNumber, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>
/// Mutable writer-side surface — only <see cref="DashBranch"/> and the orchestrator
/// call these. Kept separate from <see cref="IDashSegmentRegistry"/> so endpoint code
/// can take only the read-side interface (DI'd as the same instance, exposed twice).
/// </summary>
internal interface IDashSegmentRegistryWriter : IDashSegmentRegistry
{
    /// <summary>
    /// Begin a new session — clears all prior per-(rep, seg) state and latches the new
    /// identity. Path derivation is delegated to <see cref="DashStorageLayout"/>; the
    /// registry stores the derived session root and exposes per-file paths.
    /// </summary>
    /// <param name="sessionId">Session ID, already collision-resolved by the orchestrator;
    /// MUST satisfy <see cref="DashStorageLayout.IsValidSessionId"/>.</param>
    /// <param name="dashRootAbsolute">Absolute path to <c>&lt;wwwroot&gt;/&lt;dash.root&gt;</c>
    /// (the parent of all session folders).</param>
    void BeginSession(string sessionId, string dashRootAbsolute);

    /// <summary>End the current session — closes any open segments + clears all maps. Idempotent.</summary>
    void EndSession();

    /// <summary>
    /// Register that <paramref name="repId"/> exists in the current session so path
    /// resolution can succeed for it (existence tracking is the only per-rep state).
    /// Idempotent.
    /// </summary>
    void RegisterRep(string repId);

    /// <summary>
    /// Atomically close the previous segment (if any) and open a new one for
    /// (repId, segmentNumber). Returns the fresh <see cref="SegmentBuffer"/> the
    /// writer should <see cref="SegmentBuffer.Append"/> chunks into.
    /// </summary>
    SegmentBuffer OpenSegment(string repId, long segmentNumber);

    /// <summary>Close the currently-open segment for <paramref name="repId"/> (if any) without opening a new one — used on session stop.</summary>
    void CloseCurrentSegment(string repId);
}
