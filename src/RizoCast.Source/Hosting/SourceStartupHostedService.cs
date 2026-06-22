using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Source;
using RizoCast.Source.Capture;
using RizoCast.Source.Config;

namespace RizoCast.Source.Hosting;

/// <summary>
/// Kicks auto-bootstrap hardware detection on host start. Split from
/// <see cref="SourceBootstrapHostedService"/> because cold-boot detection takes 2–15 s, and
/// blocking <see cref="IHostedService.StartAsync"/> that long would delay Kestrel — the operator
/// should still open the admin UI and see the "detection running" splash.
///
/// <para>
/// The run is <em>fire-and-forget</em>: spawns the task and returns immediately. The detection
/// service publishes sub-state via <see cref="IHardwareDetectionService.GetStatus"/> + the status
/// WebSocket, so the UI renders progress without holding a Kestrel thread. In-run failure is logged
/// and surfaced as <c>lastError</c>; the host stays up either way.
/// </para>
/// </summary>
internal sealed class SourceStartupHostedService : IHostedService
{
    private static readonly EventId StartedEvent = new(4300, "Detection-bootstrap-started");
    private static readonly EventId FailedEvent = new(4301, "Detection-bootstrap-failed");
    private static readonly EventId SeededEvent = new(4310, "Config-auto-seed");
    private static readonly EventId SeedSkippedEvent = new(4311, "Config-auto-seed-skipped");

    private readonly IHardwareDetectionService _detection;
    private readonly ISourceConfigStore _configStore;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<SourceStartupHostedService> _logger;

    // Cancellation for the background detection run so a host shutdown mid-detection signals the
    // worker. Created on Start, disposed on Stop.
    private CancellationTokenSource? _runCts;

    public SourceStartupHostedService(
        IHardwareDetectionService detection,
        ISourceConfigStore configStore,
        IHostApplicationLifetime lifetime,
        ILogger<SourceStartupHostedService> logger)
    {
        _detection = detection;
        _configStore = configStore;
        _lifetime = lifetime;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Link host shutdown into the run token so Ctrl+C during a startup-full pass cancels the
        // worker before it leaves a half-built map on disk.
        _runCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);
        var token = _runCts.Token;

        // Subscribe BEFORE kicking detection so we never miss the first completion event. The
        // handler auto-seeds config only when the file was materialized from defaults by this
        // process AND pools are still empty (see OnCatalogUpdated) — the config-after-detection
        // link in the boot flow (start → build hw-map → seed config → bind RTSP).
        _detection.CatalogUpdated += OnCatalogUpdated;

        _logger.Log(LogLevel.Information, StartedEvent,
            new[] { new System.Collections.Generic.KeyValuePair<string, object?>("mode", "auto-bootstrap") },
            exception: null,
            (s, _) => $"Hardware detection bootstrap starting (mode={s[0].Value})");

        // Fire-and-forget: continuation captures only host-lifetime-stable state; the host stays
        // alive even if the run faults.
        _ = Task.Run(async () =>
        {
            try
            {
                await _detection.StartAsync(DetectionMode.AutoBootstrap, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Host shutting down mid-detection; nothing to log beyond the host's own lifecycle event.
            }
            catch (Exception ex)
            {
                // Already recorded in GetStatus().LastError; logged here too so a boot-log audit
                // finds detection failures by event id without joining the status snapshot.
                _logger.Log(LogLevel.Warning, FailedEvent,
                    new[] { new System.Collections.Generic.KeyValuePair<string, object?>("error", ex.Message) },
                    exception: ex,
                    (s, _) => $"Hardware detection bootstrap failed: {s[0].Value}");
            }
        }, token);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        // Signal cancellation; don't await the worker — Stop must return promptly so shutdown
        // isn't blocked by an encoder probe on a 5 s bus timeout. The task finalizes on its own thread.
        _runCts?.Cancel();
        _runCts?.Dispose();
        _runCts = null;

        // Unsubscribe so a late detection completion can't trigger an auto-seed write against a
        // dying host.
        _detection.CatalogUpdated -= OnCatalogUpdated;

        return Task.CompletedTask;
    }

