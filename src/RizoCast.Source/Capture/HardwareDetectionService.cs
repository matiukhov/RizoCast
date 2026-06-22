using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Runtime;
using RizoCast.Contracts.Source;
using RizoCast.Source.Runtime;

namespace RizoCast.Source.Capture;

/// <summary>
/// Single-flight <see cref="IHardwareDetectionService"/>. Owns the detection sub-state and
/// serializes runs through a <see cref="SemaphoreSlim"/>; concurrent triggers throw
/// <see cref="HardwareDetectionBusyException"/> rather than queuing. Orchestrates the four
/// <see cref="DetectionMode"/> branches; per-step work (enumerate/probe/persist) is delegated to
/// <see cref="IDeviceEnumerator"/>, <see cref="IEncoderProber"/>,
/// <see cref="IHardwareMapPersistence"/> so the service is unit-testable without GStreamer.
/// Catalog assembly is pure <see cref="CodecMapBuilder.Build"/>.
/// </summary>
internal sealed class HardwareDetectionService : IHardwareDetectionService
{
    /// <summary>Max snapshot age for the fast boot path; older and <see cref="DetectionMode.AutoBootstrap"/> falls through to <see cref="DetectionMode.StartupFull"/>.</summary>
    private static readonly TimeSpan SnapshotFreshness = TimeSpan.FromDays(7);

    private static readonly EventId StartedEvent = new(4001, nameof(StartAsync));
    private static readonly EventId FinishedEvent = new(4002, nameof(StartAsync) + "-finished");
    private static readonly EventId FailedEvent = new(4003, nameof(StartAsync) + "-failed");
    private static readonly EventId BusyEvent = new(4004, nameof(StartAsync) + "-busy");

    private readonly IDeviceEnumerator _enumerator;
    private readonly IEncoderProber _prober;
    private readonly IHardwareMapPersistence _persistence;
    private readonly SourceRuntimeState _runtimeState;
    private readonly ILogger<HardwareDetectionService> _logger;

    // Single-flight gate; WaitAsync(0) is try-enter, failure to acquire = busy.
    private readonly SemaphoreSlim _runGate = new(1, 1);

    // _statusLock guards the composite mode/started/finished update so GetStatus() never returns
    // a half-updated DTO.
    private readonly object _statusLock = new();
    private HardwareDetectionStateValue _state = HardwareDetectionStateValue.Idle;
    private string? _mode;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _finishedAt;
    private string? _lastError;
    private HardwareDetectionProgress? _progress;

    // Catalog cache + revision. _revision bumps on every successful run so the UI can invalidate
    // cached lists; process-memory only, never persisted.
    private CaptureCatalog? _latestCatalog;
    private int _revision;

    public HardwareDetectionService(
        IDeviceEnumerator enumerator,
        IEncoderProber prober,
        IHardwareMapPersistence persistence,
        SourceRuntimeState runtimeState,
        ILogger<HardwareDetectionService> logger)
    {
        _enumerator = enumerator;
        _prober = prober;
        _persistence = persistence;
        _runtimeState = runtimeState;
        _logger = logger;
    }

    public CaptureCatalog? LatestCatalog => _latestCatalog;

    public event EventHandler<CaptureCatalog>? CatalogUpdated;

    public event EventHandler<HardwareDetectionStatus>? StatusChanged;

    // Snapshot under the lock, raise outside it (a subscriber must never re-enter _statusLock).
    private void RaiseStatusChanged()
    {
        StatusChanged?.Invoke(this, GetStatus());
    }

    public HardwareDetectionStatus GetStatus()
    {
        lock (_statusLock)
        {
            return new HardwareDetectionStatus
            {
                State = _state,
                Mode = _mode,
                Progress = _progress,
                StartedAt = _startedAt,
                FinishedAt = _finishedAt,
                LastError = _lastError,
            };
        }
    }

