using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace RizoCast.Source.Api;

/// <summary>
/// Maps the full Source HTTP/WebSocket surface onto the host's <see cref="IEndpointRouteBuilder"/>
/// (<see href="../../../docs/solution-layout.md#endpoint-mapping-convention">solution-layout.md §Endpoint mapping convention</see>).
/// The host calls only this method; group composition lives in the per-group extension methods.
/// </summary>
public static class SourceEndpointMapper
{
    public static IEndpointRouteBuilder MapSourceApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapHealth();

        var api = app.MapGroup("/api");
        api.MapGroup("/config").MapConfig();
        api.MapGroup("/capture").MapCapture();
        // Read-only projections of the source pool + virtual devices (ADR-0042/0044).
        // Authoring is full-document via PUT /api/config (ADR-0010); these only list state.
        api.MapGroup("/sources").MapSources();
        api.MapGroup("/devices").MapDevices();
        api.MapGroup("/runtime").MapRuntime();
        // /api/tls/provision generates a self-signed cert and returns the TlsConfig block for
        // the UI to save via PUT /api/config; never writes config itself (ADR-0010, ADR-0054).
        api.MapGroup("/tls").MapTls();

        // Single unified state WebSocket (ADR-0065): full snapshot on (re)connect, targeted
        // per-domain push on change, levels per-connection subscription at 10 Hz.
        //
        // Cancellation links context.RequestAborted (client disconnect) AND
        // ApplicationStopping (Ctrl+C / SCM stop). Without the second token the broadcaster's
        // WaitForReadAsync loop never exits until ShutdownTimeout fires, stalling shutdown
        // while a session is open. Same fix in the MJPEG preview endpoint.
        app.Map("/api/state/ws", async (
            HttpContext context,
            StateFeedBroadcaster broadcaster,
            IHostApplicationLifetime appLifetime) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, appLifetime.ApplicationStopping);
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await broadcaster.PumpAsync(socket, cts.Token);
        });

        return app;
    }
}
