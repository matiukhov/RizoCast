using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Source;
using RizoCast.Source.Config;

namespace RizoCast.Source.Api;

/// <summary>
/// HTTP handlers for the <c>/api/config</c> group. Behavior follows
/// <see href="../../../docs/api.md#config">api.md §Config</see> and
/// <see href="../../../docs/adr/0010-no-config-validation-trust-operator.md">ADR-0010</see>:
/// no semantic validation, full-document overwrite, structural deserialization is the only
/// load-time guard.
/// </summary>
internal static class ConfigEndpoints
{
    public static RouteGroupBuilder MapConfig(this RouteGroupBuilder group)
    {
        group.MapGet("/", GetConfig);
        group.MapPut("/", PutConfig);
        return group;
    }

    private static IResult GetConfig(ISourceConfigStore store) =>
        Results.Json(store.Current, RizoCastJsonContext.Default.SourceConfig, statusCode: 200);

    /// <summary>
    /// The only write path: "apply now, everything restarts" (<see cref="ISourceConfigStore.WriteAsync"/>,
    /// ADR-0019). Deserialization failure is rewritten to <see cref="ErrorCodes.InternalError"/> 500
    /// (malformed body is the operator's responsibility, ADR-0010) to keep a stable wire shape
    /// instead of the framework's default 400.
    /// </summary>
    private static async Task<IResult> PutConfig(
        SourceConfig body,
        ISourceConfigStore store,
        CancellationToken cancellationToken)
    {
        try
        {
            await store.WriteAsync(body, cancellationToken).ConfigureAwait(false);
            // 200 with empty object per api.md; literal avoids a one-field DTO.
            return Results.Text("{}", "application/json", statusCode: 200);
        }
        catch (System.Exception ex)
        {
            // Catch-all 500 (api.md §PUT error table): stack goes to the file log; wire body
            // stays structured (errorCode + traceId) for the UI to render without parsing.
            return ErrorResults.Json(
                ErrorCodes.InternalError,
                ex.Message,
                statusCode: 500);
        }
    }
}
