namespace RizoCast.MediaCore.Source.Rtsp;

/// <summary>Live count of active RTSP client sessions across all mounts (the "Viewers" number).
/// Implemented by <see cref="RtspServerHost"/>.</summary>
public interface IRtspViewerCount
{
    /// <summary>Current number of connected RTSP client sessions.</summary>
    int ActiveClientCount { get; }

    /// <summary>Raised on every client connect/disconnect so the state feed can push an updated count.</summary>
    event EventHandler? ActiveClientCountChanged;
}