    /// <summary>
    /// <see cref="IHardwareDetectionService.CatalogUpdated"/> handler. Auto-seeds
    /// <c>source.config.json</c> with the catalog's full device set IFF the file was materialized
    /// from <see cref="SourceConfigDefaults.FirstRun"/> by THIS process
    /// (<see cref="ISourceConfigStore.CreatedFromDefaultsThisProcess"/>) AND both pools are empty.
    /// Existing configs (incl. operator-emptied pools) are untouched — emptiness is not a
    /// first-run signal, and reprobe/rebuild/restart must never resurrect deleted entries
    /// (ADR-0057 (h) seed-once).
    ///
    /// <para>
    /// Seed (ADR-0057 (h)): every camera → <c>local-capture</c> <see cref="VideoPoolSource"/>
    /// (largest-res format), every mic → <c>mic</c> <see cref="AudioPoolSource"/> (default format).
    /// Desktop/ipcamera/test are never seeded (operator add-flows). The element-per-codec map
    /// (ADR-0057 (f)) is filled from the codec map's first AVAILABLE entry per codec; lists are
    /// hardware-first, so this <b>prefers hardware</b> — safe per ADR-0048's crash-isolated probe.
    /// Codecs are now a per-device choice; the node only pins which element implements each codec.
    /// </para>
    ///
    /// <para>
    /// Runs on the detection worker's continuation thread; any error is logged and swallowed.
    /// </para>
    /// </summary>
    private void OnCatalogUpdated(object? sender, CaptureCatalog catalog)
    {
        try
        {
            if (!_configStore.CreatedFromDefaultsThisProcess)
            {
                // Seed-once guard 1 (ADR-0057 (h)): a pre-existing file is operator-owned
                // regardless of content — including operator-emptied pools (re-seeding would
                // resurrect deleted entries). Only a file THIS process materialized is eligible.
                _logger.Log(LogLevel.Debug, SeedSkippedEvent,
                    new[] { new System.Collections.Generic.KeyValuePair<string, object?>("reason", "config-pre-existing") },
                    exception: null,
                    (_, _) => "config auto-seed skipped: config file pre-existed this process (operator-owned)");
                return;
            }

            var current = _configStore.Current;
            if (current.VideoSources.Count > 0 || current.AudioSources.Count > 0)
            {
                // Seed-once guard 2 (belt): CreatedFromDefaultsThisProcess stays true all process,
                // so this non-empty check makes later CatalogUpdated events (reprobe/rebuild) no-ops
                // after the first seed, and protects pools the operator populated via the UI. Once
                // non-empty the pool is operator-owned, never re-synced; missing hardware just
                // renders a source not-runnable.
                _logger.Log(LogLevel.Debug, SeedSkippedEvent,
                    new[] { new System.Collections.Generic.KeyValuePair<string, object?>("reason", "pool-already-populated") },
                    exception: null,
                    (_, _) => "config auto-seed skipped: pools already populated");
                return;
            }

            var seeded = BuildSeededConfig(current, catalog);
            if (ReferenceEquals(seeded, current))
            {
                // Same instance back = nothing to change (e.g. zero devices) — skip the redundant
                // write + ConfigChanged.
                _logger.Log(LogLevel.Information, SeedSkippedEvent,
                    new[] { new System.Collections.Generic.KeyValuePair<string, object?>("reason", "catalog-empty-or-no-improvement") },
                    exception: null,
                    (_, _) => "config auto-seed skipped: catalog had no devices/encoders to seed from");
                return;
            }

            // GetAwaiter().GetResult() is intentional: this event handler can't be async, runs on
            // a thread-pool worker, and WriteAsync only awaits file I/O.
            _configStore.WriteAsync(seeded).GetAwaiter().GetResult();

            _logger.Log(LogLevel.Information, SeededEvent,
                new[]
                {
                    new System.Collections.Generic.KeyValuePair<string, object?>("videoSources", seeded.VideoSources.Count),
                    new System.Collections.Generic.KeyValuePair<string, object?>("audioSources", seeded.AudioSources.Count),
                },
                exception: null,
                (s, _) => $"config auto-seeded · videoSources={s[0].Value} · audioSources={s[1].Value}");
        }
        catch (Exception ex)
        {
            // Best-effort — never throw from an event handler.
            _logger.LogError(ex, "config auto-seed failed — leaving current config as-is.");
        }
    }

