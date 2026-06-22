using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Json;
using RizoCast.Hosting.Logging;
using RizoCast.Source.Capture;
using RizoCast.Source.Config;
using RizoCast.Source.Hosting;
using RizoCast.Source.Logging;
using RizoCast.Source.Runtime;

namespace RizoCast.Source;

/// <summary>
/// Single entry point wiring the Source domain into the host's DI container and logging pipeline.
/// <c>Source.Host/Program.cs</c> calls <see cref="AddRizoCastSource"/> and nothing else, keeping
/// the host project thin (CLAUDE.md §Library-first).
/// </summary>
public static class SourceServicesExtensions
{
    /// <summary>Config key under which <c>Program.cs</c> stashes the <c>--config</c> path (read here, not a ctor param, for a uniform resolution flow).</summary>
    public const string ConfigPathKey = "RizoCast:Source:ConfigPath";

    /// <summary>Configuration key for the <c>--data-dir</c> path. Symmetric to <see cref="ConfigPathKey"/>.</summary>
    public const string DataDirKey = "RizoCast:Source:DataDir";

    /// <summary>
    /// Registers the file logger provider, the runtime state machine, the config store,
    /// the WebSocket broadcaster, and the bootstrap hosted service. Must be called on the
    /// <see cref="WebApplicationBuilder"/> before <c>Build()</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when either <see cref="ConfigPathKey"/> or <see cref="DataDirKey"/> is missing —
    /// the host is expected to set these from the parsed CLI args before calling.
    /// </exception>
    public static WebApplicationBuilder AddRizoCastSource(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var configPath = builder.Configuration[ConfigPathKey]
            ?? throw new InvalidOperationException($"Configuration key '{ConfigPathKey}' is missing.");
        var dataDir = builder.Configuration[DataDirKey]
            ?? throw new InvalidOperationException($"Configuration key '{DataDirKey}' is missing.");

        // Resolve relative paths against CWD eagerly so config + logs always land in a
        // predictable place regardless of how the host launched. CreateDirectory is idempotent
        // and lets the logger ctor assume the parent dir exists.
        configPath = System.IO.Path.GetFullPath(configPath);
        dataDir = System.IO.Path.GetFullPath(dataDir);
        System.IO.Directory.CreateDirectory(dataDir);

        // Replace the console logger with the JSON-Lines+terminal provider. Constructed eagerly
        // (not via DI) because it owns a file handle that must be open before anything logs,
        // including the start banner. LoggingCategories supplies the Source terminal whitelist;
        // the provider is host-agnostic (Receiver passes its own list).
        builder.Logging.ClearProviders();
        // EventId 5510 = per-pad path-latency heartbeat (file-only so the every-2s line doesn't
        // spam the console). Its WARN sibling 5511 is NOT suppressed. Remove when the probe goes.
        var terminalSuppressedEventIds = new System.Collections.Generic.HashSet<int> { 5510 };
        builder.Logging.AddProvider(new RizoCastLoggerProvider(dataDir, LoggingCategories.AllPrefixes, terminalSuppressedEventIds));

        // SourceRuntimeState is the only mutable runtime singleton; the same instance behind
        // IRuntimeStateProvider gives consumers a read-only view while the owner keeps writes.
        builder.Services.AddSingleton<SourceRuntimeState>();
        builder.Services.AddSingleton<IRuntimeStateProvider>(sp =>
            sp.GetRequiredService<SourceRuntimeState>());
        // Single unified WebSocket broadcaster (ADR-0065): full snapshot on (re)connect, targeted
        // per-domain push on change; levels streamed per-connection at 10 Hz. Registered before any
        // hosted service that may trigger events.
        builder.Services.AddSingleton<Api.StateFeedBroadcaster>();

        // Config store ctor takes the resolved path explicitly so tests can use a temp path.
        // Runtime state isn't injected — config writes are gate-free (the ConfigChanged
        // orchestrator kicks consumers; see SourceConfigStore.WriteAsync).
        builder.Services.AddSingleton<ISourceConfigStore>(sp => new SourceConfigStore(
            configPath,
            sp.GetRequiredService<ILogger<SourceConfigStore>>()));

        // Hardware-map persistence lives next to the config; loaded lazily by detection at startup.
        // Registered path-bound here so the orchestrator resolves it without knowing the data dir.
        var hardwareMapPath = System.IO.Path.Combine(dataDir, "hardware-map.json");
        builder.Services.AddSingleton<IHardwareMapPersistence>(sp => new HardwareMapPersistence(
            hardwareMapPath,
            sp.GetRequiredService<ILogger<HardwareMapPersistence>>()));

        // Per-RTSP-session log factory; closes over the data dir at construction so Create()
        // doesn't need it.
        builder.Services.AddSingleton<RizoCast.MediaCore.Source.Rtsp.IRtspSessionLogFactory>(sp =>
            new RizoCast.Source.Logging.RtspSessionLogFactory(
                dataDir,
                sp.GetRequiredService<ILogger<RizoCast.Source.Logging.RtspSessionLog>>()));

        // GStreamer enumerator + prober + single-flight detection orchestrator (process-scoped;
        // the orchestrator owns the catalog cache GET /api/capture/catalog reads).
        builder.Services.AddSingleton<IDeviceEnumerator, GstDeviceEnumerator>();
        // Encoder prober split per ADR-0048: concrete GstEncoderProber holds in-process probe logic
        // (ProbeSingle) + presence-only RefreshPresenceAsync; the IEncoderProber seen by detection is
        // SubprocessCodecProber, which runs crash-prone nv*/qsv*/mf* elements out-of-process (a
        // native c0000005 can't be caught in-process) and delegates presence refresh back in-process.
        // Children re-enter this binary as `Source.Host.exe --probe-codecs --element <X>`.
        builder.Services.AddSingleton<GstEncoderProber>();
        builder.Services.AddSingleton<IEncoderProber, SubprocessCodecProber>();
        builder.Services.AddSingleton<IHardwareDetectionService, HardwareDetectionService>();

        // NVENC priming workaround (ADR-0064): on hybrid-laptop GPUs the first in-process NvEnc
        // session fails unless a full detection pass has run, which the cached-map fast-path skips.
        // NvencPrimer runs that pass proactively (startup + nv* config change) and reactively
        // self-heals via IEncoderRecoveryHook on session-open failure. One instance serves the
        // hosted service, proactive primer, and recovery hook.
        builder.Services.AddSingleton<NvencPrimer>();
        builder.Services.AddSingleton<RizoCast.MediaCore.Source.Rtsp.IEncoderRecoveryHook>(sp =>
            sp.GetRequiredService<NvencPrimer>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<NvencPrimer>());

        // Media-plane bridges: adapters give MediaCore.Source read access to catalog + config while
        // keeping the project arrow Source → MediaCore.Source one-way (ADR-0011).
        builder.Services.AddSingleton<RizoCast.MediaCore.Source.Pipeline.ICaptureCatalogReader, Capture.SourceCatalogReaderAdapter>();
        builder.Services.AddSingleton<RizoCast.MediaCore.Source.Pipeline.ICaptureConfigReader, Capture.SourceConfigReaderAdapter>();

        // Node-local source-pool resolver (ADR-0042) behind GET /api/sources + device composition.
        // Thin read-through over the config store.
        builder.Services.AddSingleton<Capture.ISourcePoolRegistry, Capture.SourcePoolRegistry>();

        // Self-signed cert provisioner behind the admin HTTPS toggle (ADR-0054). Stateless;
        // POST /api/tls/provision writes cert files under data/certs/ and returns the TlsConfig
        // block but does NOT persist config (ADR-0010) — the UI merges + saves via PUT /api/config.
        builder.Services.AddSingleton<RizoCast.Hosting.Tls.ISelfSignedCertProvisioner, RizoCast.Hosting.Tls.SelfSignedCertProvisioner>();

        // Bootstrap order (hosted services start in registration order):
        //   1. SourceBootstrapHostedService — loads config + initializes GStreamer.
        //   2. SourceStartupHostedService — fire-and-forget auto-bootstrap detection + seeder.
        //   3. LifecycleRuntimeBridgeHostedService — subscribes runtime state to lifecycle events;
        //      must be live before RtspServerHost ExecuteAsync triggers any acquire.
        builder.Services.AddHostedService<SourceBootstrapHostedService>();
        builder.Services.AddHostedService<Hosting.SourceStartupHostedService>();
        builder.Services.AddHostedService<Hosting.LifecycleRuntimeBridgeHostedService>();

        // Wire the source-generated JsonTypeInfo resolver into the minimal-API binder so body-bound
        // endpoints use the same serializer; without it the binder falls back to reflection
        // serialization, which the invariants forbid.
        builder.Services.Configure<JsonOptions>(options =>
        {
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, RizoCastJsonContext.Default);
        });

        return builder;
    }
}
