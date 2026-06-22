using System.Threading.Tasks;

namespace RizoCast.MediaCore.Source.Rtsp;

/// <summary>
/// Operator-driven kill switch for active RTSP sessions, behind <c>POST /api/runtime/stop</c>.
/// An interface (not the internal <see cref="RtspServerHost"/> type) keeps the Source → MediaCore.Source
/// arrow one-way. Not per-client and not graceful: clients are closed immediately via
/// <c>gst_rtsp_client_close</c> — "stop" means everything off, now.
/// </summary>
public interface IRtspClientKicker
{
    /// <summary>
    /// Terminate every active RTSP client session (TCP close + RTSP final response). Returns once kicks are
    /// dispatched; socket close is fire-and-forget. No-op when no clients are connected.
    /// </summary>
    Task KickAllClientsAsync();
}
