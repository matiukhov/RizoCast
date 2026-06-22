using System.Text.Json;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Source;
using RizoCast.Hosting.Tls;
using RizoCast.MediaCore.Source;
using RizoCast.Source;
using RizoCast.Source.Api;
using RizoCast.Source.Capture;

namespace RizoCast.Source.Host;

/// <summary>
/// Thin entry point for the Source process. Per CLAUDE.md §Library-first, hosts contain
/// only: arg parsing, <see cref="WebApplication"/> bootstrap, Windows Service hookup,
/// and a single call into the domain library to wire DI + endpoints. Everything else
/// lives in <see cref="RizoCast.Source"/>.
/// </summary>
internal static class Program
{
    /// <summary>Default config path. Relative on purpose so a portable bundle "just works" when launched from its install directory.</summary>
    private const string DefaultConfigPath = "./data/source.config.json";

    /// <summary>Default data directory. Relative for portability; resolved to absolute inside <see cref="RizoCast.Source.SourceServicesExtensions.AddRizoCastSource"/>.</summary>
    private const string DefaultDataDir = "./data/";

    public static int Main(string[] args)
    {
        // Anchor the process working directory to the executable's folder BEFORE anything
        // resolves a relative path. The portable bundle's defaults are relative (./data/…,
        // ContentRoot=wwwroot) on purpose so a double-clicked bundle "just works" — but a
        // double-click sets CWD to the bundle folder, whereas the Windows SCM starts a
        // service with CWD = C:\Windows\System32. Without this, a service-hosted Source would
        // resolve ./data/source.config.json under System32 (first-run a stray config there,
        // hit ACL failures on logs) instead of the install dir. AppContext.BaseDirectory is
        // the EXE's directory in both hosting modes, so this is a no-op for double-click /
        // run.bat and the fix for `sc.exe`-installed service + Task Scheduler launches.
        // Applies to every mode (probe child / --check-runtime inherit it harmlessly).
        Environment.CurrentDirectory = AppContext.BaseDirectory;

        // Diagnostic short-circuit: `--check-runtime` initialises the GStreamer runtime
        // (same code path as a real start) and exits 0/non-zero. Used by the publish
        // smoke-test to catch missing native DLLs referenced from managed binding type
        // initializers (gst-inspect can't see that class of bug), and as an operator
        // "does the bundled GStreamer load?" probe. Handled BEFORE WebApplication.CreateBuilder
        // so a probe-only run doesn't bind the admin port.
        if (args.Length > 0 && string.Equals(args[0], "--check-runtime", StringComparison.Ordinal))
        {
            return RunCheckRuntime();
        }

        // Subprocess codec-probe mode (ADR-0048): `--probe-codecs --element <X> ...` re-enters
        // this binary as a short-lived child that probes elements out-of-process, one JSON line
        // per result to stdout. Crash-prone nv*/qsv*/mf* encoders probe here so a native
        // c0000005 dies with the sacrificial child, not the live host. Short-circuits BEFORE
        // WebApplication.CreateBuilder — the child never binds the admin port, needs only GStreamer.
        if (Array.IndexOf(args, "--probe-codecs") >= 0)
        {
            return CodecProbeChild.Run(ParseProbeElements(args));
        }

        var (configPath, dataDir, hostArgs) = ParseArgs(args);

        // Per-machine data namespace (ADR-0066). Nest BOTH data dir and config file under
        // data/<MachineGuid>/ so config + hardware-map.json + logs are scoped to the producing
        // machine. Copying the bundle elsewhere → different path → nothing found → host first-runs
        // (re-detect + fresh config) instead of trusting a foreign hardware map whose encoder
        // element strings wouldn't match this machine's GPUs (see MachineIdentity). Applied to
        // whatever --config/--data-dir resolved to, so isolation holds for every layout.
        //
        // Opt-out RIZOCAST_DISABLE_DATA_NAMESPACE=1 keeps verbatim paths — set by the
        // integration-test fixture (hands the host an exact pre-written --config) and an operator
        // escape hatch.
        if (!IsDataNamespaceDisabled())
        {
            var machineId = MachineIdentity.DataNamespace();
            dataDir = Path.Combine(dataDir, machineId);
            configPath = Path.Combine(
                Path.GetDirectoryName(configPath) is { Length: > 0 } configDir ? configDir : ".",
                machineId,
                Path.GetFileName(configPath));
        }

        // Pin the native GStreamer debug log into the RESOLVED data dir's logs/ (GstRuntime reads
        // RIZOCAST_GST_LOG_DIR). Without this the gst-debug-*.log writer falls back to the
        // UN-namespaced BaseDirectory/data/logs while every other log follows the resolved dir.
        // Set BEFORE the host builds (bootstrap EnsureInitialized must see it) and BEFORE any
        // codec-probe child spawns (children inherit this env → their gst-debug lands here too).
        // Absolute path: a child may run with a different CWD and inherits the var verbatim.
        Environment.SetEnvironmentVariable("RIZOCAST_GST_LOG_DIR", Path.GetFullPath(Path.Combine(dataDir, "logs")));

        var builder = WebApplication.CreateBuilder(hostArgs);

        // AddWindowsService is context-aware: no-op outside the Windows SCM, active under a
        // Service. Same binary both ways (CLAUDE.md §Stack).
        builder.Services.AddWindowsService(options =>
        {
            options.ServiceName = "RizoCast.Source";
        });

        // Surface parsed paths through IConfiguration so the domain layer reads them without
        // an extra ctor param. Keys namespaced "RizoCast:Source:*" to avoid colliding with
        // ASP.NET Core / Logging defaults.
        builder.Configuration[SourceServicesExtensions.ConfigPathKey] = configPath;
        builder.Configuration[SourceServicesExtensions.DataDirKey] = dataDir;

        builder.AddRizoCastSource();
        // AddSourceMediaCore MUST follow AddRizoCastSource: SourceBootstrapHostedService
        // (registered inside AddRizoCastSource) runs EnsureInitialized in its StartAsync, and
        // StartAsync executes in registration order. NOTE: the Generic Host constructs ALL
        // IHostedService instances up-front (before any StartAsync), so a media singleton must
        // NOT touch a GStreamer element in its CONSTRUCTOR — that would P/Invoke the native DLL
        // before EnsureInitialized configures PATH, throwing DllNotFoundException when launched
        // without run.bat seeding PATH (e.g. as a Windows Service). Native touches are deferred
        // to producer-open time, which is strictly after StartAsync (see CapturePipelineHost._sharedClock).
        builder.Services.AddSourceMediaCore();

        // Bind Kestrel to the operator-configured admin address (ADR-0027, extended from
        // RTSP-only to the HTTP/WS listener). Kestrel reads its binding ONCE at host build, so
        // pre-load the listener slice from source.config.json here — before the config store comes
        // up inside AddRizoCastSource. Bare URL overrides appsettings.json's Kestrel section
        // (must stay explicit so the SourceAdminClient vite proxy + bookmarks keep working).
        //
        // `bindAddress: "0.0.0.0"` exposes admin/API on every NIC; operator owns the
        // security trade-off (ADR-0027 §"Security posture unchanged"). Hot-reload NOT supported:
        // changing bindAddress via PUT /api/config needs a restart (endpoint set finalised at
        // WebApplication.Build, not re-read on IConfiguration change).
        var (kestrelHost, kestrelPort) = ReadListenerBinding(configPath);
        // TLS slice read (ADR-0037): null ⇒ `tls` absent/null ⇒ HTTP; a present-but-malformed
        // `tls` throws (fail-fast, unlike ReadListenerBinding's tolerant fallback — a broken TLS
        // config must NOT silently degrade to plaintext).
        var tls = ReadTlsConfig(configPath);
        if (tls is null)
        {
            // No TLS configured → HTTP listener.
            builder.WebHost.UseUrls($"http://{kestrelHost}:{kestrelPort.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        }
        else
        {
            // Single HTTPS-only listener per ADR-0037 — no HTTP fallback, no dual-listen. UseUrls
            // keeps the host/port string-parse (hostname OR IP); cert via ConfigureHttpsDefaults
            // avoids IPAddress.Parse (which would reject a hostname bindAddress). LoadCertificate
            // throws loudly (tls_cert_load_failed) on any cert problem before endpoints finalise.
            var cert = KestrelTlsConfigurator.LoadCertificate(tls, AppContext.BaseDirectory);
            builder.WebHost.UseUrls($"https://{kestrelHost}:{kestrelPort.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            builder.WebHost.ConfigureKestrel(o => o.ConfigureHttpsDefaults(h => h.ServerCertificate = cert));
        }

        var app = builder.Build();

        // UseWebSockets() before MapSourceApi(): the runtime-status WS endpoint needs the
        // WebSockets middleware already in the pipeline.
        app.UseWebSockets();

        // SourceAdminClient is a Vite-built static SPA under wwwroot/admin. UseStaticFiles
        // serves the hashed bundles; MapFallbackToFile routes non-file /admin/* URLs to
        // index.html (react-router). Bare "/" and "/admin" both land on the SPA shell.
        //
        // Cache-Control: hashed assets (index-<hash>.js/.css) are immutable → cache forever.
        // index.html must NOT be cached, else the browser keeps the old HTML after a rebuild
        // and never picks up the new hashed bundle.
        app.UseStaticFiles(new Microsoft.AspNetCore.Builder.StaticFileOptions
        {
            OnPrepareResponse = ctx =>
            {
                var path = ctx.File.Name;
                if (path.EndsWith(".html", System.StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Context.Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
                    ctx.Context.Response.Headers["Pragma"] = "no-cache";
                    ctx.Context.Response.Headers["Expires"] = "0";
                }
                else if (path.Contains('-') && (path.EndsWith(".js", System.StringComparison.OrdinalIgnoreCase) || path.EndsWith(".css", System.StringComparison.OrdinalIgnoreCase)))
                {
                    // Vite content-hashed filenames change when content changes, so an
                    // immutable cache is safe and saves the round-trip on every load.
                    ctx.Context.Response.Headers["Cache-Control"] = "public, max-age=31536000, immutable";
                }
            },
        });
        app.MapGet("/", () => Results.Redirect("/admin/"));
        app.MapFallbackToFile("/admin", "admin/index.html");
        app.MapFallbackToFile("/admin/{*path:nonfile}", "admin/index.html");

        app.MapSourceApi();
        try
        {
            app.Run();
        }
        finally
        {
            // Explicit gst_deinit at process exit so GST_TRACERS=leaks fires its final
            // report (no-op without the tracer); .NET teardown never calls gst_deinit.
            // Idempotent counterpart to GstRuntime.EnsureInitialized.
            GstRuntime.Deinit();
        }
        return 0;
    }

    /// <summary>
    /// Initialises the GStreamer runtime and exits (publish smoke-test + operator
    /// diagnostic — see the `--check-runtime` branch in <see cref="Main"/>).
    /// </summary>
    /// <returns><c>0</c> on success; <c>1</c> on any init exception (caller inspects stderr —
    /// the same trace an operator sees starting the host on a broken bundle).</returns>
    private static int RunCheckRuntime()
    {
        // --check-runtime runs outside the HostBuilder, so no DI ILoggerFactory exists;
        // LoggerFactory.Create is the documented escape hatch for pre-host logging.
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddSimpleConsole());
        var logger = loggerFactory.CreateLogger("RizoCast.Source.Host.CheckRuntime");
        try
        {
            GstRuntime.EnsureInitialized(logger);
            Console.WriteLine("check-runtime: OK");
            return 0;
        }
        catch (Exception ex)
        {
            // Print inner exceptions too: the inner DllNotFoundException is the actionable
            // signal for whitelist gaps.
            Console.Error.WriteLine($"check-runtime: FAILED · {ex.GetType().Name}: {ex.Message}");
            for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException)
            {
                Console.Error.WriteLine($"  ← {inner.GetType().Name}: {inner.Message}");
            }
            return 1;
        }
    }

    /// <summary>
    /// Collect every <c>--element &lt;name&gt;</c> value for the <c>--probe-codecs</c> child mode
    /// (ADR-0048). Tolerant of a trailing valueless <c>--element</c> and unrelated args — probe
    /// what we got rather than crash the sacrificial child on a malformed invocation.
    /// </summary>
    private static IReadOnlyList<string> ParseProbeElements(string[] args)
    {
        var elements = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (!string.Equals(args[i], "--element", StringComparison.Ordinal))
            {
                continue;
            }
            // Guard against a dangling --element at the end (no value follows) and against a
            // value that is itself another flag (treat as missing value, skip).
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                elements.Add(args[i + 1]);
                i++; // consume the value
            }
        }
        return elements;
    }

