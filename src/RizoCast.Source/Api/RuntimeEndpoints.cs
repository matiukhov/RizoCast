using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using RizoCast.Source.Runtime;

namespace RizoCast.Source.Api;

/// <summary>
/// Route table for <c>/api/runtime</c>; handlers live in <see cref="RuntimeEndpointHandlers"/>
/// next to the runtime state machine they touch.
/// </summary>
internal static class RuntimeEndpoints
{
    public static RouteGroupBuilder MapRuntime(this RouteGroupBuilder group)
    {
        group.MapGet("/status", RuntimeEndpointHandlers.GetStatus);
        group.MapPost("/start", RuntimeEndpointHandlers.Start);
        group.MapPost("/stop", RuntimeEndpointHandlers.Stop);
        group.MapPost("/restart", RuntimeEndpointHandlers.Restart);
        return group;
    }
}
