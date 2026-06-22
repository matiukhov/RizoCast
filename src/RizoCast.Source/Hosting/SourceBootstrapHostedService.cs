using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RizoCast.Source.Capture;
using RizoCast.Source.Config;

namespace RizoCast.Source.Hosting;

/// <summary>
/// Runs pre-Kestrel host bootstrap: loads <c>source.config.json</c> (writing the first-run
/// default if missing), initializes the GStreamer runtime, and emits startup/shutdown banners.
/// </summary>
internal sealed class SourceBootstrapHostedService : IHostedService
{
    private static readonly EventId StartupEvent = new(100, "Startup");
    private static readonly EventId ShutdownEvent = new(101, "Shutdown");

    private readonly ISourceConfigStore _configStore;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<SourceBootstrapHostedService> _logger;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;

    public SourceBootstrapHostedService(
        ISourceConfigStore configStore,
        IHostApplicationLifetime lifetime,
        ILogger<SourceBootstrapHostedService> logger)
    {
        _configStore = configStore;
        _lifetime = lifetime;
        _logger = logger;

        _lifetime.ApplicationStopping.Register(OnStopping);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _configStore.LoadAsync(cancellationToken).ConfigureAwait(false);

        // Initialize GStreamer AFTER config load so a missing install doesn't block first-run
        // config writes (operator can still open SourceAdminClient). Fails fast with
        // DllNotFoundException per the "fail fast on missing media dependency" invariant.
        GstRuntime.EnsureInitialized(_logger);

        var pid = Environment.ProcessId;
        _logger.Log(LogLevel.Information, StartupEvent,
            new[]
            {
                new KeyValuePair<string, object?>("pid", pid),
                new KeyValuePair<string, object?>("port", _configStore.Current.Listener.Port),
            },
            exception: null,
            (s, _) => $"RizoCast Source 0.1.0 starting · pid={s[0].Value} · port={s[1].Value}");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void OnStopping()
    {
        var uptime = DateTimeOffset.UtcNow - _startedAt;
        _logger.Log(LogLevel.Information, ShutdownEvent,
            new[]
            {
                new KeyValuePair<string, object?>("uptime", uptime.ToString(@"hh\:mm\:ss")),
            },
            exception: null,
            (s, _) => $"RizoCast Source stopping · uptime={s[0].Value}");
    }
}