    /// <summary>
    /// Build a <see cref="SourceConfig"/> seeded from <paramref name="catalog"/> (ADR-0057 (h)):
    /// every camera → <c>local-capture</c> <see cref="VideoPoolSource"/>, every mic → <c>mic</c>
    /// <see cref="AudioPoolSource"/>, with server-generated <c>vs-</c>/<c>as-</c> ids and
    /// hardware-map display names (ADR-0057 (g)). Empty encoder-map lanes are filled from the codec
    /// map's first AVAILABLE element (hardware-first; <see cref="FirstAvailable"/>). Returns the
    /// same <paramref name="current"/> instance when there's nothing to seed, so the caller skips a
    /// no-op write.
    /// </summary>
    private static SourceConfig BuildSeededConfig(SourceConfig current, CaptureCatalog catalog)
    {
        // Caller's seed-once guard guarantees both pools are empty, so the seeded lists fully
        // define the pools (no merge needed).
        var videoIds = new HashSet<string>(StringComparer.Ordinal);
        var videoSources = new List<VideoPoolSource>(catalog.Video.Devices.Count);
        foreach (var device in catalog.Video.Devices)
        {
            videoSources.Add(new VideoPoolSource
            {
                Id = GenerateId("vs", videoIds),
                // Display name from enumeration (ADR-0057 (g)) — UI-only, never an identifier.
                Name = device.DisplayName,
                Kind = VideoSourceKind.LocalCapture,
                DeviceId = device.Id,
                // Best format = formats[0]: enumerator sorts video formats descending by
                // area+framerate, so [0] is the largest-res profile. No formats → null
                // (not-runnable in the UI, never guessed).
                VideoFormat = device.Formats.Count > 0 ? device.Formats[0] : null,
            });
        }

        var audioIds = new HashSet<string>(StringComparer.Ordinal);
        var audioSources = new List<AudioPoolSource>(catalog.Audio.Devices.Count);
        foreach (var device in catalog.Audio.Devices)
        {
            audioSources.Add(new AudioPoolSource
            {
                Id = GenerateId("as", audioIds),
                Name = device.DisplayName,
                Kind = AudioSourceKind.Mic,
                DeviceId = device.Id,
                // Default format = formats[0] (sorted descending by sample-rate). The producer
                // resamples to the 48 kHz working rate regardless (ADR-0053), so [0] is a safe
                // default the operator may refine.
                AudioFormat = device.Formats.Count > 0 ? device.Formats[0] : null,
            });
        }

        // Element-per-codec map (ADR-0057 (f)): fill every empty lane from the codec map (codec
        // choice is per-device; the node only pins the implementing element). Operator-set elements
        // are never stomped; a codec with no available encoder stays empty → devices using it are
        // not runnable (fail-fast at mount).
        var h264 = string.IsNullOrEmpty(current.Encoder.H264.Element)
            ? FirstAvailable(catalog.CodecMap.Video.H264) ?? string.Empty
            : current.Encoder.H264.Element;
        var av1 = string.IsNullOrEmpty(current.Encoder.Av1.Element)
            ? FirstAvailable(catalog.CodecMap.Video.Av1) ?? string.Empty
            : current.Encoder.Av1.Element;
        var aac = string.IsNullOrEmpty(current.Encoder.Aac.Element)
            ? FirstAvailable(catalog.CodecMap.Audio.Aac) ?? string.Empty
            : current.Encoder.Aac.Element;
        var opus = string.IsNullOrEmpty(current.Encoder.Opus.Element)
            ? FirstAvailable(catalog.CodecMap.Audio.Opus) ?? string.Empty
            : current.Encoder.Opus.Element;

        // Identity short-circuit: an empty catalog (no devices, nothing fillable) must not fire a
        // ConfigChanged write — caller skips when it gets the same instance back.
        var encoderChanged = h264 != current.Encoder.H264.Element
            || av1 != current.Encoder.Av1.Element
            || aac != current.Encoder.Aac.Element
            || opus != current.Encoder.Opus.Element;
        if (videoSources.Count == 0 && audioSources.Count == 0 && !encoderChanged)
        {
            return current;
        }

        return current with
        {
            VideoSources = videoSources,
            AudioSources = audioSources,
            Encoder = new EncoderConfig
            {
                H264 = new EncoderElementConfig { Element = h264 },
                Av1 = new EncoderElementConfig { Element = av1 },
                Aac = new EncoderElementConfig { Element = aac },
                Opus = new EncoderElementConfig { Element = opus },
            },
        };
    }

    /// <summary>
    /// Server-side mirror of the UI's <c>generateSourceId</c>: <c>&lt;prefix&gt;-</c> + 4 random
    /// lowercase hex, retried until unique within <paramref name="taken"/> (ADR-0057 (g): ids are
    /// internal, never operator-typed). MUST stay format-identical to the UI generator so seeded
    /// and UI-added sources are indistinguishable. The id is added to <paramref name="taken"/>.
    /// </summary>
    private static string GenerateId(string prefix, HashSet<string> taken)
    {
        // 4 hex = 65536 ids/pool; collisions rare, but loop defensively rather than duplicate.
        while (true)
        {
            var id = $"{prefix}-{Random.Shared.Next(0x10000):x4}";
            if (taken.Add(id))
            {
                return id;
            }
        }
    }

    /// <summary>
    /// First AVAILABLE entry's element name in <paramref name="list"/>'s hardware-first order, so
    /// this PREFERS HARDWARE (lists are nv*/qsv*/mf* before software). Safe per ADR-0048: the
    /// crash-isolated probe reports Available=true only after the element reached PAUSED in an
    /// isolated child. Null when none available — caller leaves the field empty, runnability gate
    /// keeps the RTSP factory idle.
    /// </summary>
    private static string? FirstAvailable(System.Collections.Generic.IReadOnlyList<EncoderEntry> list)
    {
        return list.FirstOrDefault(e => e.Available)?.Element;
    }
}
