using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Source;
using RizoCast.Hosting.Tls;
using RizoCast.MediaCore.Receiver;
using RizoCast.Receiver;
using RizoCast.Receiver.Api;

namespace RizoCast.Receiver.Host;

/// <summary>
/// Thin entry point for the Receiver process. Per CLAUDE.md §Library-first, hosts contain
/// only: arg parsing, <see cref="WebApplication"/> bootstrap, Windows Service hookup, and
/// a single call into the domain libraries to wire DI + endpoints. Everything else lives
/// in <see cref="RizoCast.Receiver"/> and <see cref="RizoCast.MediaCore.Receiver"/>.
/// </summary>
internal static class Program
{
    /// <summary>Default config path. Relative on purpose so a portable bundle "just works" when launched from its install directory.</summary>
    private const string DefaultConfigPath = "./data/receiver.config.json";

    /// <summary>Default data directory. Mirrors <see cref="DefaultConfigPath"/>'s portability rationale; resolved to an absolute path inside <see cref="ReceiverServicesExtensions.AddRizoCastReceiver"/>.</summary>
    private const string DefaultDataDir = "./data/";

    public static int Main(string[] args)
    {
        // Diagnostic short-circuit mirroring Source.Host's `--check-runtime`: publish
        // smoke-test catches DLL gaps gst-inspect can't see, and operators can probe
        // "does the bundled runtime load?" without standing up Kestrel. Must run BEFORE
        // WebApplication.CreateBuilder so the admin port isn't bound for a probe-only run.
        if (args.Length > 0 && string.Equals(args[0], "--check-runtime", StringComparison.Ordinal))
        {
            return RunCheckRuntime();
        }

        var (configPath, dataDir, hostArgs) = ParseArgs(args);

        // Pre-create wwwroot/ + branch subdirs BEFORE WebApplication.CreateBuilder resolves
        // IWebHostEnvironment.WebRootPath. Doing it later is too late: StaticFileMiddleware
        // checks the path at app.UseStaticFiles() registration and emits "WebRootPath was not
        // found". BaseDirectory is the host bin / publish-receiver root (default ContentRoot).
        var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        Directory.CreateDirectory(wwwroot);
        Directory.CreateDirectory(Path.Combine(wwwroot, "recordings"));
        Directory.CreateDirectory(Path.Combine(wwwroot, "dash"));

        var builder = WebApplication.CreateBuilder(hostArgs);

        // AddWindowsService is context-aware: no-op outside the Windows SCM, active under a
        // Service. Same binary both ways (CLAUDE.md §Stack). Service name distinct from
        // Source's so an operator can install both side by side.
        builder.Services.AddWindowsService(options =>
        {
            options.ServiceName = "RizoCast.Receiver";
        });

        // Surface parsed paths through IConfiguration so the domain layer reads them without
        // an extra ctor param. Keys namespaced "RizoCast:Receiver:*" to avoid collision with
        // Source-side keys if both libraries are ever linked into one tool.
        builder.Configuration[ReceiverServicesExtensions.ConfigPathKey] = configPath;
        builder.Configuration[ReceiverServicesExtensions.DataDirKey] = dataDir;

        builder.AddRizoCastReceiver();
        // Registers RTSP ingest + branch manager + GStreamer init. Ordered after
        // AddRizoCastReceiver (mirrors Source) so the GStreamer-init bootstrap runs first.
        builder.Services.AddReceiverMediaCore();

        // Pin Kestrel to loopback :5080; public bind intentionally disallowed (mirrors
        // Source's invariant). Hardcoded URL overrides appsettings.json's Kestrel section.
        //
        // TLS slice read (ADR-0037): null ⇒ `tls` absent/null ⇒ HTTP; a present-but-malformed
        // `tls` throws (fail-fast — must NOT silently degrade to plaintext). Bind stays at
        // loopback :5080 either way; only scheme + cert change when TLS is set.
        var tls = ReadTlsConfig(configPath);
        if (tls is null)
        {
            builder.WebHost.UseUrls("http://127.0.0.1:5080");
        }
        else
        {
            // Single HTTPS-only listener per ADR-0037 — no HTTP fallback, no dual-listen.
            // LoadCertificate throws loudly (tls_cert_load_failed) on any cert problem before
            // Kestrel finalises endpoints at WebApplication.Build.
            var cert = KestrelTlsConfigurator.LoadCertificate(tls, AppContext.BaseDirectory);
            builder.WebHost.UseUrls("https://127.0.0.1:5080");
            builder.WebHost.ConfigureKestrel(o => o.ConfigureHttpsDefaults(h => h.ServerCertificate = cert));
        }

        var app = builder.Build();

        // UseWebSockets() before MapReceiverApi(): the runtime-status WS endpoint needs the
        // WebSockets middleware already in the pipeline.
        app.UseWebSockets();

        // WebClient is a Vite-built static SPA under wwwroot/; UseStaticFiles serves the
        // hashed bundles + /dash/ and /recordings/. SPA fallback routes client-side URLs to
        // index.html (conditional on the file existing → 404 when WebClient not built).
        //
        // Register MIME for LL-DASH artefacts: `.mpd`/`.m4s` are NOT in
        // FileExtensionContentTypeProvider's default table, so without these StaticFileMiddleware
        // falls through to MapFallbackToFile and serves index.html — dash.js then sees an HTML
        // body for a manifest fetch and aborts. `ServeUnknownFileTypes` rejected per MS Learn
        // security guidance. Types: application/dash+xml for MPD (ISO/IEC 23009-1 §5.4);
        // video/mp4 for CMAF media segments (universal browser MSE support).
        var contentTypes = new FileExtensionContentTypeProvider();
        contentTypes.Mappings[".mpd"] = "application/dash+xml";
        contentTypes.Mappings[".m4s"] = "video/mp4";
        // `.mkv` (default recording container, RecordingContainer.Matroska) is also absent
        // from the default table, so the download link would otherwise save index.html under
        // the `.mkv` name — same failure mode as above. `video/x-matroska` is IANA-registered.
        contentTypes.Mappings[".mkv"] = "video/x-matroska";

        // LL-DASH per-segment streaming endpoint. Routing (auto-inserted by WebApplication)
        // matches the /dash/ route FIRST, and static-files skips its lookup when an endpoint
        // is already matched — so MapDashStream can precede UseStaticFiles safely.
        //
        // Handles live (chunked) AND closed (on-disk) segments uniformly via the
        // IDashSegmentRegistry singleton. Per ADR-0030 each runtime/start session lives in its
        // own wwwroot/dash/<session>/ subfolder, so cross-session URL ambiguity is impossible.
        app.MapDashStream();

        app.UseStaticFiles(new StaticFileOptions
        {
            ContentTypeProvider = contentTypes,
            // Cache-Control: no-store on any DASH artefact that leaks through to static-files
            // (the endpoint above owns the known DASH URL shapes). Belt-and-braces for
            // operator-placed loose .mpd/.m4s files under wwwroot.
            OnPrepareResponse = ctx =>
            {
                var path = ctx.File.Name;
                if (path.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".m4s", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Context.Response.Headers.CacheControl = "no-store";
                }
            },
        });
        app.MapFallbackToFile("/index.html");

        app.MapReceiverApi();

        app.Run();
        return 0;
    }

