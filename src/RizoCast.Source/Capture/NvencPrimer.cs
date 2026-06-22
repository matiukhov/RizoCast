using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Rtsp;
using RizoCast.Source.Config;

namespace RizoCast.Source.Capture;

/// <summary>
/// Closes the hybrid-laptop NVENC priming gap (ADR-0064, memory <c>nvenc-failed-to-open-session</c>).
/// On this class of GPU+driver (RTX 4070 Laptop, driver 610.62, bundled CUDA-12), the FIRST
/// <c>NvEncOpenEncodeSessionEx</c> in the host process fails (<c>NV_ENC_ERR_INVALID_VERSION</c> +
/// secondary <c>CUDA_ERROR_NO_DEVICE</c>, even though the CUDA context creates fine) UNLESS the host
/// has already run a full in-process hardware-detection pass. Controlled A/B 2026-06-20 isolated this:
/// a full detect primes (h264 streams, 0 errors), a cached-map fast-path does NOT (503 / 9 errors),
/// and — critically — an EXTERNAL probe process does NOT prime; only the host's own in-process
/// <c>RunFullAsync</c> does. The startup fast-path (fresh <c>hardware-map.json</c>) skips that pass,
/// so a configured nv* encoder fails its RTSP preroll and VLC sees "no media".
///
/// <para>
/// This service triggers a detection pass (<see cref="DetectionMode.Reprobe"/> — the proven primer)
/// at the moments nvenc is about to matter, guarded to run at most once per "need":
/// <list type="bullet">
///   <item><b>Proactive</b> (covers startup + runtime codec switch): on the first
///   <see cref="IHardwareDetectionService.CatalogUpdated"/> after the startup bootstrap, and on every
///   <see cref="ISourceConfigStore.ConfigChanged"/>, prime IFF the config selects an nv* video encoder
///   and the process is not yet primed.</item>
///   <item><b>Reactive / self-heal</b> (covers driver-state decay + any edge): <see cref="IEncoderRecoveryHook"/>
///   — when a device media pipeline reports an nvenc session-open failure on its bus, re-prime
///   (bypassing the primed flag, with a cooldown) so the client's next reconnect builds a working pipeline.</item>
/// </list>
/// </para>
///
/// <para>
/// HardwareDetectionService is itself single-flight; this service adds its own <c>_priming</c>/<c>_primed</c>
/// flags because the priming run fires <see cref="IHardwareDetectionService.CatalogUpdated"/> re-entrantly
/// (PublishCatalog fires the event before StartAsync returns), which would otherwise recurse into a
/// second prime. <b>Known cost:</b> on a cold first boot with NO map, the bootstrap already runs a full
/// detect (which primes), then CatalogUpdated triggers one more Reprobe here — a one-time double detect
/// (~+5 s). The common cached-map boot is a single full pass. The prime action is the full reprobe
/// (proven); whether a leaner in-host step (enumeration only) suffices is an open optimization.
/// </para>
/// </summary>
internal sealed class NvencPrimer : IHostedService, IEncoderRecoveryHook
{
    // Reactive re-prime cooldown. A failed preroll emits ~9 nvenc bus errors in well under a second;
    // the first schedules a prime, the rest must not stack more. The window also caps churn if a prime
    // does not actually help — the genuine error then keeps surfacing as before (graceful, not a loop).
    private static readonly TimeSpan ReprimeCooldown = TimeSpan.FromSeconds(30);

    // Busy-retry: the proactive prime is triggered by CatalogUpdated, which the startup bootstrap fires
    // from INSIDE its own detection run (PublishCatalog) while it still holds HardwareDetectionService's
    // single-flight gate — so the prime's own StartAsync throws HardwareDetectionBusyException for a brief
    // window. The cached-map fast-path publishes only once, so there is no later CatalogUpdated to retry
    // on; we must retry here. The in-flight bootstrap releases the gate within milliseconds, so a short
    // poll comfortably covers it while bounding total wait if some other detection is genuinely long.
    private static readonly TimeSpan BusyRetryDelay = TimeSpan.FromMilliseconds(500);
    private const int MaxBusyRetries = 60; // 60 × 500 ms = 30 s ceiling

    private static readonly EventId PrimeStartEvent = new(4320, "Nvenc-prime-start");
    private static readonly EventId PrimeDoneEvent = new(4321, "Nvenc-prime-done");
    private static readonly EventId PrimeFailedEvent = new(4322, "Nvenc-prime-failed");
    private static readonly EventId PrimeRecoverEvent = new(4323, "Nvenc-prime-recover");

    private readonly IHardwareDetectionService _detection;
    private readonly ISourceConfigStore _configStore;
    private readonly ILogger<NvencPrimer> _logger;

    // _gate serializes the actual detection call; _priming is the fast pre-gate flag that makes the
    // re-entrant CatalogUpdated (fired DURING the prime) and the bus-error burst no-ops without
    // queueing on the gate. _primed is set only after a successful prime this process lifetime.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _primed;
    private volatile bool _priming;
    private DateTimeOffset _lastPrimeAt = DateTimeOffset.MinValue;

