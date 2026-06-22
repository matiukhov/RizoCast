using System;
using System.Collections.Generic;

namespace RizoCast.MediaCore.Source.Rtsp;

/// <summary>
/// Per-session RTSP log file under <c>data/logs/rtsp/runtime-&lt;sessionId&gt;.log</c>; created on
/// <c>client-connected</c>, closed on <c>closed</c>. Per-session (not one mixed log) so the operator gets a
/// focused, attachable event stream per client instead of interleaved sessions. Format: JSON Lines, each
/// record with <c>ts</c> (UTC ISO-8601), <c>event</c> (short tag), and an open dictionary of fields.
/// </summary>
public interface IRtspSessionLog : IDisposable
{
    /// <summary>
    /// Append a JSON Lines record. No-op after <see cref="IDisposable.Dispose"/>. Thread-safe so concurrent
    /// GStreamer signal callbacks for the same client don't tear writes.
    /// </summary>
    void Log(string @event, IReadOnlyDictionary<string, object?>? props = null);
}

/// <summary>
/// DI-resolvable factory for <see cref="IRtspSessionLog"/>. Keeps path/directory construction out of
/// <see cref="RtspServerHost"/> (which shouldn't know about <c>data/</c> paths). Implemented by
/// <see cref="RizoCast.Source.Logging.RtspSessionLogFactory"/>.
/// </summary>
public interface IRtspSessionLogFactory
{
    /// <summary>
    /// Create a log scope for <paramref name="sessionId"/>; disposing it flushes + closes the file.
    /// <paramref name="sessionId"/> is the filename suffix and must be filesystem-safe (the <c>rtsp-&lt;hex8&gt;</c> format is).
    /// </summary>
    IRtspSessionLog Create(string sessionId);
}
