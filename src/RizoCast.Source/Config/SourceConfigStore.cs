using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Source;
using RizoCast.Source.Logging;

namespace RizoCast.Source.Config;

/// <summary>
/// File-backed <see cref="ISourceConfigStore"/> with atomic <c>tmp → File.Replace</c> writes.
/// No runtime-state write-lock: the ConfigChanged orchestrator (ADR-0019) handles consumer kicks
/// and producer teardown on every successful write. No revision/concurrency control
/// (full-document overwrite only); no semantic validation — structural deserialization failure is
/// the only load-time guard (ADR-0010).
/// </summary>
public sealed class SourceConfigStore : ISourceConfigStore
{
    private static readonly EventId LoadedEvent = new(2001, nameof(LoadAsync));
    private static readonly EventId FirstRunEvent = new(2002, nameof(LoadAsync) + "-firstRun");
    private static readonly EventId WroteEvent = new(2003, nameof(WriteAsync));

    private readonly string _path;
    private readonly ILogger<SourceConfigStore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private SourceConfig? _current;

    public SourceConfigStore(
        string configPath,
        ILogger<SourceConfigStore> logger)
    {
        ArgumentException.ThrowIfNullOrEmpty(configPath);
        _path = Path.GetFullPath(configPath);
        _logger = logger;
    }

    public SourceConfig Current => _current
        ?? throw new InvalidOperationException("SourceConfigStore.LoadAsync must be awaited before Current is accessed.");

    // Mint a stable id for any id-less device, deduped within the config. Server-authoritative so
    // every browser tab reads the SAME id from the shared snapshot (per-client mint would let tabs
    // disagree and break id-based edit targeting — ADR-0065). Returns the same instance when all
    // devices already have ids (no spurious allocation/ConfigChanged churn).
    private static SourceConfig EnsureDeviceIds(SourceConfig config)
    {
        if (config.Devices.Count == 0 || config.Devices.All(d => !string.IsNullOrEmpty(d.Id)))
        {
            return config;
        }

        var taken = new HashSet<string>(
            config.Devices.Where(d => !string.IsNullOrEmpty(d.Id)).Select(d => d.Id!),
            StringComparer.Ordinal);
        var devices = new List<VirtualDevice>(config.Devices.Count);
        foreach (var device in config.Devices)
        {
            devices.Add(string.IsNullOrEmpty(device.Id) ? device with { Id = MintDeviceId(taken) } : device);
        }
        return config with { Devices = devices };
    }

    // `dev-` + 4 lowercase hex, retried until unique against `taken` (ids are internal, never
    // operator-typed). Adds the chosen id to `taken`.
    private static string MintDeviceId(HashSet<string> taken)
    {
        for (; ; )
        {
            var id = string.Create(CultureInfo.InvariantCulture, $"dev-{Random.Shared.Next(0x10000):x4}");
            if (taken.Add(id)) return id;
        }
    }

    /// <inheritdoc />
    // Set once in LoadAsync's missing-file branch, never cleared — answers "did THIS process
    // create the file from defaults?", true for the process lifetime by definition. The
    // auto-seeder's own pools-empty check prevents repeat seeding.
    public bool CreatedFromDefaultsThisProcess { get; private set; }

    /// <inheritdoc />
    public event EventHandler<SourceConfig>? ConfigChanged;

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureDirectoryExists(_path);

            if (!File.Exists(_path))
            {
                var defaults = SourceConfigDefaults.FirstRun();
                await WriteAtomicAsync(defaults, cancellationToken).ConfigureAwait(false);
                _current = defaults;
                // Record first-run for the auto-seeder: only a file materialized from defaults by
                // THIS process may be auto-seeded (ADR-0057 (h)); an existing file is operator-owned.
                CreatedFromDefaultsThisProcess = true;
                _logger.Log(LogLevel.Information, FirstRunEvent,
                    Props(("path", _path)),
                    exception: null,
                    (s, _) => $"First-run source config written to {s[0].Value}");
                // Notify subscribers of the initial state. The post-detection seeder rewrites this
                // within seconds, firing the event again. Both are intentional: first lets
                // RtspServerHost log "idle, non-runnable", second lets it mount the factory.
                RaiseConfigChanged(defaults);
                return;
            }

            await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 4096, useAsync: true);

            var loaded = await JsonSerializer
                .DeserializeAsync(stream, RizoCastJsonContext.Default.SourceConfig, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new JsonException("source.config.json deserialized to null.");

            _current = EnsureDeviceIds(loaded);

            _logger.Log(LogLevel.Information, LoadedEvent,
                Props(
                    ("path", _path),
                    ("config", loaded.LogSafe())),
                exception: null,
                (s, _) => $"Loaded source config from {s[0].Value}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task WriteAsync(SourceConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        // No runtime-state gate on writes: the ConfigChanged orchestrator (ADR-0019) already kicks
        // consumers and force-closes the producer on every save, so a write-lock would add nothing.
        // Trust the operator (ADR-0010): Save = "apply now, everything restarts"; the state machine
        // catches up via the lifecycle bridge as consumers reconnect.
        // Normalize before persisting so every device (in the file and Current) carries a stable id
        // (ADR-0065). Declared outside try/finally so RaiseConfigChanged uses the written instance.
        var normalized = EnsureDeviceIds(config);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteAtomicAsync(normalized, cancellationToken).ConfigureAwait(false);
            _current = normalized;

            _logger.Log(LogLevel.Information, WroteEvent,
                Props(("path", _path), ("config", normalized.LogSafe())),
                exception: null,
                (s, _) => $"Source config saved to {s[0].Value}");
        }
        finally
        {
            _gate.Release();
        }

        // Fire OUTSIDE the gate so a slow subscriber (server recycle) can't deadlock against the
        // next caller waiting on _gate. Payload is the just-written config — handlers use it
        // directly, not `Current` (which would race).
        RaiseConfigChanged(normalized);
    }

    /// <summary>
    /// Invokes <see cref="ConfigChanged"/> synchronously on the caller's thread — handlers marshal
    /// off it themselves if blocking. Handler exceptions are logged, not propagated, so a faulty
    /// subscriber can't corrupt the write outcome.
    /// </summary>
    private void RaiseConfigChanged(SourceConfig config)
    {
        var handler = ConfigChanged;
        if (handler is null) return;
        try
        {
            handler(this, config);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ConfigChanged subscriber threw — swallowed to keep the writer path clean.");
        }
    }

    private async Task WriteAtomicAsync(SourceConfig config, CancellationToken cancellationToken)
    {
        EnsureDirectoryExists(_path);

        var tmp = _path + ".tmp";
        var bak = _path + ".bak";

        await using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None,
                         bufferSize: 4096, useAsync: true))
        {
            await JsonSerializer
                .SerializeAsync(stream, config, RizoCastJsonContext.Default.SourceConfig, cancellationToken)
                .ConfigureAwait(false);
        }

        if (File.Exists(_path))
        {
            File.Replace(tmp, _path, bak, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(tmp, _path);
        }
    }

    private static void EnsureDirectoryExists(string filePath)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    private static System.Collections.Generic.KeyValuePair<string, object?>[] Props(
        params (string Key, object? Value)[] entries)
    {
        var result = new System.Collections.Generic.KeyValuePair<string, object?>[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            result[i] = new System.Collections.Generic.KeyValuePair<string, object?>(entries[i].Key, entries[i].Value);
        }

        return result;
    }
}
