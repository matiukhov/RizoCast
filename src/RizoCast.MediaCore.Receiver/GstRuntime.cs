using System;
using System.IO;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace RizoCast.MediaCore.Receiver;

/// <summary>
/// Process-wide gateway that calls <see cref="Gst.Application.Init()"/> exactly once for the
/// Receiver process. Mirror of <c>RizoCast.Source.Capture.GstRuntime</c>, kept independent
/// because <c>RizoCast.Receiver</c> cannot reference <c>RizoCast.Source</c> (peer modules).
///
/// <para>
/// Two runtime modes (same as Source):
/// <list type="number">
///   <item><description><b>Portable</b> — sibling <c>runtime/</c> ships a curated GStreamer
///     1.29+ MSVC x64 build (ADR-0013).</description></item>
///   <item><description><b>Operator-provisioned</b> — dev fallback: GStreamer 1.29+ on PATH.
///     We ship bindings only, not the bundle (ADR-0022 supersedes ADR-0012).</description></item>
/// </list>
/// </para>
/// </summary>
public static class GstRuntime
{
    /// <summary>Interlocked boot-once flag — prevents the version-banner log line duplicating across DI re-resolutions (native Init is itself idempotent).</summary>
    private static int _initialized;

    /// <summary>
    /// Idempotently calls <see cref="Gst.Application.Init()"/> and logs the linked GStreamer
    /// version on the first invocation. Subsequent calls are no-ops.
    /// </summary>
    /// <exception cref="System.DllNotFoundException">
    /// Native <c>gstreamer-1.0-0.dll</c> not on PATH — missing install or stale PATH. Host
    /// bootstrap surfaces this as a startup failure (not caught here).
    /// </exception>
    public static void EnsureInitialized(ILogger logger)
    {
        if (Interlocked.CompareExchange(ref _initialized, 1, 0) != 0)
        {
            return;
        }

        // Detect portable bundle BEFORE Init so the first native call resolves against the
        // bundled runtime — editing PATH after Init is a no-op for resolved imports.
        var portableMode = TryConfigurePortableRuntime(logger);

        // Receiver-side GST_DEBUG defaults (rtspsrc/depay/parser categories); not shared with
        // Source — categories diverge and cross-module deps are disallowed (§Library-first).
        ConfigureGstDebugCapture(logger);

        var args = Array.Empty<string>();
        Gst.Application.Init(ref args);

        logger.Log(
            LogLevel.Information,
            new EventId(7110, nameof(EnsureInitialized)),
            new[]
            {
                new System.Collections.Generic.KeyValuePair<string, object?>("gstreamerVersion", Gst.Version.Description),
                new System.Collections.Generic.KeyValuePair<string, object?>("runtimeMode", portableMode ? "portable" : "operator-provisioned"),
            },
            exception: null,
            (s, _) => $"GStreamer initialized (Receiver) · {s[0].Value} · mode={s[1].Value}");
    }

    /// <summary>
    /// Detects a sibling <c>runtime/</c> folder next to <see cref="AppContext.BaseDirectory"/>.
    /// When found, programmatically configures the three environment variables GStreamer reads
    /// during <see cref="Gst.Application.Init()"/>. Returns <c>true</c> if portable mode was
    /// activated, <c>false</c> otherwise (operator-provisioned fallback).
    /// </summary>
    /// <remarks>
    /// File-existence probe rather than a PInvoke probe: a PInvoke would already have
    /// resolved gstreamer-1.0-0.dll against system PATH, defeating the prepend we do next.
    /// </remarks>
    private static bool TryConfigurePortableRuntime(ILogger logger)
    {
        var runtimeRoot = Path.Combine(AppContext.BaseDirectory, "runtime");
        var runtimeBin = Path.Combine(runtimeRoot, "bin");
        // gstreamer-1.0-0.dll is the stable core library name across every 1.x build.
        if (!File.Exists(Path.Combine(runtimeBin, "gstreamer-1.0-0.dll")))
        {
            return false;
        }

        var pluginPath = Path.Combine(runtimeRoot, "lib", "gstreamer-1.0");
        // Prepend, not replace — still need hostfxr + OS libraries on PATH; bundled bin first
        // means GStreamer wins the lookup race on name collisions.
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        Environment.SetEnvironmentVariable("PATH", $"{runtimeBin};{path}");

        Environment.SetEnvironmentVariable("GST_PLUGIN_PATH_1_0", pluginPath);
        // Empty (not unset): unset re-enables built-in scan paths baked in at bundle-compile
        // time; empty pins to bundled-only.
        Environment.SetEnvironmentVariable("GST_PLUGIN_SYSTEM_PATH_1_0", string.Empty);

        logger.Log(
            LogLevel.Information,
            new EventId(7111, nameof(TryConfigurePortableRuntime)),
            new[]
            {
                new System.Collections.Generic.KeyValuePair<string, object?>("runtimeRoot", runtimeRoot),
            },
            exception: null,
            (s, _) => $"Portable GStreamer runtime detected (Receiver) at {s[0].Value}");
        return true;
    }

    /// <summary>
    /// Configure <c>GST_DEBUG</c> / <c>GST_DEBUG_FILE</c> for Receiver-relevant categories.
    /// Operator-supplied values win (we only set defaults when unset). Output file lives at
    /// <c>data/logs/gst-debug-receiver-*.log</c>.
    /// </summary>
    private static void ConfigureGstDebugCapture(ILogger logger)
    {
        var existingDebug = Environment.GetEnvironmentVariable("GST_DEBUG");
        var existingFile = Environment.GetEnvironmentVariable("GST_DEBUG_FILE");

        if (string.IsNullOrEmpty(existingDebug))
        {
            // Defaults only (operator-overridable). High-rate per-packet categories stay at
            // default:3 (WARNING) to keep volume sane — level-5 produced ~6 GB/2 h. Level 4 (INFO)
            // on a narrow surface: rtspsrc/jitterbuffer, parsers, mux state/per-fragment events
            // (not per-buffer), appsink. For fragment-timing anomalies bump cmafmux:5; avoid *:2
            // (hides cmafmux MOOF-rejection details).
            Environment.SetEnvironmentVariable(
                "GST_DEBUG",
                "rtspsrc:4,rtpjitterbuffer:4," +
                "h264parse:4,av1parse:4,opusparse:4,aacparse:4," +
                "fmp4mux:4,cmafmux:4,matroskamux:4," +
                "appsink:4,queue:3,queue_dataflow:3," +
                "GST_PIPELINE:3,GST_STATES:3,default:3");
        }

        if (string.IsNullOrEmpty(existingFile))
        {
            try
            {
                var logsDir = Path.Combine(AppContext.BaseDirectory, "data", "logs");
                Directory.CreateDirectory(logsDir);
                var stamp = DateTime.UtcNow.ToString("yyyy-MM-dd-HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture);
                var path = Path.Combine(logsDir, $"gst-debug-receiver-{stamp}.log");
                Environment.SetEnvironmentVariable("GST_DEBUG_FILE", path);
                logger.Log(
                    LogLevel.Information,
                    new EventId(7112, nameof(ConfigureGstDebugCapture)),
                    new[] { new System.Collections.Generic.KeyValuePair<string, object?>("path", path) },
                    exception: null,
                    (s, _) => $"GStreamer debug log (Receiver) → {s[0].Value}");
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not configure GST_DEBUG_FILE for Receiver; native logs will not be captured.");
            }
        }
    }
}
