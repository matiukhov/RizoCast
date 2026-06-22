using System.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Lifecycle;
using RizoCast.MediaCore.Source.Pipeline;
using RizoCast.MediaCore.Source.Preview;
using RizoCast.MediaCore.Source.Rtsp;
using RizoCast.Source.Capture;
using RizoCast.Source.Config;

namespace RizoCast.Source.Api;

/// <summary>
/// HTTP handlers for the <c>/api/capture</c> group
/// (<see href="../../../docs/api.md#capture--hardware">api.md §Capture &amp; Hardware</see>):
/// passive catalog/monitors/status plus detection reprobe/rebuild/status.
/// </summary>
internal static class CaptureEndpoints
{
    public static RouteGroupBuilder MapCapture(this RouteGroupBuilder group)
    {
        group.MapGet("/catalog", GetCatalog);
        // Live desktop-monitor enumeration for the monitor picker (ADR-0040); not from cache — see GetMonitors.
        group.MapGet("/monitors", GetMonitors);
        group.MapPost("/reprobe", Reprobe);
        group.MapPost("/hardware-detection/rebuild", Rebuild);
        group.MapGet("/hardware-detection/status", GetDetectionStatus);
        group.MapGet("/status", GetStatus);
        // Device-scoped composed preview/levels live on /api/devices (ADR-0057 (d)). This is the RAW
        // catalog-HARDWARE preview (ADR-0069): a standalone capture→jpeg pipeline for a discovered video
        // device that is NOT (yet) a pool source — deviceId as a query param (mf:/ds: ids carry backslashes
        // and # that break a path segment). See StreamCatalogPreview.
        group.MapGet("/preview", StreamCatalogPreview);
        return group;
    }

    /// <summary>
    /// <c>GET /api/capture/preview?deviceId=&lt;id&gt;</c> — MJPEG of a discovered catalog VIDEO device's raw
    /// signal (ADR-0069), for verifying a camera before adding it to the pool. Resolves the device in the
    /// latest catalog, synthesises an ephemeral <see cref="VideoSourceKind.LocalCapture"/> source pinned to
    /// the device's first (highest-resolution) advertised format, and opens it DIRECTLY through
    /// <see cref="CatalogPreviewHost"/> (no refcount/fan-out — the device is not a shared pool source). A
    /// device that is already a live pool source fails to open a second time; the GStreamer error reaches
    /// the dialog (by convention the add-picker hides pooled hardware, so this targets not-yet-added devices).
    /// </summary>
    private static async System.Threading.Tasks.Task StreamCatalogPreview(
        HttpContext ctx,
        [Microsoft.AspNetCore.Mvc.FromQuery] string? deviceId,
        IServiceProvider services,
        CatalogPreviewFactory previewFactory,
        PreviewConnectionRegistry connections,
        IHostApplicationLifetime appLifetime,
        ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("RizoCast.Source.Api.CaptureEndpoints");

        if (string.IsNullOrWhiteSpace(deviceId))
        {
            await ErrorResults.Json(ErrorCodes.ViewSourceUnresolved, "Query parameter 'deviceId' is required.", statusCode: StatusCodes.Status400BadRequest)
                .ExecuteAsync(ctx).ConfigureAwait(false);
            return;
        }

        // Resolve against the latest detection catalog (same source GetCatalog serves). Empty when detection
        // never ran → device-not-found, never a fabricated source.
        var detection = (IHardwareDetectionService?)services.GetService(typeof(IHardwareDetectionService));
        var device = detection?.LatestCatalog?.Video.Devices
            .FirstOrDefault(d => string.Equals(d.Id, deviceId, System.StringComparison.Ordinal));
        if (device is null)
        {
            await ErrorResults.Json(ErrorCodes.ViewSourceUnresolved, $"No catalog video device with id '{deviceId}'.", statusCode: StatusCodes.Status404NotFound)
                .ExecuteAsync(ctx).ConfigureAwait(false);
            return;
        }
        if (device.Formats.Count == 0)
        {
            await ErrorResults.Json(ErrorCodes.DeviceNotRunnable, $"Catalog device '{deviceId}' advertises no formats — cannot preview.", statusCode: StatusCodes.Status409Conflict)
                .ExecuteAsync(ctx).ConfigureAwait(false);
            return;
        }

        // Highest-resolution format (catalog is sorted descending, HardwareMapSnapshot schema v2) — a
        // sensible diagnostic default; the preview scales it down to a fixed canvas anyway.
        var ephemeral = new VideoPoolSource
        {
            Id = "__catalog-preview",
            Name = device.DisplayName,
            Kind = VideoSourceKind.LocalCapture,
            DeviceId = device.Id,
            VideoFormat = device.Formats[0],
        };

        var connectionId = System.Guid.NewGuid().ToString("n");
        using var cts = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, appLifetime.ApplicationStopping);
        using var registration = connections.Register(connectionId, cts);

