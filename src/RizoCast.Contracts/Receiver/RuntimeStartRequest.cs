namespace RizoCast.Contracts.Receiver;

/// <summary>
/// Body of <c>POST /api/runtime/start</c> (and <c>/restart</c>). Names the virtual device whose
/// <c>/devices/&lt;name&gt;</c> mount the Receiver ingests for this run (ADR-0044). The mount is
/// resolved LIVE from Source <c>GET /api/devices</c> at start — it is NEVER persisted (there is no
/// <c>SourceLinkConfig.MountPoint</c>). Control-plane selection only; media facts still derive from
/// RTSP (CLAUDE.md §Control vs media plane).
/// </summary>
public sealed record RuntimeStartRequest
{
    /// <summary>The <see cref="VirtualDevice.Name"/> (= RTSP mount segment) to ingest. Required, non-blank.</summary>
    public required string DeviceName { get; init; }
}