    public NvencPrimer(
        IHardwareDetectionService detection,
        ISourceConfigStore configStore,
        ILogger<NvencPrimer> logger)
    {
        _detection = detection;
        _configStore = configStore;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // CatalogUpdated fires after the startup bootstrap detection (and after our own prime); the
        // first one is the "bootstrap done — decide whether to prime" signal. ConfigChanged covers a
        // runtime codec switch to nv* (operator save while idle). Subscribing here (host start) is
        // before any RTSP client can connect, so the proactive prime races ahead of the first preroll.
        _detection.CatalogUpdated += OnCatalogUpdated;
        _configStore.ConfigChanged += OnConfigChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _detection.CatalogUpdated -= OnCatalogUpdated;
        _configStore.ConfigChanged -= OnConfigChanged;
        return Task.CompletedTask;
    }

    private void OnCatalogUpdated(object? sender, CaptureCatalog catalog) => MaybeProactivePrime();

    private void OnConfigChanged(object? sender, SourceConfig config) => MaybeProactivePrime();

    private void MaybeProactivePrime()
    {
        // Cheap gate before scheduling: only prime when an nv* video encoder is configured and we have
        // not primed this process. The _priming check also short-circuits the CatalogUpdated the prime
        // itself fires re-entrantly, so this cannot recurse.
        if (_primed || _priming)
        {
            return;
        }
        if (!UsesHardwareNvenc(_configStore.Current))
        {
            return;
        }
        _ = PrimeAsync(force: false, reason: "proactive");
    }

    /// <inheritdoc />
    public void NotifyEncoderSessionFailed(string deviceLabel, string detail)
    {
        // Reactive self-heal entry (MediaCore bus watch → here). Non-blocking: log + fire-and-forget the
        // re-prime. force:true bypasses the primed flag so a decayed driver state re-primes; the cooldown
        // inside PrimeAsync absorbs the ~9-error burst from a single failed preroll.
        _logger.Log(LogLevel.Warning, PrimeRecoverEvent, exception: null,
            state: (deviceLabel, detail),
            formatter: (s, _) => $"nvenc session failure on media bus · device={s.Item1} — scheduling re-prime · detail={s.Item2}");
        _ = PrimeAsync(force: true, reason: "recover");
    }

    private async Task PrimeAsync(bool force, string reason)
    {
        // Fast pre-gate dedup. Without force, an already-primed process does nothing. _priming makes
        // both the re-entrant CatalogUpdated and the bus-error burst return WITHOUT touching the gate.
        if (!force && _primed)
        {
            return;
        }
        if (_priming)
        {
            return;
        }
        _priming = true;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!force && _primed)
            {
                return;
            }
            if (force && DateTimeOffset.UtcNow - _lastPrimeAt < ReprimeCooldown)
            {
                // A prime just ran; the failing client needs a few seconds to reconnect. Don't re-prime
                // on every stale error inside that window.
                return;
            }

            _logger.Log(LogLevel.Information, PrimeStartEvent, exception: null, state: reason,
                formatter: (r, _) => $"nvenc prime starting (reason={r}) — running full hardware detection to prime the encoder driver for this process");

            // The proven primer is the host's OWN full detection pass (DetectionMode.Reprobe →
            // RunFullAsync). An external probe process does NOT prime (A/B 2026-06-20), so this must be
            // the in-host detection, not a spawned child. Retry while another detection holds the
            // single-flight gate (the bootstrap that triggered us via CatalogUpdated, mostly) — it
            // releases within milliseconds and there is no later event to retry on.
            var ran = false;
            for (var attempt = 0; attempt <= MaxBusyRetries; attempt++)
            {
                try
                {
                    await _detection.StartAsync(DetectionMode.Reprobe, CancellationToken.None).ConfigureAwait(false);
                    ran = true;
                    break;
                }
                catch (HardwareDetectionBusyException)
                {
                    if (attempt == MaxBusyRetries)
                    {
                        break; // give up after the ceiling; leave _primed false so a later trigger retries
                    }
                    await Task.Delay(BusyRetryDelay).ConfigureAwait(false);
                }
            }

            if (!ran)
            {
                _logger.Log(LogLevel.Warning, PrimeFailedEvent, exception: null, state: 0,
                    formatter: (_, _) => "nvenc prime gave up — detection stayed busy past the retry ceiling; will retry on next trigger");
                return;
            }

            _primed = true;
            _lastPrimeAt = DateTimeOffset.UtcNow;
            _logger.Log(LogLevel.Information, PrimeDoneEvent, exception: null, state: 0,
                formatter: (_, _) => "nvenc prime done — encoder driver primed for this process");
        }
        catch (Exception ex)
        {
            _logger.Log(LogLevel.Warning, PrimeFailedEvent, exception: ex, state: 0,
                formatter: (_, _) => "nvenc prime failed — encoder may still fail its first session; a later trigger will retry");
        }
        finally
        {
            _priming = false;
            _gate.Release();
        }
    }

    /// <summary>
    /// True when the config selects an nv* (NVENC/CUDA) video encoder — the only encoders that hit the
    /// hybrid-laptop priming gap (qsv*/mf* use different driver paths and were not implicated). Over-
    /// approximates: it does not check that a device actually uses the codec, because an unnecessary
    /// prime is harmless while a missed one is a 503. Audio encoders are software-only (never nv*).
    /// </summary>
    private static bool UsesHardwareNvenc(SourceConfig cfg)
        => StartsWithNv(cfg.Encoder.H264.Element) || StartsWithNv(cfg.Encoder.Av1.Element);

    private static bool StartsWithNv(string? element)
        => !string.IsNullOrEmpty(element) && element.StartsWith("nv", StringComparison.OrdinalIgnoreCase);
}
