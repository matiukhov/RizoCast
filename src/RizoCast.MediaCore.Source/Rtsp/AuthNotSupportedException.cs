using System;

namespace RizoCast.MediaCore.Source.Rtsp;

/// <summary>
/// Thrown when RTSP credentials mode is <c>basic</c>; only <c>anonymous</c> is supported.
/// CLAUDE.md §Architectural invariants pins <c>auth.mode = "disabled"</c>; basic-auth requires
/// a dedicated ADR (none yet). Mapped to <c>auth_not_supported</c> at the API boundary.
/// </summary>
internal sealed class AuthNotSupportedException : InvalidOperationException
{
    public AuthNotSupportedException(string mode)
        : base($"RTSP credentials.mode='{mode}' is not supported in Phase 1b. Only 'anonymous' is valid.")
    {
        Mode = mode;
    }

    public string Mode { get; }
}
