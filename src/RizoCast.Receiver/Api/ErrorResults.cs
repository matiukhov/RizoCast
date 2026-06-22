using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Json;

namespace RizoCast.Receiver.Api;

/// <summary>
/// Builds the canonical <see cref="ErrorResponse"/> payload for every Receiver error path.
/// Duplicated from <c>RizoCast.Source.Api.ErrorResults</c> rather than promoted to Contracts,
/// because it depends on <see cref="IResult"/> and Contracts is intentionally web-framework-free.
/// </summary>
internal static class ErrorResults
{
    public static IResult Json(
        string code,
        string message,
        int statusCode,
        JsonElement? details = null)
    {
        var body = new ErrorResponse
        {
            Code = code,
            Message = message,
            Details = details,
            TraceId = Activity.Current?.TraceId.ToString(),
        };

        return Results.Json(body, RizoCastJsonContext.Default.ErrorResponse, statusCode: statusCode);
    }
}
