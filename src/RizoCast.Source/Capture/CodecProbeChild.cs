using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace RizoCast.Source.Capture;

/// <summary>
/// Child-process entry point for the out-of-process codec probe
/// (<see href="../../../docs/adr/0048-subprocess-isolated-codec-probe.md">ADR-0048</see>). The
/// host re-enters its binary as <c>Source.Host.exe --probe-codecs --element &lt;X&gt;</c> and
/// <see cref="RizoCast.Source.Host.Program"/> dispatches here before any Kestrel binding.
/// <c>public</c> only because <c>Source.Host</c> is a separate assembly and the probe internals
/// are <c>internal</c> to <c>RizoCast.Source</c>; keeping dispatch here keeps the host a thin
/// arg-parser (CLAUDE.md §Library-first). Crash isolation: a native crash registering an
/// <c>nv*</c>/<c>qsv*</c>/<c>mf*</c> encoder kills only this sacrificial child, which the parent
/// (<see cref="SubprocessCodecProber"/>) maps to <c>probe_crashed</c>.
/// </summary>
public static class CodecProbeChild
{
    /// <summary>
    /// Probe each requested element in this process and emit results to stdout as JSON Lines
    /// (one <see cref="ProbeResult"/> object per line) — the wire contract consumed by
    /// <see cref="SubprocessCodecProber"/>. Initializes GStreamer (portable <c>runtime/</c> or
    /// operator-provisioned, same path as a real start), probes serially via
    /// <see cref="GstEncoderProber.ProbeSingle"/>, then tears the runtime down.
    /// </summary>
    /// <param name="elements">Elements to probe (1..N). Unknown/empty entries are tolerated — each yields a clean unavailable line rather than a crash, per ADR-0048's "never throw across the child boundary".</param>
    /// <returns>
    /// <c>0</c> once every requested element has been probed and its line written — a clean
    /// <c>Available=false</c> result is still a successful <i>probe run</i>. Only an unexpected
    /// managed failure (e.g. GStreamer init throwing) returns <c>1</c>. A native crash kills the
    /// process with an OS crash exit code, which is precisely the signal the parent needs.
    /// </returns>
    public static int Run(IReadOnlyList<string> elements)
    {
        // Route the managed logger to STDERR only: stdout must carry nothing but the JSON
        // Lines, otherwise the parent's per-line deserialize would choke on diagnostics.
        // GStreamer's own native logging already goes to stderr / log files, but we force
        // the managed logger stderr-only regardless (ADR-0048 §B1 stdout-purity rule).
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.AddSimpleConsole();
            // LogToStandardErrorThreshold=Trace forces ALL console-logged levels onto stderr
            // so stdout stays a pure JSON-Lines stream for the parent (ADR-0048 §B1). The
            // threshold lives on ConsoleLoggerOptions (the AddConsole family), not on the
            // formatter options, hence a separate Configure call.
            builder.Services.Configure<Microsoft.Extensions.Logging.Console.ConsoleLoggerOptions>(
                options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        });
        var logger = loggerFactory.CreateLogger("RizoCast.Source.Capture.CodecProbeChild");

        try
        {
            // The child needs only the GStreamer runtime — no --config, no data dir. Mirrors
            // the --check-runtime short-circuit's pre-host init contract.
            GstRuntime.EnsureInitialized(logger);

            var prober = new GstEncoderProber(
                loggerFactory.CreateLogger<GstEncoderProber>());

            // Serial across elements within this child (a single child only ever carries one
            // hardware-risky element, or the whole software batch — see SubprocessCodecProber
            // partitioning). CancellationToken.None: the parent enforces the watchdog by
            // killing the process tree, so the child has no in-band cancellation source.
            foreach (var element in elements)
            {
                var result = prober.ProbeSingle(element, CancellationToken.None);
                try
                {
                    // One compact JSON object per line. Serialize via source-gen (reflection-based
                    // serialization is forbidden codebase-wide) and write a trailing newline so the
                    // parent can split on lines.
                    var line = JsonSerializer.Serialize(result, CodecProbeJsonContext.Default.ProbeResult);
                    Console.Out.WriteLine(line);
                }
                catch (Exception serEx)
                {
                    // Per-element guard: a serialize/write failure for one element must NOT abort
                    // the rest of the batch (a single child carries the whole software batch — one
                    // bad line would otherwise downgrade every sibling element to probe_crashed).
                    // Honours ADR-0048's "never throw across the child boundary" for a result.
                    // The missing line degrades only THIS element to probe_crashed in the parent.
                    logger.LogError(serEx, "Failed to serialize probe result for element '{Element}'", element);
                }
            }

            // Flush explicitly: the process exits immediately after return and we must not
            // lose buffered stdout the parent is waiting to read.
            Console.Out.Flush();
            return 0;
        }
        catch (Exception ex)
        {
            // Managed init/serialize failure (not a native crash) — surface on stderr and
            // return non-zero. The parent treats a non-zero exit as probe_crashed for every
            // element this child was responsible for, which is the correct degradation.
            logger.LogError(ex, "Codec probe child failed: {Error}", ex.Message);
            return 1;
        }
        finally
        {
            // Mirror Program.Main's finally: bring GStreamer down deterministically before
            // the short-lived child exits.
            GstRuntime.Deinit();
        }
    }
}
