using System.Text.Json;

namespace RizoCast.Contracts.Errors;

/// <summary>
/// Uniform body shape returned by every API error path. Mirrors
/// <see href="../../docs/error-catalog.md#error-response-shape">error-catalog.md §Error response shape</see>.
/// HTTP status is set by the endpoint; clients should dispatch on <see cref="Code"/>, not status.
/// </summary>
public sealed record ErrorResponse
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public JsonElement? Details { get; init; }
    public string? TraceId { get; init; }
}
