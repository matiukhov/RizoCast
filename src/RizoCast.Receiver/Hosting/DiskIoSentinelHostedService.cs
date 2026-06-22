using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace RizoCast.Receiver.Hosting;

/// <summary>
/// Diagnostic-only background probe. Every <see cref="ProbeIntervalMs"/> writes 4 KB into
/// <c>&lt;wwwroot&gt;/dash/.sentinel.tmp</c> with explicit Flush+Dispose, timing
/// open+write+flush+close.
///
/// <para>
/// <b>Purpose.</b> Independent baseline for the same volume + directory tree <c>DashBranch</c>
/// writes CMAF segments into, to distinguish a global OS/FS/AV volume stall from a
/// DashBranch-write-path-specific stall. The sentinel always Flushes (DashBranch no longer
/// flushes per-chunk), so an FS stall fires both signals; a DashBranch-only stall fires only
/// its probes — that diff is the diagnostic.
/// </para>
///
/// <para>
/// <b>Hot path.</b> ~4 KB per 5 s ≈ 1 KB/s — negligible vs. the LL-DASH session's ≈ 250 KB/s.
/// Lives in <c>RizoCast.Receiver</c> (not MediaCore): host-level observability with no media-
/// plane dependency. Event IDs 7700–7702 (separate from the 7600 LL-DASH range so log filters
/// can isolate sentinel from DashBranch).
/// </para>
/// </summary>
internal sealed class DiskIoSentinelHostedService : BackgroundService
{
    private static readonly EventId SentinelStartedEvent = new(7700, "Sentinel-started");
    private static readonly EventId SentinelSlowEvent = new(7701, "Sentinel-slow");
    private static readonly EventId SentinelStallEvent = new(7702, "Sentinel-stall");

    /// <summary>Cadence between probes. 5 s is dense enough to catch a multi-second FS stall, sparse enough to be invisible at steady state.</summary>
    private const int ProbeIntervalMs = 5_000;
    /// <summary>Warning threshold for a single write+flush — matches DashBranch's <c>WriteSlowThresholdMs</c> to make cross-correlation by log timestamps trivial.</summary>
    private const int SlowThresholdMs = 50;
    /// <summary>Error threshold — anything past this is a candidate root cause for a multi-second FS stall.</summary>
    private const int StallThresholdMs = 1_000;
    /// <summary>4 KB matches the NTFS cluster size on a typical SSD format — single-sector write best-case.</summary>
    private const int ProbePayloadBytes = 4 * 1024;

    private readonly ILogger<DiskIoSentinelHostedService> _logger;
    private readonly byte[] _payload;
    private string? _sentinelPath;

    public DiskIoSentinelHostedService(ILogger<DiskIoSentinelHostedService> logger)
    {
        _logger = logger;
        // Recognisable byte pattern (0xA5) so a hex viewer can confirm the file is the
        // sentinel rather than truncated DASH output.
        _payload = new byte[ProbePayloadBytes];
        Array.Fill(_payload, (byte)0xA5);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Probe the same directory DashBranch writes segments into (see
        // DashStreamEndpoints.GetWwwrootDashRoot). NTFS metadata contention is per-directory,
        // not just per-volume, so the sentinel must share the exact filesystem object.
        var dashRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "wwwroot", "dash"));
        try
        {
            Directory.CreateDirectory(dashRoot);
        }
        catch (Exception ex)
        {
            // If we can't even create the dash root the receiver is beyond what the sentinel
            // can diagnose — log and exit cleanly rather than crash the host.
            _logger.LogWarning(ex, "disk-sentinel-init-failed · dashRoot={Root} — sentinel disabled for this session", dashRoot);
            return;
        }

        _sentinelPath = Path.Combine(dashRoot, ".sentinel.tmp");
        _logger.Log(LogLevel.Information, SentinelStartedEvent,
            exception: null,
            state: (_sentinelPath, ProbeIntervalMs, ProbePayloadBytes),
            formatter: (s, _) => $"disk-sentinel-started · path={s.Item1} intervalMs={s.Item2} payloadBytes={s.Item3}");

        // PeriodicTimer: fixed-cadence pattern that self-clamps drift (no Task.Delay
        // accumulation) and releases promptly on cancellation.
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(ProbeIntervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                ProbeOnce();
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown path — host is stopping.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        // Best-effort cleanup. Failure is harmless — the next session's FileMode.Create
        // truncates it anyway.
        if (_sentinelPath is not null)
        {
            try { File.Delete(_sentinelPath); } catch { /* swallow */ }
        }
    }

    private void ProbeOnce()
    {
        if (_sentinelPath is null) return;
        var start = Stopwatch.GetTimestamp();
        try
        {
            // FileShare.None matches DashBranch's exclusive segment write — same sharing-mode
            // pressure on the kernel.
            using (var fs = new FileStream(_sentinelPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: ProbePayloadBytes))
            {
                fs.Write(_payload, 0, _payload.Length);
                fs.Flush();
            }
        }
        catch (Exception ex)
        {
            // A failure here is itself a signal (volume in a bad state). Log; don't re-throw
            // (would crash the host).
            _logger.LogWarning(ex, "disk-sentinel-write-failed · path={Path}", _sentinelPath);
            return;
        }

        var elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (elapsedMs >= StallThresholdMs)
        {
            _logger.Log(LogLevel.Error, SentinelStallEvent,
                exception: null,
                state: (elapsedMs, ProbePayloadBytes),
                formatter: (s, _) => $"disk-sentinel-stall · ms={s.Item1:F1} bytes={s.Item2}");
        }
        else if (elapsedMs >= SlowThresholdMs)
        {
            _logger.Log(LogLevel.Warning, SentinelSlowEvent,
                exception: null,
                state: (elapsedMs, ProbePayloadBytes),
                formatter: (s, _) => $"disk-sentinel-slow · ms={s.Item1:F1} bytes={s.Item2}");
        }
    }
}