    /// <summary>
    /// <c>true</c> when <c>RIZOCAST_DISABLE_DATA_NAMESPACE</c> is set to a truthy value
    /// (<c>1</c>/<c>true</c>, case-insensitive). Disables the per-machine <c>data/&lt;MachineGuid&gt;/</c>
    /// nesting so the host uses the verbatim <c>--config</c>/<c>--data-dir</c> paths — used by the
    /// integration-test fixture and as an operator escape hatch (see the call site in
    /// <see cref="Main"/> and <see cref="MachineIdentity"/>).
    /// </summary>
    private static bool IsDataNamespaceDisabled()
    {
        var flag = Environment.GetEnvironmentVariable("RIZOCAST_DISABLE_DATA_NAMESPACE");
        return string.Equals(flag, "1", StringComparison.Ordinal)
            || string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Hand-rolled parser (avoids pre-release System.CommandLine). Handles
    /// <c>--config &lt;path&gt;</c> + <c>--data-dir &lt;path&gt;</c>; everything else passes
    /// through to <see cref="WebApplication.CreateBuilder(string[])"/> so ASP.NET Core's own
    /// flags still work.
    /// </summary>
    private static (string ConfigPath, string DataDir, string[] HostArgs) ParseArgs(string[] args)
    {
        var configPath = DefaultConfigPath;
        var dataDir = DefaultDataDir;
        var passthrough = new List<string>(args.Length);

        for (var i = 0; i < args.Length; i++)
        {
            var current = args[i];
            if (string.Equals(current, "--config", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                // Missing-value case (last token is "--config") falls through to passthrough
                // so ASP.NET Core can complain.
                configPath = args[++i];
            }
            else if (string.Equals(current, "--data-dir", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                dataDir = args[++i];
            }
            else
            {
                passthrough.Add(current);
            }
        }

        return (configPath, dataDir, passthrough.ToArray());
    }

    /// <summary>
    /// Pre-host read of <c>listener.{bindAddress,port}</c> from <c>source.config.json</c> to seed
    /// <see cref="Microsoft.AspNetCore.Hosting.IWebHostBuilder.UseUrls"/> before Kestrel finalises.
    /// The DI config store doesn't exist yet, so this parses the slice directly with STJ. Never
    /// throws — every fallback lands on <c>"127.0.0.1":5444</c> so the operator can still hit
    /// /admin; the config store loads the real config moments later and emits its own diagnostics.
    /// <list type="bullet">
    ///   <item><description>File missing → first-run defaults.</description></item>
    ///   <item><description>Deserialize fails / unexpected structure → working bind so the broken
    ///   config is visible in the UI.</description></item>
    ///   <item><description><c>bindAddress</c> empty/whitespace → loopback (matches the RTSP-side
    ///   fallback, ADR-0027 §"Decision").</description></item>
    ///   <item><description><c>port</c> missing or out of range → 5444.</description></item>
    /// </list>
    /// </summary>
    private static (string Host, int Port) ReadListenerBinding(string configPath)
    {
        const string DefaultHost = "127.0.0.1";
        const int DefaultPort = 5444;

        try
        {
            if (!System.IO.File.Exists(configPath))
            {
                return (DefaultHost, DefaultPort);
            }

            using var stream = System.IO.File.OpenRead(configPath);
            using var doc = System.Text.Json.JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("listener", out var listener)
                || listener.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return (DefaultHost, DefaultPort);
            }

            // bindAddress: tolerate string/null/missing. Whitespace = missing, so a typoed
            // empty string doesn't drop the bind to ":5444" (Kestrel wildcard — unintended).
            var host = DefaultHost;
            if (listener.TryGetProperty("bindAddress", out var bindEl)
                && bindEl.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var raw = bindEl.GetString();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    host = raw;
                }
            }

            // port: tolerate number/missing. Out-of-range falls back to default rather than
            // letting Kestrel throw at bind time; the config store surfaces the real error later.
            var port = DefaultPort;
            if (listener.TryGetProperty("port", out var portEl)
                && portEl.ValueKind == System.Text.Json.JsonValueKind.Number
                && portEl.TryGetInt32(out var portValue)
                && portValue is > 0 and <= 65535)
            {
                port = portValue;
            }

            return (host, port);
        }
        catch
        {
            // Any IO/JSON exception falls back silently; the config store surfaces the real
            // exception via structured logging once the host comes up.
            return (DefaultHost, DefaultPort);
        }
    }

    /// <summary>
    /// Pre-host (pre-DI) read of the <c>tls</c> slice from <c>source.config.json</c>, deciding
    /// between an HTTP and HTTPS-only Kestrel listener at host build
    /// (<see href="../../../docs/adr/0037-tls-for-http-ws-rtsp-surfaces.md">ADR-0037</see>). Unlike
    /// <see cref="ReadListenerBinding"/>, the error policy is <b>fail-fast, never swallow</b>: a
    /// present-but-broken TLS config aborts boot — silent plaintext fallback would be a security
    /// downgrade (ADR-0037 §Fail-fast + CLAUDE.md §Fail fast).
    /// </summary>
    /// <returns>
    /// <c>null</c> when the config file is missing (first-run = HTTP) or the root has no <c>tls</c>
    /// property / <c>tls</c> is JSON <c>null</c> (today's plaintext behaviour). A populated
    /// <see cref="TlsConfig"/> when <c>tls</c> is a JSON object — deserialized via the source-gen
    /// context so System.Text.Json enforces the <c>required</c> members + maps the enum tokens.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <c>tls</c> is present but not an object/null, or when it fails to deserialize
    /// (missing <c>certKind</c>/<c>certificatePath</c>, bad enum token, malformed JSON). Propagated
    /// to abort boot — the caller must NOT catch it.
    /// </exception>
    private static TlsConfig? ReadTlsConfig(string configPath)
    {
        // Missing file = first run = plaintext HTTP. The one tolerant path: no `tls` config to
        // honour, so it is not a "present-but-broken" downgrade.
        if (!System.IO.File.Exists(configPath))
        {
            return null;
        }

        System.Text.Json.JsonDocument doc;
        try
        {
            using var stream = System.IO.File.OpenRead(configPath);
            doc = System.Text.Json.JsonDocument.Parse(stream);
        }
        catch (Exception ex)
        {
            // A wholly-unparseable config is an operator error — surface it loudly rather than
            // booting plaintext on a file we couldn't read (ADR-0037 §Fail-fast).
            throw new InvalidOperationException(
                $"tls_cert_load_failed: could not parse '{configPath}' — {ex.Message}", ex);
        }

        using (doc)
        {
            // No `tls` property OR explicit JSON null ⇒ plaintext HTTP.
            if (!doc.RootElement.TryGetProperty("tls", out var tlsEl)
                || tlsEl.ValueKind == System.Text.Json.JsonValueKind.Null)
            {
                return null;
            }

            // A present `tls` that is not an object is malformed — fail-fast (ADR-0037 §Fail-fast).
            if (tlsEl.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                throw new InvalidOperationException(
                    $"tls_cert_load_failed: 'tls' must be an object or null, but was {tlsEl.ValueKind}.");
            }

            try
            {
                // Source-gen deserialize: STJ enforces the `required` certKind/certificatePath and
                // maps the [JsonStringEnumMemberName] pfx/pem tokens — no hand-rolled enum mapping.
                return tlsEl.Deserialize(RizoCast.Contracts.Json.RizoCastJsonContext.Default.TlsConfig)!;
            }
            catch (System.Text.Json.JsonException ex)
            {
                // Rethrow as the canonical code; never return null (would silently fall back to
                // plaintext on a broken-but-present tls block).
                throw new InvalidOperationException(
                    $"tls_cert_load_failed: malformed tls config — {ex.Message}", ex);
            }
        }
    }
}
