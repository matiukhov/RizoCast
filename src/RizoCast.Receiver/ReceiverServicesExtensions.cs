using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Json;
using RizoCast.Hosting.Logging;
using RizoCast.MediaCore.Receiver.Ingest;
using RizoCast.MediaCore.Receiver.Lifecycle;
using RizoCast.Receiver.Config;
using RizoCast.Receiver.Hosting;
using RizoCast.Receiver.Logging;
using RizoCast.Receiver.MediaPlane;
using RizoCast.Receiver.Runtime;
using RizoCast.Receiver.SourceProxy;

namespace RizoCast.Receiver;

/// <summary>
/// Single entry point wiring the Receiver domain into the host's DI container. Mirror of
/// <c>RizoCast.Source.SourceServicesExtensions</c> minus hardware detection (Receiver has no
/// Source-style device probing; the media plane comes via
/// <see cref="RizoCast.MediaCore.Receiver.MediaCoreReceiverServicesExtensions"/>).
/// </summary>
public static class ReceiverServicesExtensions
{
    /// <summary>Configuration key under which <c>Program.cs</c> stashes the <c>--config</c> path.</summary>
    public const string ConfigPathKey = "RizoCast:Receiver:ConfigPath";

    /// <summary>Configuration key for the <c>--data-dir</c> path.</summary>
    public const string DataDirKey = "RizoCast:Receiver:DataDir";

    /// <summary>
    /// Registers the config store, runtime state machine, WebSocket broadcaster, and the
    /// startup hosted service. Must be called on the <see cref="WebApplicationBuilder"/>
    /// before <c>Build()</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when either <see cref="ConfigPathKey"/> or <see cref="DataDirKey"/> is missing — the host is expected to set these from the parsed CLI args before calling.</exception>
    public static WebApplicationBuilder AddRizoCastReceiver(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var configPath = builder.Configuration[ConfigPathKey]
            ?? throw new InvalidOperationException($"Configuration key '{ConfigPathKey}' is missing.");
        var dataDir = builder.Configuration[DataDirKey]
            ?? throw new InvalidOperationException($"Configuration key '{DataDirKey}' is missing.");

        // Resolve relative paths now so logs + config land predictably whether the host runs
        // from VS / dotnet run / a portable bundle (same as Source).
        configPath = Path.GetFullPath(configPath);
        dataDir = Path.GetFullPath(dataDir);
        Directory.CreateDirectory(dataDir);

        // Replace the default console logger with the shared JSON-Lines + terminal provider
        // (RizoCast.Hosting). Eager (not via DI) because the provider's file handle must be
        // open before any hosted-service start banner fires. Both hosts share one provider,
        // parameterised with their own terminal whitelists (docs/logging.md).
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new RizoCastLoggerProvider(dataDir, LoggingCategories.AllPrefixes));

        // ReceiverRuntimeState is the only mutable runtime singleton; IReceiverRuntimeStateProvider
        // gives consumers (broadcaster, status endpoint) a read-only view while the owner keeps
        // the write surface.
        builder.Services.AddSingleton<ReceiverRuntimeState>();
        builder.Services.AddSingleton<IReceiverRuntimeStateProvider>(sp =>
            sp.GetRequiredService<ReceiverRuntimeState>());
        builder.Services.AddSingleton<ReceiverRuntimeStatusBroadcaster>();

        // Runtime orchestrator. Singleton — owns the _startInFlight CAS flag, which must
        // outlive HTTP requests so two concurrent /start posts see the same slot. Driven only
        // by POST /api/runtime/start|stop|restart (RuntimeEndpoints).
        builder.Services.AddSingleton<ReceiverRuntimeOrchestrator>();

        builder.Services.AddSingleton<IReceiverConfigStore>(sp => new ReceiverConfigStore(
            configPath,
            sp.GetRequiredService<ILogger<ReceiverConfigStore>>()));

        builder.Services.AddHostedService<ReceiverStartupHostedService>();

        // Self-signed cert provisioner behind the Receiver's HTTPS toggle (ADR-0055). Shared
        // host-agnostic generator; POST /api/tls/provision mints the Receiver's OWN cert files
        // under data/certs/ and returns the TlsConfig block. Does NOT persist config (ADR-0010)
        // — the UI merges the block and saves via PUT /api/config. Mirror of Source's.
        builder.Services.AddSingleton<RizoCast.Hosting.Tls.ISelfSignedCertProvisioner, RizoCast.Hosting.Tls.SelfSignedCertProvisioner>();

        // Disk-IO sentinel — diagnostic probe writing 4 KB to wwwroot/dash/.sentinel.tmp
        // every 5 s, logging warn/error if write+flush exceeds 50/1000 ms. Independent
        // baseline pairing with DashBranch probes to disambiguate system-wide FS stall from
        // DASH-write-path stall. See DiskIoSentinelHostedService.
        builder.Services.AddHostedService<DiskIoSentinelHostedService>();

        // GLib main-loop drain. MUST register AFTER ReceiverStartupHostedService (which boots
        // GLib via GstRuntime.EnsureInitialized) and BEFORE any media-plane hosted service.
        // Per ADR-0028: every gstreamer-sharp Opaque finalizer schedules a native unref via
        // Timeout.Add on the default GMainContext, so the host must iterate that context or
        // both managed proxies and native objects leak. Source gets this free via RtspServerHost;
        // Receiver has no RTSP server, so we stand up a dedicated loop.
        builder.Services.AddReceiverGLibMainLoop();

        // Source-API proxy client registers itself in AddSourceApiProxy(); the split keeps
        // its HttpClient configuration isolated from the rest of the DI graph.
        builder.Services.AddSourceApiProxy();

        // Media-plane adapter — exposes ReceiverConfig to MediaCore.Receiver without reversing
        // the Receiver → MediaCore.Receiver project arrow. Singleton (host-lifetime). Mirror of
        // Source's SourceConfigReaderAdapter.
        builder.Services.AddSingleton<IReceiverConfigReader, ReceiverConfigReaderAdapter>();

        // Bridges IRtspIngestPipeline events → ReceiverRuntimeState (so GET /api/runtime/status
        // reflects MediaFactsSnapshot + mid-runtime faults). See MediaPlaneBridgeHostedService.
        builder.Services.AddHostedService<MediaPlaneBridgeHostedService>();

        // Wire the source-gen JsonTypeInfo resolver into the minimal-API request binder so
        // body-bound endpoints (PUT /api/config etc.) use the same serializer as output;
        // otherwise the binder falls back to reflection, which the invariants forbid. Identical
        // to Source's wiring.
        builder.Services.Configure<JsonOptions>(options =>
        {
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, RizoCastJsonContext.Default);
        });

        return builder;
    }
}