        CatalogPreviewHost? preview = null;
        try
        {
            preview = previewFactory.Create(ephemeral, label: $"catalog:{device.DisplayName}");
            await preview.StartAsync(cts.Token).ConfigureAwait(false);
            await MjpegPreview.PumpAsync(ctx, preview.Frames, cts.Token).ConfigureAwait(false);
        }
        catch (System.OperationCanceledException)
        {
            // Normal: client navigated away / closed tab / operator hit runtime/stop.
        }
        catch (System.IO.IOException ex)
        {
            logger.LogInformation(ex, "catalog-preview client write failed (likely disconnect) · deviceId={DeviceId} connectionId={ConnectionId}", deviceId, connectionId);
        }
        catch (System.Exception ex)
        {
            logger.LogError(ex, "catalog-preview failed · deviceId={DeviceId} connectionId={ConnectionId}", deviceId, connectionId);
            if (!ctx.Response.HasStarted)
            {
                ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                ctx.Response.ContentType = "text/plain; charset=utf-8";
                await ctx.Response.WriteAsync($"Catalog preview unavailable: {ex.Message}", System.Threading.CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            if (preview is not null)
            {
                try { await preview.DisposeAsync().ConfigureAwait(false); }
                catch (System.Exception ex) { logger.LogError(ex, "catalog-preview dispose failed · deviceId={DeviceId} connectionId={ConnectionId}", deviceId, connectionId); }
            }
        }
    }

    /// <summary>
    /// Returns the latest catalog snapshot, or an empty <c>revision: 0</c> placeholder when detection
    /// has never run — so the UI's revision-bumped cache invalidation fires only on a real detection.
    /// </summary>
    private static IResult GetCatalog(IServiceProvider services)
    {
        var detection = (IHardwareDetectionService?)services.GetService(typeof(IHardwareDetectionService));
        var catalog = detection?.LatestCatalog ?? StateProjections.EmptyCatalog();
        return Results.Json(catalog, RizoCastJsonContext.Default.CaptureCatalog, statusCode: 200);
    }

    /// <summary>
    /// LIVE desktop-monitor enumeration for the monitor picker (ADR-0040), calling
    /// <see cref="IDeviceEnumerator.EnumerateMonitorsAsync"/> directly — the display set is volatile
    /// (hotplug, resolution change), so it is NEVER served from the cached catalog. Best-effort: any
    /// failure is logged and returns an empty <see cref="CaptureCatalogMonitors"/> with HTTP 500.
    /// </summary>
    private static async System.Threading.Tasks.Task<IResult> GetMonitors(
        IServiceProvider services,
        System.Threading.CancellationToken cancellationToken)
    {
        var enumerator = services.GetRequiredService<IDeviceEnumerator>();
        try
        {
            var result = await enumerator.EnumerateMonitorsAsync(cancellationToken).ConfigureAwait(false);
            return Results.Json(result, RizoCastJsonContext.Default.CaptureCatalogMonitors, statusCode: 200);
        }
        catch (System.OperationCanceledException)
        {
            // Request aborted (navigated away mid-load) — not an enumeration failure; let ASP.NET
            // Core handle the cancellation rather than logging a warning or fabricating a 500.
            throw;
        }
        catch (System.Exception ex)
        {
            // Surface 500 with an empty list rather than an unhandled exception, so the picker
            // shows "no monitors" instead of a broken page.
            var logger = (Microsoft.Extensions.Logging.ILoggerFactory?)services.GetService(typeof(Microsoft.Extensions.Logging.ILoggerFactory));
            logger?.CreateLogger("RizoCast.Source.Api.CaptureEndpoints")
                .LogWarning(ex, "Desktop monitor enumeration failed; returning empty list");
            var empty = new CaptureCatalogMonitors { Devices = System.Array.Empty<DesktopMonitor>() };
            return Results.Json(empty, RizoCastJsonContext.Default.CaptureCatalogMonitors, statusCode: 500);
        }
    }

    private static async System.Threading.Tasks.Task<IResult> Reprobe(
        IServiceProvider services,
        System.Threading.CancellationToken cancellationToken) =>
        await StartDetectionAsync(services, DetectionMode.Reprobe, cancellationToken).ConfigureAwait(false);

    private static async System.Threading.Tasks.Task<IResult> Rebuild(
        IServiceProvider services,
        System.Threading.CancellationToken cancellationToken) =>
        await StartDetectionAsync(services, DetectionMode.Rebuild, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Fire-and-forget detection start. The 202 response shape mirrors api.md §POST
    /// /api/capture/reprobe — the UI polls <c>/hardware-detection/status</c> until idle.
    /// </summary>
    private static async System.Threading.Tasks.Task<IResult> StartDetectionAsync(
        IServiceProvider services,
        DetectionMode mode,
        System.Threading.CancellationToken cancellationToken)
    {
        var detection = services.GetRequiredService<IHardwareDetectionService>();

        try
        {
            // Fire-and-forget on a background continuation so the 202 returns immediately. The
            // detection service single-flight-gates itself: concurrent triggers throw busy on entry
            // (surfaced through the status endpoint, not this one).
            _ = System.Threading.Tasks.Task.Run(
                () => detection.StartAsync(mode, System.Threading.CancellationToken.None),
                cancellationToken);

            // 202 body as a literal to avoid reflection serialization and a single-use DTO.
            // detectionId is opaque; api.md defines no server-tracked detection-id yet.
            var detectionId = "det-" + System.Guid.NewGuid().ToString("N")[..8];
            var startedAt = System.DateTimeOffset.UtcNow.ToString("O");
            var body = "{\"detectionId\":\"" + detectionId + "\",\"startedAt\":\"" + startedAt + "\"}";
            return Results.Text(body, "application/json", statusCode: 202);
        }
        catch (HardwareDetectionBusyException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
    }

    private static IResult GetDetectionStatus(IServiceProvider services)
    {
        var detection = (IHardwareDetectionService?)services.GetService(typeof(IHardwareDetectionService));
        var status = detection?.GetStatus() ?? new HardwareDetectionStatus
        {
            // Placeholder when detection has never run: Idle, nothing in flight to report.
            State = HardwareDetectionStateValue.Idle,
            Mode = null,
            Progress = null,
            StartedAt = null,
            FinishedAt = null,
            LastError = null,
        };
        return Results.Json(status, RizoCastJsonContext.Default.HardwareDetectionStatus, statusCode: 200);
    }

    /// <summary>
    /// Capture status: open booleans reflect the real <see cref="ICaptureLifecycle"/> pipeline state;
    /// the full lifecycle snapshot (consumer breakdown, grace timer) is under
    /// <c>CaptureStatus.Lifecycle</c> (ADR-0011 §Server-side status).
    /// </summary>
    private static IResult GetStatus(ISourceConfigStore configStore, ICaptureLifecycle lifecycle, IRtspViewerCount viewers)
        => Results.Json(StateProjections.BuildCaptureStatus(configStore.Current, lifecycle.GetStatus(), viewers.ActiveClientCount), RizoCastJsonContext.Default.CaptureStatus, statusCode: 200);

}
