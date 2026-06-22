using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RizoCast.MediaCore.Receiver;
using RizoCast.Receiver.Config;
using RizoCast.Receiver.Runtime;

namespace RizoCast.Receiver.Hosting;

/// <summary>
/// Runs everything that must happen before Kestrel accepts traffic: GStreamer init, loading
/// <c>receiver.config.json</c> (writing the first-run default if missing), and re-seeding the
/// runtime status' branch-enable bits from the loaded config.
/// </summary>
internal sealed class ReceiverStartupHostedService : IHostedService
{
    private static readonly EventId StartupEvent = new(200, "Startup");
    private static readonly EventId ShutdownEvent = new(201, "Shutdown");

    private readonly IReceiverConfigStore _configStore;
    private readonly ReceiverRuntimeState _runtimeState;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<ReceiverStartupHostedService> _logger;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;

    public ReceiverStartupHostedService(
        IReceiverConfigStore configStore,
        ReceiverRuntimeState runtimeState,
        IHostApplicationLifetime lifetime,
        ILogger<ReceiverStartupHostedService> logger)
    {
        _configStore = configStore;
        _runtimeState = runtimeState;
        _lifetime = lifetime;
        _logger = logger;

        _lifetime.ApplicationStopping.Register(OnStopping);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // GStreamer init MUST precede construction of the media-plane singletons
        // (IRtspIngestPipeline, IBranchManager) — their first GStreamer call would segfault
        // otherwise. This is the FIRST hosted service in DI order (media-plane services are
        // on-demand singletons, not hosted services), so the earliest safe point. Mirrors
        // Source's SourceBootstrapHostedService.
        GstRuntime.EnsureInitialized(_logger);

        // (wwwroot creation lives in Receiver.Host/Program.cs — must run BEFORE
        // WebApplication.CreateBuilder resolves WebRootPath, else StaticFileMiddleware logs
        // "WebRootPath was not found".)

        await _configStore.LoadAsync(cancellationToken).ConfigureAwait(false);

        // Replace the empty snapshot published in the ctor with one reflecting the operator's
        // actual settings (per-branch flags + SourceLink) before Kestrel binds.
        _runtimeState.SyncFromConfig(_configStore.Current);

        // Subscribe so later operator PUT /api/config writes propagate into the snapshot's
        // branch flags. Unsubscribe in OnStopping.
        _configStore.ConfigChanged += OnConfigChanged;

        var pid = Environment.ProcessId;
        _logger.Log(LogLevel.Information, StartupEvent,
            new[]
            {
                new KeyValuePair<string, object?>("pid", pid),
                new KeyValuePair<string, object?>("port", _configStore.Current.Listener.Port),
                // Scheme derives from secure-mode (Tls != null), ADR-0055.
                new KeyValuePair<string, object?>("sourceApi", _configStore.Current.Source.BuildApiBaseUrl(_configStore.Current.Tls != null)),
            },
            exception: null,
            (s, _) => $"RizoCast Receiver 0.1.0 starting · pid={s[0].Value} · port={s[1].Value} · source={s[2].Value}");
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _configStore.ConfigChanged -= OnConfigChanged;
        return Task.CompletedTask;
    }

    private void OnConfigChanged(object? sender, Contracts.Receiver.ReceiverConfig config) =>
        _runtimeState.SyncFromConfig(config);

    private void OnStopping()
    {
        var uptime = DateTimeOffset.UtcNow - _startedAt;
        _logger.Log(LogLevel.Information, ShutdownEvent,
            new[]
            {
                new KeyValuePair<string, object?>("uptime", uptime.ToString(@"hh\:mm\:ss")),
            },
            exception: null,
            (s, _) => $"RizoCast Receiver stopping · uptime={s[0].Value}");
    }
}
