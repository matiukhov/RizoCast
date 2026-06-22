using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RizoCast.Receiver.Config;

namespace RizoCast.Receiver.Api;

/// <summary>
/// Liveness + readiness probes. <c>/healthz</c> is a fixed literal; <c>/readyz</c> gates on
/// config-store load. Mirror of Source's <c>HealthEndpoints</c> minus the hardware-detection
/// arm (Receiver has no device probing).
/// </summary>
internal static class HealthEndpoints
{
    public static IEndpointRouteBuilder MapHealth(this IEndpointRouteBuilder app)
    {
        app.MapGet("/healthz", () => Results.Text("{\"status\":\"ok\"}", "application/json"));
        app.MapGet("/readyz", Ready);
        return app;
    }

    private static IResult Ready(IReceiverConfigStore config)
    {
        // config.Current throws before LoadAsync runs. The hosted service guarantees load
        // before Kestrel accepts traffic; this try/catch covers the brief startup window
        // where /readyz may be probed before ReceiverStartupHostedService.StartAsync completes.
        try
        {
            _ = config.Current;
        }
        catch (System.InvalidOperationException)
        {
            return Results.Text(
                "{\"status\":\"not_ready\",\"reason\":\"config_loading\"}",
                "application/json",
                statusCode: 503);
        }

        return Results.Text("{\"status\":\"ready\"}", "application/json", statusCode: 200);
    }
}
