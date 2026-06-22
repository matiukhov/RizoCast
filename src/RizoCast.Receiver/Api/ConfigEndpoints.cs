using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Receiver;
using RizoCast.Receiver.Config;

namespace RizoCast.Receiver.Api;

/// <summary>
/// HTTP handlers for <c>/api/config</c>. Same semantics as Source: full-document overwrite,
/// no semantic validation per
/// <see href="../../../docs/adr/0010-no-config-validation-trust-operator.md">ADR-0010</see>;
/// structural deserialization is the only load-time guard.
/// </summary>
internal static class ConfigEndpoints
{
    public static RouteGroupBuilder MapConfig(this RouteGroupBuilder group)
    {
        group.MapGet("/", GetConfig);
        group.MapPut("/", PutConfig);
        return group;
    }

    private static IResult GetConfig(IReceiverConfigStore store) =>
        Results.Json(store.Current, RizoCastJsonContext.Default.ReceiverConfig, statusCode: 200);

    private static async Task<IResult> PutConfig(
        ReceiverConfig body,
        IReceiverConfigStore store,
        CancellationToken cancellationToken)
    {
        try
        {
            await store.WriteAsync(body, cancellationToken).ConfigureAwait(false);
            return Results.Text("{}", "application/json", statusCode: 200);
        }
        catch (System.Exception ex)
        {
            // Catch-all 500 (as Source's PutConfig): malformed bodies are the operator's
            // responsibility per ADR-0010; structured wire shape (errorCode + traceId) lets
            // the WebClient render a toast without parsing.
            return ErrorResults.Json(
                ErrorCodes.InternalError,
                ex.Message,
                statusCode: 500);
        }
    }
}
