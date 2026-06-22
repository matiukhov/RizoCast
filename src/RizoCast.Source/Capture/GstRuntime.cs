using System;
using System.IO;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace RizoCast.Source.Capture;

/// <summary>
/// Process-wide gateway calling <see cref="Gst.Application.Init()"/> exactly once (skipping
/// init segfaults every <see cref="Gst.ElementFactory"/> / <see cref="Gst.DeviceMonitor"/>
/// call). Centralizing the gate lets hosted services and probe helpers call
/// <see cref="EnsureInitialized"/> without coordinating. Two acquisition modes:
/// <list type="number">
///   <item><description>
///     <b>Portable</b> — sibling <c>runtime/</c> ships a curated GStreamer 1.29+ MSVC x64 build
///     (<see href="../../../docs/adr/0013-portable-distribution-windows-x64.md">ADR-0013</see>).
///     Prepends <c>runtime/bin</c> to <c>PATH</c>, points <c>GST_PLUGIN_PATH_1_0</c> at the
///     bundled plugins, and blanks <c>GST_PLUGIN_SYSTEM_PATH_1_0</c> so a system install can't
///     shadow them.
///   </description></item>
///   <item><description>
///     <b>Operator-provisioned</b> — fallback (current dev workflow,
///     <see href="../../../docs/adr/0012-gstreamer-sharp-acquisition-via-nuget.md">ADR-0012</see>):
///     GStreamer 1.29+ must be on <c>PATH</c>, environment left alone. We do <em>not</em> call
///     <c>GstSharpBundle.GStreamerBundle.Initialize()</c> — it points the DLL search at a
///     non-existent NuGet bundle dir (we ship bindings only).
///   </description></item>
/// </list>
/// </summary>
public static class GstRuntime
{
    // Interlocked-guarded once flag (not a semaphore): Application.Init is a cheap idempotent
    // native call; we only need to stop two initializers racing to log the version banner.
    private static int _initialized;

    /// <summary>
    /// Idempotently calls <see cref="Gst.Application.Init()"/> and logs the linked GStreamer
    /// version on the first invocation. Subsequent calls are no-ops.
    /// </summary>
    /// <exception cref="System.DllNotFoundException">
    /// Thrown when the native <c>gstreamer-1.0</c> DLL cannot be located on PATH. Signals
    /// either a missing system install (operator action: install GStreamer 1.29+) or a
    /// stale PATH in the current shell. The host bootstrap surfaces this as a startup
    /// failure rather than catching it — fail-fast per CLAUDE.md §Fail fast.
    /// </exception>
    public static void EnsureInitialized(ILogger logger)
    {
        if (Interlocked.CompareExchange(ref _initialized, 1, 0) != 0)
        {
            return;
        }

        // Detect the portable bundle BEFORE Gst.Application.Init: the first native call
        // dynamically links gstreamer-1.0-0.dll, so the bundled runtime must be on PATH by
        // then — editing PATH after Init is a no-op for already-resolved imports.
        var portableMode = TryConfigurePortableRuntime(logger);

        // FONTCONFIG_PATH is required for pango's text-rendering path (clock/text/timeoverlay).
        // The MSI installer sets it system-wide, but dev builds and some operator shells lack
        // it — without it pango silently renders empty frames. Set conservatively (helper).
        ConfigureFontConfigPath(logger);

        // Route GStreamer's native debug stream to a per-run file so failures inside
        // gst-rtsp-server's consumer pipeline (unreachable via managed ILogger) are greppable.
        // Operator GST_DEBUG/GST_DEBUG_FILE win.
        ConfigureGstDebugCapture(logger);

        // Empty arg array so Application.Init doesn't intercept operator --config / --data-dir.
        var args = Array.Empty<string>();
        Gst.Application.Init(ref args);

        // Log the native build version on boot: plugin availability is a function of it, so
        // "which GStreamer is on PATH" must be answerable from the log alone.
        logger.Log(
            LogLevel.Information,
            new EventId(110, nameof(EnsureInitialized)),
            new[]
            {
                new System.Collections.Generic.KeyValuePair<string, object?>("gstreamerVersion", Gst.Version.Description),
                new System.Collections.Generic.KeyValuePair<string, object?>("runtimeMode", portableMode ? "portable" : "operator-provisioned"),
            },
            exception: null,
            (s, _) => $"GStreamer initialized · {s[0].Value} · mode={s[1].Value}");
    }