    public async Task StartAsync(DetectionMode mode, CancellationToken cancellationToken)
    {
        // Try-enter; released in `finally` only if acquired (guarded by `acquired`).
        var acquired = await _runGate.WaitAsync(0, cancellationToken).ConfigureAwait(false);
        if (!acquired)
        {
            _logger.Log(LogLevel.Warning, BusyEvent,
                Props(("mode", mode.ToString()), ("errorCode", "hardware_detection_busy")),
                exception: null,
                (s, _) => $"Hardware detection rejected: already running (requested mode={s[0].Value})");
            throw new HardwareDetectionBusyException();
        }

        try
        {
            EnterRunning(mode);
            try
            {
                await ExecuteAsync(mode, cancellationToken).ConfigureAwait(false);
                ExitSuccess();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Soft failure — log, don't rewrite the snapshot, leave _latestCatalog; rethrow.
                ExitFailure("cancelled");
                throw;
            }
            catch (HardwareDetectionException)
            {
                // Typed failure — preserve as-is for the endpoint to map.
                ExitFailure("detection_failed");
                throw;
            }
            catch (Exception ex)
            {
                // Anything else wrapped so the endpoint returns standard 500 + code without
                // knowing every internal exception type.
                ExitFailure(ex.Message);
                throw new HardwareDetectionFailedException(ex.Message, ex);
            }
        }
        finally
        {
            _runGate.Release();
        }
    }

    /// <summary>
    /// Dispatches each <see cref="DetectionMode"/> to its work. Separate from
    /// <see cref="StartAsync"/>'s gate/state boilerplate so the mode logic stays testable.
    /// </summary>
    private async Task ExecuteAsync(DetectionMode mode, CancellationToken cancellationToken)
    {
        switch (mode)
        {
            case DetectionMode.AutoBootstrap:
                await RunAutoBootstrapAsync(cancellationToken).ConfigureAwait(false);
                return;

            case DetectionMode.StartupFast:
                await RunStartupFastAsync(cancellationToken).ConfigureAwait(false);
                return;

            case DetectionMode.StartupFull:
            case DetectionMode.Reprobe:
                await RunFullAsync(cancellationToken).ConfigureAwait(false);
                return;

            case DetectionMode.Rebuild:
                await _persistence.DeleteAsync(cancellationToken).ConfigureAwait(false);
                await RunFullAsync(cancellationToken).ConfigureAwait(false);
                return;

            default:
                // Closed enum — a new value means stale dispatch; throw rather than no-op since
                // the caller awaited a real run.
                throw new InvalidOperationException($"Unhandled detection mode '{mode}'.");
        }
    }

    private async Task RunAutoBootstrapAsync(CancellationToken cancellationToken)
    {
        var snapshot = await _persistence.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot is not null && DateTimeOffset.UtcNow - snapshot.GeneratedAt <= SnapshotFreshness)
        {
            // Fast path: trust persisted devices, refresh only encoder presence bits.
            // UpdateMode reflects the effective mode in GetStatus().
            UpdateMode("startup-fast");
            await RefreshFromSnapshotAsync(snapshot, cancellationToken).ConfigureAwait(false);
            return;
        }

        UpdateMode("startup-full");
        await RunFullAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RunStartupFastAsync(CancellationToken cancellationToken)
    {
        var snapshot = await _persistence.LoadAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new HardwareDetectionFailedException(
                "startup-fast requested but no persisted snapshot is available.");
        await RefreshFromSnapshotAsync(snapshot, cancellationToken).ConfigureAwait(false);
    }

    private async Task RefreshFromSnapshotAsync(HardwareMapSnapshot snapshot, CancellationToken cancellationToken)
    {
        // Reconstruct probe results from the persisted codec map so the prober has something to
        // merge presence against. ProbeResult isn't persisted (internal); reconstruction is
        // lossless for the fields the prober needs.
        var cached = ProbeResultDigest.FromCodecMap(snapshot.CodecMap);
        var refreshed = await _prober.RefreshPresenceAsync(cached, cancellationToken).ConfigureAwait(false);

        var codecMap = CodecMapBuilder.Build(refreshed);
        PublishCatalog(snapshot.Video, snapshot.Audio, codecMap, snapshot.GeneratedAt);
    }

