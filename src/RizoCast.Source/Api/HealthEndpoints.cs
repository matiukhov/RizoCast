using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RizoCast.Source.Capture;
using RizoCast.Source.Config;
using RizoCast.Contracts.Source;

namespace RizoCast.Source.Api;

/// <summary>
/// Liveness + readiness probes (<see href="../../../docs/api.md#health">api.md §Health</see>).
/// </summary>
internal static class HealthEndpoints
{
    /// <summary>
    /// Maps <c>/healthz</c> (liveness) and <c>/readyz</c> (readiness). Bodies are text literals
    /// because reflection-based serialization is forbidden and a one-field liveness DTO is overkill.
    /// </summary>
    public static IEndpointRouteBuilder MapHealth(this IEndpointRouteBuilder app)
    {
        app.MapGet("/healthz", () => Results.Text("{\"status\":\"ok\"}", "application/json"));
        app.MapGet("/readyz", Ready);
        return app;
    }

    /// <summary>
    /// Readiness rule from api.md: ready when (a) the config store has loaded a document
    /// and (b) hardware detection is idle. A running detection returns 503 with
    /// <c>reason="hardware_detection_running"</c> so the SourceAdminClient can render the
    /// splash overlay without having to poll the detection-status endpoint separately.
    /// </summary>
    private static IResult Ready(ISourceConfigStore config, IServiceProvider services)
    {
        // Resolve detection via IServiceProvider rather than a typed parameter because
        // IHardwareDetectionService is not yet registered (W3 deps E2/E3 are blocked);
        // skipping the type-binding lets /readyz answer correctly today and pick up the
        // detection signal automatically when E6 wires the service.
        var detection = (IHardwareDetectionService?)services.GetService(typeof(IHardwareDetectionService));

        // Accessing config.Current throws when LoadAsync has not run yet — the hosted
        // service guarantees Load completes before Kestrel accepts traffic, but we still
        // wrap in try/catch to honor the "503 while bootstrapping" contract from api.md.
        try
        {
            _ = config.Current;
        }
        catch (System.InvalidOperationException)
        {
            // Three readiness bodies are emitted as text literals (not Results.Json on
            // anonymous objects) because reflection-based serialization is forbidden by
            // the architecture invariants — and a one-off Contracts DTO would be overkill.
            return Results.Text(
                "{\"status\":\"not_ready\",\"reason\":\"config_loading\"}",
                "application/json",
                statusCode: 503);
        }

        if (detection is not null && detection.GetStatus().State == HardwareDetectionStateValue.Running)
        {
            return Results.Text(
                "{\"status\":\"not_ready\",\"reason\":\"hardware_detection_running\"}",
                "application/json",
                statusCode: 503);
        }

        return Results.Text("{\"status\":\"ready\"}", "application/json", statusCode: 200);
    }
}
