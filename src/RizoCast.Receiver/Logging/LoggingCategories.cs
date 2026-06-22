using System.Collections.Generic;

namespace RizoCast.Receiver.Logging;

/// <summary>
/// Category-prefix constants deciding which records the Receiver terminal sink prints.
/// Match the <c>RizoCast.Receiver.*</c> / <c>RizoCast.MediaCore.Receiver.*</c> namespaces;
/// consumed by the host-agnostic <c>RizoCast.Hosting.Logging.RizoCastLoggerProvider</c> via
/// <see cref="AllPrefixes"/>. Mirrors Source-side <c>LoggingCategories</c>.
///
/// <para>
/// Selectivity (logging.md §Terminal output): runtime transitions, config writes, host
/// lifecycle, source-proxy connectivity errors, and MediaCore.Receiver pipeline events get
/// terminal mirrors; everything else goes only to the JSON-Lines file. Error/Critical reach
/// the terminal unconditionally regardless of category.
/// </para>
/// </summary>
internal static class LoggingCategories
{
    /// <summary><c>RizoCast.Receiver.Runtime.*</c> — receiver state-machine transitions, runtime status broadcaster.</summary>
    public const string Runtime = "RizoCast.Receiver.Runtime";

    /// <summary><c>RizoCast.Receiver.Config.*</c> — config store load/write/diff.</summary>
    public const string Config = "RizoCast.Receiver.Config";

    /// <summary><c>RizoCast.Receiver.Hosting.*</c> — startup/shutdown hosted services + media-plane bridge.</summary>
    public const string Hosting = "RizoCast.Receiver.Hosting";

    /// <summary><c>RizoCast.Receiver.Host.*</c> — process entry point (Program.cs).</summary>
    public const string Host = "RizoCast.Receiver.Host";

    /// <summary><c>RizoCast.Receiver.SourceProxy.*</c> — typed HttpClient to Source (`/api/source/*`), `source_unreachable` events.</summary>
    public const string SourceProxy = "RizoCast.Receiver.SourceProxy";

    /// <summary>
    /// <c>RizoCast.MediaCore.Receiver.*</c> umbrella — covers
    /// <c>RizoCast.MediaCore.Receiver.Ingest</c> (shared rtspsrc lifecycle, media-facts
    /// detection, bus faults), <c>RizoCast.MediaCore.Receiver.Branching</c> (tee fanout,
    /// startup gates), <c>RizoCast.MediaCore.Receiver.Recording</c> (file finalize), and
    /// <c>RizoCast.MediaCore.Receiver.Dash</c> (cmafmux + MpdWriter lifecycle per
    /// ADR-0025).
    /// </summary>
    public const string MediaCore = "RizoCast.MediaCore.Receiver";

    /// <summary>
    /// All Receiver-side prefixes (scan order irrelevant for correctness — see
    /// <c>RizoCastLogger.ShouldTerminal</c>). Materialised once at type init to avoid
    /// per-provider reallocation.
    /// </summary>
    public static IReadOnlyList<string> AllPrefixes { get; } = new[]
    {
        Runtime,
        Config,
        Hosting,
        Host,
        SourceProxy,
        MediaCore,
    };
}
