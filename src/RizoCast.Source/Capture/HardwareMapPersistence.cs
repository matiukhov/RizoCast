using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Source;

namespace RizoCast.Source.Capture;

/// <summary>
/// File-backed <see cref="IHardwareMapPersistence"/>. Stores the snapshot at
/// <c>&lt;data-dir&gt;/hardware-map.json</c> via the same atomic <c>tmp &#8594; File.Replace</c>
/// as <see cref="RizoCast.Source.Config.SourceConfigStore"/>. Invalid files are deleted on
/// load; the caller then falls back to <see cref="DetectionMode.StartupFull"/>.
/// </summary>
internal sealed class HardwareMapPersistence : IHardwareMapPersistence
{
    private static readonly EventId LoadedEvent = new(3001, nameof(LoadAsync));
    private static readonly EventId MissingEvent = new(3002, nameof(LoadAsync) + "-missing");
    private static readonly EventId MalformedEvent = new(3003, nameof(LoadAsync) + "-malformed");
    private static readonly EventId SavedEvent = new(3004, nameof(SaveAsync));
    private static readonly EventId DeletedEvent = new(3005, nameof(DeleteAsync));

    private readonly string _path;
    private readonly ILogger<HardwareMapPersistence> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public HardwareMapPersistence(string path, ILogger<HardwareMapPersistence> logger)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _path = Path.GetFullPath(path);
        _logger = logger;
    }

    public async Task<HardwareMapSnapshot?> LoadAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path))
            {
                _logger.Log(LogLevel.Information, MissingEvent,
                    Props(("path", _path)),
                    exception: null,
                    (s, _) => $"hardware-map.json not found at {s[0].Value}");
                return null;
            }

            try
            {
                await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 4096, useAsync: true);

                var snapshot = await JsonSerializer
                    .DeserializeAsync(stream, RizoCastJsonContext.Default.HardwareMapSnapshot, cancellationToken)
                    .ConfigureAwait(false);

                if (snapshot is null)
                {
                    // Null deserialize result = file contained literal `null`; treat as malformed
                    // so the caller rebuilds instead of crashing on Devices/CodecMap later.
                    DeleteIgnoreErrors(_path);
                    LogMalformed("file contained literal null");
                    return null;
                }

                if (snapshot.Schema != HardwareMapSnapshot.CurrentSchema)
                {
                    // Schema mismatch = file written by different enumerator logic. Reusing it
                    // risks the seeder picking a now-different device/format. Delete + fall
                    // through to detection (file-missing branch fires next load).
                    DeleteIgnoreErrors(_path);
                    _logger.Log(LogLevel.Information, MalformedEvent,
                        Props(("path", _path), ("fileSchema", snapshot.Schema), ("expectedSchema", HardwareMapSnapshot.CurrentSchema), ("reason", "schema-mismatch")),
                        exception: null,
                        (s, _) => $"hardware-map.json schema {s[1].Value} ≠ current {s[2].Value}; deleted, full rebuild will run on next detection");
                    return null;
                }

                _logger.Log(LogLevel.Information, LoadedEvent,
                    Props(("path", _path), ("generatedAt", snapshot.GeneratedAt.ToString("O"))),
                    exception: null,
                    (s, _) => $"Loaded hardware-map.json from {s[0].Value} (generatedAt={s[1].Value})");
                return snapshot;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
            {
                // JsonException (malformed/missing member), InvalidOperationException (enum
                // mismatch), NotSupportedException (converter, defensive) all mean unreadable →
                // delete + rebuild rather than migrate.
                DeleteIgnoreErrors(_path);
                LogMalformed(ex.Message);
                return null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(HardwareMapSnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureDirectoryExists(_path);
            var tmp = _path + ".tmp";
            var bak = _path + ".bak";

            await using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None,
                             bufferSize: 4096, useAsync: true))
            {
                await JsonSerializer
                    .SerializeAsync(stream, snapshot, RizoCastJsonContext.Default.HardwareMapSnapshot, cancellationToken)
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

            _logger.Log(LogLevel.Information, SavedEvent,
                Props(("path", _path), ("generatedAt", snapshot.GeneratedAt.ToString("O"))),
                exception: null,
                (s, _) => $"Saved hardware-map.json to {s[0].Value}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path))
            {
                return;
            }

            File.Delete(_path);
            _logger.Log(LogLevel.Information, DeletedEvent,
                Props(("path", _path)),
                exception: null,
                (s, _) => $"Deleted hardware-map.json at {s[0].Value}");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Best-effort delete on the malformed-file path. Failures are non-fatal (next save
    /// overwrites, load already returned null), so IO errors are swallowed rather than masking
    /// the real root cause.
    /// </summary>
    private static void DeleteIgnoreErrors(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { /* swallowed — see XML-doc */ }
        catch (UnauthorizedAccessException) { /* swallowed — see XML-doc */ }
    }

    private void LogMalformed(string reason) =>
        _logger.Log(LogLevel.Warning, MalformedEvent,
            Props(("path", _path), ("reason", reason)),
            exception: null,
            (s, _) => $"hardware-map.json malformed at {s[0].Value} ({s[1].Value}); deleted, full rebuild required");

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