    /// <summary>
    /// Initialises the Receiver's native dependencies via
    /// <c>GstRuntime.EnsureInitialized</c> and exits, so the publish smoke-test catches
    /// missing/mismatched GStreamer DLLs that <c>gst-inspect-1.0</c> cannot see (ADR-0013).
    /// </summary>
    /// <returns><c>0</c> on success; <c>1</c> on any exception during init.</returns>
    private static int RunCheckRuntime()
    {
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddSimpleConsole());
        var logger = loggerFactory.CreateLogger("RizoCast.Receiver.Host.CheckRuntime");
        try
        {
            // Forces native gstreamer-1.0-0.dll + plugin scan. DllNotFoundException = missing
            // runtime; BadImageFormat = wrong-arch DLL; anything else = plugin static-init
            // crash. All three are what the publish smoke-test needs to surface.
            MediaCore.Receiver.GstRuntime.EnsureInitialized(logger);
            Console.WriteLine("check-runtime: OK");
            return 0;
        }
        catch (Exception ex)
        {
            // Same stderr shape as Source.Host so the smoke-test's exit-code branch surfaces
            // the actionable inner exception.
            Console.Error.WriteLine($"check-runtime: FAILED · {ex.GetType().Name}: {ex.Message}");
            for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException)
            {
                Console.Error.WriteLine($"  ← {inner.GetType().Name}: {inner.Message}");
            }
            return 1;
        }
    }

    /// <summary>
    /// Hand-rolled parser (mirrors Source.Host; avoids unstable deps like pre-release
    /// System.CommandLine). Handles <c>--config &lt;path&gt;</c> + <c>--data-dir &lt;path&gt;</c>;
    /// everything else passes through to <see cref="WebApplication.CreateBuilder(string[])"/>
    /// so ASP.NET Core's own flags still work.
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
    /// Pre-host (pre-DI) read of the <c>tls</c> slice from <c>receiver.config.json</c>, deciding
    /// between an HTTP and HTTPS-only Kestrel listener at host build
    /// (<see href="../../../docs/adr/0037-tls-for-http-ws-rtsp-surfaces.md">ADR-0037</see>;
    /// symmetric with Source.Host). Error policy is <b>fail-fast, never swallow</b>: a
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
    /// Thrown when <c>tls</c> is present but not an object/null, or when it fails to deserialize.
    /// Propagated to abort boot — the caller must NOT catch it.
    /// </exception>
    private static TlsConfig? ReadTlsConfig(string configPath)
    {
        // Missing file = first run = plaintext HTTP. The one tolerant path: there is no `tls`
        // config to honour, so it is not a "present-but-broken" downgrade.
        if (!File.Exists(configPath))
        {
            return null;
        }

        JsonDocument doc;
        try
        {
            using var stream = File.OpenRead(configPath);
            doc = JsonDocument.Parse(stream);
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
            // No `tls` property OR explicit JSON null ⇒ plaintext HTTP (unchanged Phase 2 behaviour).
            if (!doc.RootElement.TryGetProperty("tls", out var tlsEl)
                || tlsEl.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            // A present `tls` that is anything other than an object is malformed — fail-fast.
            if (tlsEl.ValueKind != JsonValueKind.Object)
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
            catch (JsonException ex)
            {
                // Rethrow as the canonical code; never return null (that would silently fall back
                // to plaintext on a broken-but-present tls block).
                throw new InvalidOperationException(
                    $"tls_cert_load_failed: malformed tls config — {ex.Message}", ex);
            }
        }
    }
}