    /// <summary>
    /// Calls <see cref="Gst.Application.Deinit()"/> at process exit so any
    /// <c>GST_TRACERS</c>-installed tracer (notably <c>leaks</c>) fires its final report
    /// before native heap teardown. Idempotent: subsequent calls are no-ops. Safe to call
    /// from a <c>finally</c> block — wraps exceptions to swallow anything the native side
    /// raises during shutdown (process is exiting; the error has no recipient).
    /// </summary>
    public static void Deinit()
    {
        // Deinit only after a prior Init: gst_deinit without init is UB (crashes on some
        // builds). The flag also makes repeated calls no-ops.
        if (Interlocked.CompareExchange(ref _initialized, 0, 1) != 1)
        {
            return;
        }

        try
        {
            // Direct P/Invoke: the managed binding (gstreamer-sharp 1.29 fork) doesn't expose
            // Application.Deinit. `void gst_deinit (void)`, idempotent native-side.
            NativeMethods.gst_deinit();
        }
        catch
        {
            // Swallow: process is exiting, nobody can act on this failure.
        }
    }

    /// <summary>
    /// Direct P/Invoke surface for the small subset of GStreamer C entry points the
    /// managed bindings don't cover. Keep this private and tightly scoped — adding
    /// entries here is a hint that the binding fork needs a corresponding generated
    /// wrapper.
    /// </summary>
    private static class NativeMethods
    {
        // gst/gst.h: `void gst_deinit (void)`. Fires GST_TRACERS final reports at shutdown.
        [System.Runtime.InteropServices.DllImport("gstreamer-1.0-0.dll", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
        public static extern void gst_deinit();
    }

    /// <summary>
    /// Configure <c>GST_DEBUG</c> / <c>GST_DEBUG_FILE</c> before <see cref="Gst.Application.Init"/>
    /// runs so the native logging subsystem picks them up. Operator-supplied values win —
    /// we only set defaults when both vars are unset. Defaults target the categories that
    /// surface RTSP server / consumer-pipeline failures (parse errors, prepare failures,
    /// state-change failures, payloader negotiation issues) at WARNING level (3), which is
    /// quiet enough for a long-running process but loud enough to catch the failures we
    /// chase inside <c>gst_rtsp_media_factory</c>'s media. Output file lives next to the
    /// per-process JSON log under <c>data/logs/gst-debug-*.log</c>. Operators dial verbosity
    /// up via <c>run.bat</c> (our defaults apply only when the env vars are absent).
    /// </summary>
    private static void ConfigureGstDebugCapture(ILogger logger)
    {
        // Operator-supplied GST_DEBUG / GST_DEBUG_FILE win.
        var existingDebug = Environment.GetEnvironmentVariable("GST_DEBUG");
        var existingFile = Environment.GetEnvironmentVariable("GST_DEBUG_FILE");

        if (string.IsNullOrEmpty(existingDebug))
        {
            // Narrow INFO/WARNING surface: RTSP-server lifecycle (DESCRIBE/SETUP/PLAY, media
            // prepare), the inter-element fan-out boundary (ADR-0015), preview transform/encode
            // stages, and state-change failures. Two load-bearing capture-failure categories:
            //   wasapi2:5 — a mic that won't open aborts device wiring before the encoder and
            //     times out the RTSP preroll → "VLC no media"; the managed log names the GUID,
            //     this adds the native WASAPI HRESULT cause. Open/close-only, not a firehose.
            //   nvenc/nvencoder/cuda/... — nvh264enc NVENC session-open failure (cold-dGPU
            //     CUDA_ERROR_NO_DEVICE) is invisible at the terse default; bake in enough level
            //     to capture it without an operator override. Silent unless an nv* element runs.
            // Avoided: CAPS / ELEMENT_PADS / GST_REFCOUNTING / per-buffer GST_BUFFER/GST_MEMORY —
            // each is 100s of lines/buffer (hundreds of MB/session). Opt in via run.bat override.
            Environment.SetEnvironmentVariable(
                "GST_DEBUG",
                "rtspserver:4,rtspmedia:4,rtspclient:4," +
                "intervideosrc:3,intervideosink:3,interaudiosrc:3,interaudiosink:3," +
                "videorate:3,videoscale:3,videoconvert:3,jpegenc:3,appsink:3," +
                "wasapi2:5," +
                "nvenc:5,nvencoder:6,cuda:4,cudacontext:5,nvcodec:4," +
                "GST_PIPELINE:3,GST_STATES:3,default:3");
        }

        if (string.IsNullOrEmpty(existingFile))
        {
            // Path mirrors the JSON-log convention: <logs>/gst-debug-<utcboot>.log. logs dir
            // comes from RIZOCAST_GST_LOG_DIR — the RESOLVED per-machine-namespaced
            // data/<MachineGuid>/logs (ADR-0066); without it (codec-probe child / bare invocation)
            // fall back to BaseDirectory/data/logs. Each process stamps its own filename so parent
            // + probe child don't collide, and gst-debug-*.log stays out of the un-namespaced dir.
            try
            {
                var hostLogsDir = Environment.GetEnvironmentVariable("RIZOCAST_GST_LOG_DIR");
                var logsDir = string.IsNullOrEmpty(hostLogsDir)
                    ? Path.Combine(AppContext.BaseDirectory, "data", "logs")
                    : hostLogsDir;
                Directory.CreateDirectory(logsDir);
                var stamp = DateTime.UtcNow.ToString("yyyy-MM-dd-HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture);
                var path = Path.Combine(logsDir, $"gst-debug-{stamp}.log");
                Environment.SetEnvironmentVariable("GST_DEBUG_FILE", path);
                logger.Log(
                    LogLevel.Information,
                    new EventId(112, nameof(ConfigureGstDebugCapture)),
                    new[] { new System.Collections.Generic.KeyValuePair<string, object?>("path", path) },
                    exception: null,
                    (s, _) => $"GStreamer debug log → {s[0].Value}");
            }
            catch (Exception ex)
            {
                // Non-fatal — host runs without the diagnostic file. Log so the operator
                // knows why their gst-debug-*.log is missing.
                logger.LogWarning(ex, "Could not configure GST_DEBUG_FILE; GStreamer native logs will not be captured.");
            }
        }
    }

    /// <summary>
    /// Detects a sibling <c>runtime/</c> folder next to <see cref="AppContext.BaseDirectory"/>
    /// produced by <c>build/publish-source.ps1</c> (see ADR-0013). When found, programmatically
    /// configures the three environment variables that GStreamer reads during
    /// <see cref="Gst.Application.Init()"/> so the bundled runtime is used in preference to
    /// any system install. Returns <c>true</c> if portable mode was activated, <c>false</c>
    /// otherwise (operator-provisioned fallback per ADR-0012).
    /// </summary>
    /// <remarks>
    /// Probe is by file existence (<c>runtime/bin/gstreamer-1.0-0.dll</c>) rather than a
    /// PInvoke to <c>Gst.Application.Init</c>: a PInvoke probe would already have resolved
    /// imports against system PATH, defeating the prepend we are about to do. File probe is
    /// cheap and side-effect free.
    /// </remarks>
    private static bool TryConfigurePortableRuntime(ILogger logger)
    {
        var runtimeRoot = Path.Combine(AppContext.BaseDirectory, "runtime");
        var runtimeBin = Path.Combine(runtimeRoot, "bin");
        // gstreamer-1.0-0.dll is the only file guaranteed to exist in every valid GStreamer
        // 1.x MSVC build — newer builds add new plugins, but the core library name is stable.
        if (!File.Exists(Path.Combine(runtimeBin, "gstreamer-1.0-0.dll")))
        {
            return false;
        }

        var pluginPath = Path.Combine(runtimeRoot, "lib", "gstreamer-1.0");
        // Prepend (not replace) so hostfxr/system32/OS libs stay reachable while our bin wins
        // name collisions.
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        Environment.SetEnvironmentVariable("PATH", $"{runtimeBin};{path}");

        // Pin both plugin search paths to bundled-only so a system GStreamer can't mix in.
        Environment.SetEnvironmentVariable("GST_PLUGIN_PATH_1_0", pluginPath);
        // Empty string (not unset): unset would re-enable the built-in fallback scan paths
        // baked in at compile time.
        Environment.SetEnvironmentVariable("GST_PLUGIN_SYSTEM_PATH_1_0", string.Empty);

        logger.Log(
            LogLevel.Information,
            new EventId(111, nameof(TryConfigurePortableRuntime)),
            new[]
            {
                new System.Collections.Generic.KeyValuePair<string, object?>("runtimeRoot", runtimeRoot),
            },
            exception: null,
            (s, _) => $"Portable GStreamer runtime detected at {s[0].Value}");
        return true;
    }

    /// <summary>
    /// Set <c>FONTCONFIG_PATH</c> if the operator hasn't already, pointing it at the
    /// active GStreamer install's <c>etc/fonts</c> directory. Required for pango's
    /// text rendering path (clockoverlay / textoverlay / timeoverlay etc.) — without
    /// it fontconfig finds no fonts and pango silently renders empty frames.
    ///
    /// <para>
    /// Probe order, mirroring <see cref="TryConfigurePortableRuntime"/>:
    /// <list type="number">
    /// <item>Sibling <c>runtime/etc/fonts</c> next to the host binary (portable mode).</item>
    /// <item><c>$GSTREAMER_1_0_ROOT_MSVC_X86_64/etc/fonts</c> (operator-provisioned).</item>
    /// </list>
    /// </para>
    /// </summary>
    private static void ConfigureFontConfigPath(ILogger logger)
    {
        // Respect any operator-supplied FONTCONFIG_PATH — assume they know what they
        // wired up. We only fill the gap when it's empty.
        var existing = Environment.GetEnvironmentVariable("FONTCONFIG_PATH");
        if (!string.IsNullOrEmpty(existing))
        {
            return;
        }

        // Portable bundle's etc/fonts is the first candidate. Sibling to runtime/ —
        // publish-source.ps1 must copy etc/fonts/ into the bundle for this to resolve.
        var portableEtc = Path.Combine(AppContext.BaseDirectory, "runtime", "etc", "fonts");
        if (Directory.Exists(portableEtc))
        {
            Environment.SetEnvironmentVariable("FONTCONFIG_PATH", portableEtc);
            logger.Log(LogLevel.Information, new EventId(113, nameof(ConfigureFontConfigPath)),
                exception: null,
                state: portableEtc,
                formatter: (s, _) => $"FONTCONFIG_PATH set to portable bundle: {s}");
            return;
        }

        // Operator-provisioned fallback — the MSI install root carries etc/fonts.
        var gstRoot = Environment.GetEnvironmentVariable("GSTREAMER_1_0_ROOT_MSVC_X86_64");
        if (!string.IsNullOrEmpty(gstRoot))
        {
            var systemEtc = Path.Combine(gstRoot, "etc", "fonts");
            if (Directory.Exists(systemEtc))
            {
                Environment.SetEnvironmentVariable("FONTCONFIG_PATH", systemEtc);
                logger.Log(LogLevel.Information, new EventId(113, nameof(ConfigureFontConfigPath)),
                    exception: null,
                    state: systemEtc,
                    formatter: (s, _) => $"FONTCONFIG_PATH set to operator install: {s}");
                return;
            }
        }

        // Neither path resolved — log a warning so the operator sees the missing fonts
        // explanation when text-overlay elements silently render empty frames.
        logger.Log(LogLevel.Warning, new EventId(113, nameof(ConfigureFontConfigPath)),
            exception: null,
            state: 0,
            formatter: (_, _) => "FONTCONFIG_PATH not set and no etc/fonts directory found. Text-overlay elements (clockoverlay/textoverlay) will render empty frames.");
    }
}
