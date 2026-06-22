using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Source;

namespace RizoCast.Source.Api;

/// <summary>
/// Builds the canonical <see cref="ErrorResponse"/> payload for every endpoint error path.
/// The current <see cref="Activity"/> supplies <c>traceId</c> automatically; source-gen
/// <see cref="RizoCastJsonContext"/> handles serialization.
/// </summary>
public static class ErrorResults
{
    /// <summary>
    /// Builds an <see cref="ErrorResponse"/> result. <paramref name="details"/> is the only
    /// freeform field; anonymous objects there fall back to reflection serialization rather
    /// than forcing every error site to declare a concrete DTO for AOT trimming.
    /// </summary>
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

    /// <summary>
    /// Per-substream runnability 409. Shared by video/audio substream endpoints for an identical
    /// envelope <c>{ code: "config_not_runnable", message, details: { substream, missingFields },
    /// traceId }</c>; <paramref name="substream"/> lets the UI highlight the right Settings group.
    /// </summary>
    public static IResult JsonForRunnability(SubstreamRunnability runnability, string substream)
    {
        // Reflection serialization: details shape is endpoint-specific and tiny.
        var details = JsonSerializer.SerializeToElement(new
        {
            substream,
            missingFields = runnability.MissingFields,
        });
        return Json(
            code: ErrorCodes.ConfigNotRunnable,
            message: $"Source {substream} substream is not yet runnable — fill the listed fields in Settings.",
            statusCode: StatusCodes.Status409Conflict,
            details: details);
    }
}
