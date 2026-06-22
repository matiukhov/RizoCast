using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RizoCast.Receiver.Runtime;

namespace RizoCast.Receiver.Api;

/// <summary>
/// Single extension method mapping the full Receiver HTTP/WebSocket surface onto the host's
/// <see cref="IEndpointRouteBuilder"/>. Mirror of Source's <c>SourceEndpointMapper</c>: the
/// host calls only this method; per-group composition lives in the per-group extension methods
/// (<see cref="HealthEndpoints.MapHealth"/>, <see cref="ConfigEndpoints.MapConfig"/>,
/// <see cref="RuntimeEndpoints.MapRuntime"/>, <see cref="SourceProxyEndpoints.MapSourceProxy"/>,
/// <see cref="RecordingsEndpoints.MapRecordings"/>, <see cref="DashEndpoints.MapDash"/>,
/// <see cref="LiveEndpoints.MapLive"/>).
/// </summary>
public static class ReceiverEndpointMapper
{
    public static IEndpointRouteBuilder MapReceiverApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapHealth();

        var api = app.MapGroup("/api");
        api.MapGroup("/config").MapConfig();
        api.MapGroup("/runtime").MapRuntime();
        api.MapGroup("/recordings").MapRecordings();
        api.MapGroup("/dash").MapDash();
        api.MapGroup("/source").MapSourceProxy();
        // ADR-0055 — Receiver's own HTTPS toggle: POST /api/tls/provision mints a self-signed
        // cert for the :5080 listener via the shared host-agnostic provisioner (RizoCast.Hosting).
        api.MapGroup("/tls").MapTls();
        // /api/live is a leaf endpoint (no sub-routes) — top-level Map, no single-endpoint group.
        app.MapLive();

        // WebSocket sits outside MapGroup (RouteGroupBuilder has no first-class WebSocket entry).
        // Cancellation links BOTH RequestAborted (client disconnect) AND ApplicationStopping
        // (Ctrl+C / SCM stop) to avoid a 30 s shutdown drain.
        app.Map("/api/runtime/status/ws", async (
            HttpContext context,
            ReceiverRuntimeStatusBroadcaster broadcaster,
            IHostApplicationLifetime appLifetime) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted,
                appLifetime.ApplicationStopping);
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await broadcaster.PumpAsync(socket, cts.Token);
        });

        return app;
    }
}
