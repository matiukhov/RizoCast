using System.Collections.Generic;

namespace RizoCast.Source.Logging;

/// <summary>
/// Category-prefix constants deciding which records the Source terminal sink prints; matched to
/// the <c>RizoCast.Source.*</c> and <c>RizoCast.MediaCore.Source.*</c> namespaces. Consumed by
/// <see cref="SourceServicesExtensions.AddRizoCastSource"/> via <see cref="AllPrefixes"/> and
/// passed to the host-agnostic <c>RizoCastLoggerProvider</c> (Receiver supplies its own). The
/// MediaCore prefixes surface pipeline lifecycle events (Acquire/Open/Close, RTSP connect,
/// recycle, bus errors) in the terminal so the operator has one live view without tailing JSON.
/// </summary>
internal static class LoggingCategories
{
    public const string Runtime = "RizoCast.Source.Runtime";
    public const string Config = "RizoCast.Source.Config";
    public const string Capture = "RizoCast.Source.Capture";
    public const string Host = "RizoCast.Source.Host";
    /// <summary>
    /// <c>RizoCast.MediaCore.Source.*</c> umbrella — covers
    /// <c>RizoCast.MediaCore.Source.Lifecycle</c> (Acquire/Release/grace),
    /// <c>RizoCast.MediaCore.Source.Pipeline</c> (Open/Close/levels collector),
    /// <c>RizoCast.MediaCore.Source.Rtsp</c> (server bound, client connect/close,
    /// media-configure, recycle).
    /// </summary>
    public const string MediaCore = "RizoCast.MediaCore.Source";

    /// <summary>
    /// All Source-side prefixes (scan order irrelevant for correctness). Materialised once at type
    /// init so the host doesn't reallocate per provider construction.
    /// </summary>
    public static IReadOnlyList<string> AllPrefixes { get; } = new[]
    {
        Runtime,
        Config,
        Capture,
        Host,
        MediaCore,
    };
}
