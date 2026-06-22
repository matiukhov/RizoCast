using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Receiver;

namespace RizoCast.Receiver.Config;

/// <summary>
/// File-backed <see cref="IReceiverConfigStore"/>. Mirror of
/// <c>RizoCast.Source.Config.SourceConfigStore</c>: atomic <c>tmp → File.Replace</c>
/// writes, in-memory snapshot, <see cref="ConfigChanged"/> fired outside the write gate so
/// subscribers can't deadlock the next writer. No revision/concurrency control
/// (full-document overwrite only); no semantic validation — structural deserialization
/// failure is the only load-time guard
/// (<see href="../../../docs/adr/0010-no-config-validation-trust-operator.md">ADR-0010</see>).
/// </summary>
public sealed class ReceiverConfigStore : IReceiverConfigStore
{
    private static readonly EventId LoadedEvent = new(2101, nameof(LoadAsync));
    private static readonly EventId FirstRunEvent = new(2102, nameof(LoadAsync) + "-firstRun");
    private static readonly EventId WroteEvent = new(2103, nameof(WriteAsync));

    private readonly string _path;
    private readonly ILogger<ReceiverConfigStore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private ReceiverConfig? _current;

    public ReceiverConfigStore(string configPath, ILogger<ReceiverConfigStore> logger)
    {
        ArgumentException.ThrowIfNullOrEmpty(configPath);
        _path = Path.GetFullPath(configPath);
        _logger = logger;
    }

    public ReceiverConfig Current => _current
        ?? throw new InvalidOperationException("ReceiverConfigStore.LoadAsync must be awaited before Current is accessed.");

    public event EventHandler<ReceiverConfig>? ConfigChanged;

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureDirectoryExists(_path);

            if (!File.Exists(_path))
            {
                var defaults = ReceiverConfigDefaults.FirstRun();
                await WriteAtomicAsync(defaults, cancellationToken).ConfigureAwait(false);
                _current = defaults;
                _logger.Log(LogLevel.Information, FirstRunEvent,
                    Props(("path", _path)),
                    exception: null,
                    (s, _) => $"First-run receiver config written to {s[0].Value}");
                // Notify subscribers of the initial state so the orchestrator can gate
                // startup on it (same pattern as Source's first-run config event).
                RaiseConfigChanged(defaults);
                return;
            }

            await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 4096, useAsync: true);

            var loaded = await JsonSerializer
                .DeserializeAsync(stream, RizoCastJsonContext.Default.ReceiverConfig, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new JsonException("receiver.config.json deserialized to null.");

            _current = loaded;

            _logger.Log(LogLevel.Information, LoadedEvent,
                Props(("path", _path)),
                exception: null,
                (s, _) => $"Loaded receiver config from {s[0].Value}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task WriteAsync(ReceiverConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        // No runtime-state gate on writes per ADR-0019 (same as Source). Save is "apply
        // now, everything restarts" — orchestrator handles teardown+rebuild on ConfigChanged.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteAtomicAsync(config, cancellationToken).ConfigureAwait(false);
            _current = config;

            _logger.Log(LogLevel.Information, WroteEvent,
                Props(("path", _path)),
                exception: null,
                (s, _) => $"Receiver config saved to {s[0].Value}");
        }
        finally
        {
            _gate.Release();
        }

        // Fire OUTSIDE the gate so a long-running subscriber (orchestrator branch teardown)
        // can't deadlock against the next caller waiting on _gate. Same as Source.
        RaiseConfigChanged(config);
    }

    private void RaiseConfigChanged(ReceiverConfig config)
    {
        var handler = ConfigChanged;
        if (handler is null) return;
        try
        {
            handler(this, config);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Receiver ConfigChanged subscriber threw — swallowed to keep the writer path clean.");
        }
    }

    private async Task WriteAtomicAsync(ReceiverConfig config, CancellationToken cancellationToken)
    {
        EnsureDirectoryExists(_path);

        var tmp = _path + ".tmp";
        var bak = _path + ".bak";

        await using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None,
                         bufferSize: 4096, useAsync: true))
        {
            await JsonSerializer
                .SerializeAsync(stream, config, RizoCastJsonContext.Default.ReceiverConfig, cancellationToken)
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

    private static KeyValuePair<string, object?>[] Props(params (string Key, object? Value)[] entries)
    {
        var result = new KeyValuePair<string, object?>[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            result[i] = new KeyValuePair<string, object?>(entries[i].Key, entries[i].Value);
        }
        return result;
    }
}
