using System.Text.Json.Serialization;

namespace RizoCast.Source.Capture;

/// <summary>
/// Source-generated JSON context for the <see cref="ProbeResult"/> wire shape exchanged
/// across the codec-probe child↔parent boundary (ADR-0048). Child serializes one result per
/// element to stdout (JSON Lines); parent deserializes with the same context. Reflection
/// serialization is banned codebase-wide; internal + Source-local, so not in the shared
/// <c>RizoCast.Contracts</c> context. <c>UseStringEnumConverter</c> round-trips
/// <see cref="ProbeCategory"/> by name so the contract stays stable if the enum is reordered.
/// </summary>
[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
[JsonSerializable(typeof(ProbeResult))]
internal sealed partial class CodecProbeJsonContext : JsonSerializerContext
{
}