    private async Task RunFullAsync(CancellationToken cancellationToken)
    {
        var (video, audio) = await _enumerator.EnumerateAsync(cancellationToken).ConfigureAwait(false);
        var probes = await _prober.ProbeAllAsync(cancellationToken).ConfigureAwait(false);
        var codecMap = CodecMapBuilder.Build(probes);

        var generatedAt = DateTimeOffset.UtcNow;
        var snapshot = new HardwareMapSnapshot
        {
            // Stamp the current schema so HardwareMapPersistence can invalidate this file if a
            // future enumerator change makes the contents misleading.
            Schema = HardwareMapSnapshot.CurrentSchema,
            GeneratedAt = generatedAt,
            Video = video,
            Audio = audio,
            CodecMap = codecMap,
        };
        await _persistence.SaveAsync(snapshot, cancellationToken).ConfigureAwait(false);

        PublishCatalog(video, audio, codecMap, generatedAt);
    }

    /// <summary>
    /// Centralizes "build catalog → bump revision → cache → fire event" so the four run paths
    /// can't diverge on ordering. Revision bumps before the event so handlers re-querying
    /// <see cref="LatestCatalog"/> synchronously see the new number.
    /// </summary>
    private void PublishCatalog(
        CaptureCatalogVideo video,
        CaptureCatalogAudio audio,
        CodecMap codecMap,
        DateTimeOffset generatedAt)
    {
        var revision = Interlocked.Increment(ref _revision);
        var catalog = new CaptureCatalog
        {
            Revision = revision,
            GeneratedAt = generatedAt,
            Video = video,
            Audio = audio,
            CodecMap = codecMap,
        };
        Volatile.Write(ref _latestCatalog, catalog);
        CatalogUpdated?.Invoke(this, catalog);
    }

    private void EnterRunning(DetectionMode mode)
    {
        lock (_statusLock)
        {
            _state = HardwareDetectionStateValue.Running;
            _mode = mode switch
            {
                DetectionMode.AutoBootstrap => "startup-full", // overwritten by UpdateMode once load decides
                DetectionMode.StartupFast => "startup-fast",
                DetectionMode.StartupFull => "startup-full",
                DetectionMode.Reprobe => "reprobe",
                DetectionMode.Rebuild => "rebuild",
                _ => mode.ToString(),
            };
            _startedAt = DateTimeOffset.UtcNow;
            _lastError = null;
            _progress = null;
        }

        RaiseStatusChanged();

        // Push the hardware sub-state into the runtime snapshot so WS/status consumers see
        // "running" without polling us.
        _runtimeState.UpdateHardware(new RuntimeHardwareInfo
        {
            Detection = HardwareDetectionStateValue.Running,
            LastDetectionAt = _finishedAt,
        });

        _logger.Log(LogLevel.Information, StartedEvent,
            Props(("mode", _mode ?? mode.ToString())),
            exception: null,
            (s, _) => $"Hardware detection started (mode={s[0].Value})");
    }

    private void UpdateMode(string mode)
    {
        lock (_statusLock)
        {
            _mode = mode;
        }

        RaiseStatusChanged();
    }

    private void ExitSuccess()
    {
        DateTimeOffset finishedAt;
        lock (_statusLock)
        {
            _state = HardwareDetectionStateValue.Idle;
            _finishedAt = DateTimeOffset.UtcNow;
            _lastError = null;
            _progress = null;
            finishedAt = _finishedAt.Value;
        }

        RaiseStatusChanged();

        _runtimeState.UpdateHardware(new RuntimeHardwareInfo
        {
            Detection = HardwareDetectionStateValue.Idle,
            LastDetectionAt = finishedAt,
        });

        _logger.Log(LogLevel.Information, FinishedEvent,
            Props(("finishedAt", finishedAt.ToString("O"))),
            exception: null,
            (s, _) => $"Hardware detection finished at {s[0].Value}");
    }

    private void ExitFailure(string reason)
    {
        DateTimeOffset? lastDetection;
        lock (_statusLock)
        {
            _state = HardwareDetectionStateValue.Idle;
            _finishedAt = DateTimeOffset.UtcNow;
            _lastError = reason;
            _progress = null;
            lastDetection = _latestCatalog?.GeneratedAt; // preserve previous good detection timestamp
        }

        RaiseStatusChanged();

        _runtimeState.UpdateHardware(new RuntimeHardwareInfo
        {
            Detection = HardwareDetectionStateValue.Idle,
            LastDetectionAt = lastDetection,
        });

        _logger.Log(LogLevel.Warning, FailedEvent,
            Props(("reason", reason), ("errorCode", "hardware_detection_failed")),
            exception: null,
            (s, _) => $"Hardware detection failed: {s[0].Value}");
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
