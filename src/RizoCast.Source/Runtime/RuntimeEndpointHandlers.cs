using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Runtime;
using RizoCast.MediaCore.Source.Lifecycle;
using RizoCast.MediaCore.Source.Preview;
using RizoCast.MediaCore.Source.Rtsp;

namespace RizoCast.Source.Runtime;

/// <summary>
/// HTTP handlers for the <c>/api/runtime/*</c> group. The Source capture lifecycle is
/// purely demand-driven by <c>preview</c> and <c>rtsp</c> consumers. There is no
/// operator-held "manual" force-open kind.
/// <list type="bullet">
///   <item><description><c>POST /start</c> — <b>passive</b>. Returns the current
///     runtime status. Does not acquire a hardware reservation. Hardware opens
///     automatically on the first <c>preview</c> or <c>rtsp</c> acquire (via the
///     MJPEG preview endpoint or an inbound RTSP client).</description></item>
///   <item><description><c>POST /stop</c> — <b>kick + drain</b>. Disconnects every
///     active RTSP client via <see cref="IRtspClientKicker.KickAllClientsAsync"/>
///     and cancels every active preview MJPEG stream via
///     <see cref="PreviewConnectionRegistry.CancelAllAsync"/>. Both paths release
///     their lifecycle handles synchronously; the producer's
///     <see cref="ICaptureLifecycle"/> sees refcount drop to zero and the natural
///     <b>15-second grace timer</b> starts. If a consumer reattaches inside the
///     grace window the producer survives.</description></item>
///   <item><description><c>POST /restart</c> — <see cref="Stop"/> + brief settle.
///     There is no explicit "start" step anymore — a fresh consumer will pick the
///     producer back up on demand.</description></item>
/// </list>
///
/// <para>
/// <b>Rationale.</b> The previous design held a singleton <c>"manual"</c>
/// lifecycle handle inside the operator's process for the entire window between
/// <c>/start</c> and <c>/stop</c>. When a dependent process (e.g. Receiver) crashed
/// without calling <c>/stop</c>, the manual refcount kept the producer open and the
/// hardware locked, even though no real consumer existed. The 2026-05-19 operator
/// session 10:45 (rtsp-0c061fa5) made the failure mode concrete: the Receiver was
/// force-killed, the RTSP TCP socket FIN'd, <c>gst_rtsp_client_close</c> fired,
/// the <c>rtsp</c> refcount went 1→0, but the <c>manual</c> refcount stayed at 1
/// (from the operator's earlier <c>/start</c>) and the producer never grace-closed.
/// Result: <c>mfvideosrc</c> + <c>wasapi2src</c> held the camera + microphone
/// indefinitely. See <see href="../../../docs/adr/0011-shared-source-capture-refcount.md">ADR-0011</see>
/// (revised in the same PR) for the canonical statement of the demand-driven model.
/// </para>
/// </summary>
public static class RuntimeEndpointHandlers
{
    public static IResult GetStatus(IRuntimeStateProvider runtime) =>
        Results.Json(runtime.Current, RizoCastJsonContext.Default.RuntimeStatus, statusCode: 200);

    /// <summary>
    /// Passive status endpoint. Returns the runtime snapshot without touching the
    /// lifecycle. Kept for backwards compatibility with callers (the WebClient via
    /// the Receiver's <c>/api/source/runtime/start</c> proxy) that historically
    /// triggered an explicit warm-up — the new semantics open hardware on demand
    /// from the first <c>preview</c> or <c>rtsp</c> consumer, so this endpoint has
    /// nothing to do.
    /// </summary>
    public static IResult Start(
        IRuntimeStateProvider runtime,
        ILogger<SourceRuntimeState> logger)
    {
        logger.LogInformation(
            "runtime-start: passive (demand-driven lifecycle — hardware opens on first preview/rtsp consumer)");
        return Results.Json(runtime.Current, RizoCastJsonContext.Default.RuntimeStatus, statusCode: 202);
    }

    /// <summary>
    /// Detach every active consumer so the lifecycle's natural grace timer (15 s)
    /// closes the producer. Order:
    /// <list type="number">
    ///   <item><description><see cref="IRtspClientKicker.KickAllClientsAsync"/>:
    ///     disconnects active RTSP sessions BEFORE the pipeline closes so clients
    ///     see a clean disconnect rather than mid-stream EOS.
    ///     <c>gst_rtsp_client_close</c> fires the <c>closed</c> signal that
    ///     <see cref="Rtsp.RtspServerHost"/>'s <c>OnClientClosed</c> uses to
    ///     release the per-session <c>rtsp</c> handle.</description></item>
    ///   <item><description><see cref="PreviewConnectionRegistry.CancelAllAsync"/>:
    ///     trips the <c>CancellationTokenSource</c> linked to each active device-preview
    ///     MJPEG stream (<c>GET /api/devices/{name}/preview</c>, W10.9 I3). The streaming
    ///     endpoint breaks out of its write loop and its <c>finally</c> disposes the
    ///     <c>DevicePreviewHost</c>, releasing the per-source <c>compose</c> refcounts.</description></item>
    /// </list>
    /// After both run, the per-kind refcounts are 0 and
    /// <see cref="ICaptureLifecycle.ReleaseAsync"/>'s natural grace path takes
    /// over. We do NOT call <see cref="ICaptureLifecycle.ForceCloseAsync"/> here —
    /// operator's "stop" semantics now respect the 15-second grace window so a
    /// quick reconnect (e.g. Receiver auto-restart) keeps the producer warm.
    /// Truly immediate close still happens via a host shutdown / config recycle,
    /// which uses <c>ForceCloseAsync</c> internally.
    /// </summary>
    public static async Task<IResult> Stop(
        PreviewConnectionRegistry previewConnections,
        IRtspClientKicker rtspKicker,
        ILogger<SourceRuntimeState> logger,
        CancellationToken cancellationToken)
    {
        logger.LogInformation("runtime-stop: kicking consumers (RTSP + preview), letting grace timer close the producer");
        await rtspKicker.KickAllClientsAsync().ConfigureAwait(false);
        await previewConnections.CancelAllAsync().ConfigureAwait(false);
        return Results.Json(new { state = "stopping" }, statusCode: 202);
    }

    /// <summary>
    /// Sequential <see cref="Stop"/> + <see cref="Start"/>. The brief delay lets
    /// the pipeline's PAUSED → NULL transition settle so the grace timer + any
    /// reattach decision happens against a clean baseline. With the new
    /// demand-driven semantics <see cref="Start"/> is itself a no-op — the
    /// producer reopens automatically when the operator's UI re-attaches preview
    /// or a downstream RTSP client reconnects.
    /// </summary>
    public static async Task<IResult> Restart(
        IRuntimeStateProvider runtime,
        PreviewConnectionRegistry previewConnections,
        IRtspClientKicker rtspKicker,
        ILogger<SourceRuntimeState> logger,
        CancellationToken cancellationToken)
    {
        await Stop(previewConnections, rtspKicker, logger, cancellationToken).ConfigureAwait(false);
        // 100 ms is empirically sufficient for the pipeline NULL transition +
        // WASAPI/MF device release to settle. With the grace timer in play the
        // producer might still be alive at this point; that is fine — a fresh
        // consumer attach simply cancels the grace and resurrects.
        await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        return Start(runtime, logger);
    }
}
