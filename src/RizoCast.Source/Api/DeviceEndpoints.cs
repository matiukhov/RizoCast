using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Pipeline;
using RizoCast.MediaCore.Source.Preview;
using RizoCast.Source.Capture;
using RizoCast.Source.Config;

namespace RizoCast.Source.Api;

/// <summary>
/// Handlers for <c>/api/sources</c> and <c>/api/devices</c> (ADR-0042/0044). Pool/device listing
/// is a read-only projection (authoring is full-document <c>PUT /api/config</c>, ADR-0010). The
/// group also carries the DEVICE-SCOPED diagnostics surface (ADR-0057 (d)):
/// <list type="bullet">
///   <item><description><c>GET /api/devices/{name}/preview</c> — MJPEG of the composited PROCESSED
///   device output (post-blur/overlay, pre-encode; ADR-0021 multipart mechanics);</description></item>
///   <item><description><c>GET /api/devices/{name}/levels</c> — passive snapshot of the device's
///   concatenated audio levels, after voice-anon/burst.</description></item>
/// </list>
/// <see href="../../../docs/api.md">api.md §Sources &amp; Devices</see>.
/// </summary>
internal static class DeviceEndpoints
{
    /// <summary>Maps <c>GET /api/sources</c> + the per-video-source raw preview (ADR-0069).</summary>
    public static RouteGroupBuilder MapSources(this RouteGroupBuilder group)
    {
        group.MapGet("/", GetSources);
        // Per-source RAW preview (ADR-0069): the source's signal BEFORE device composition/processing,
        // for verifying a camera is alive/framed. Shared-fanout — works whether or not a device already
        // mounts the source (it's just another RawFanout reader; ADR-0011/0042/0043).
        group.MapGet("/{sourceId}/preview", StreamSourcePreview);
        return group;
    }

    /// <summary>Maps <c>GET /api/devices</c> + the per-device preview/levels diagnostics (ADR-0057 (d)).</summary>
    public static RouteGroupBuilder MapDevices(this RouteGroupBuilder group)
    {
        group.MapGet("/", GetDevices);
        group.MapGet("/{name}/preview", StreamDevicePreview);
        group.MapGet("/{name}/levels", GetDeviceLevels);
        return group;
    }

    /// <summary>Returns both configured pools (ADR-0057 (a) split-pool envelope).</summary>
    // Through ISourcePoolRegistry (not the store) to stay a pure pool projection; GetDevices reads
    // the full store because device runnability resolves source ids against the pools.
    private static IResult GetSources(ISourcePoolRegistry pool)
    {
        return Results.Json(StateProjections.BuildSourceList(pool), RizoCastJsonContext.Default.SourceListResponse, statusCode: 200);
    }

    /// <summary>
    /// Returns the configured devices with derived mount path (<c>/devices/&lt;name&gt;</c>, ADR-0044)
    /// and runnability verdict (the runtime gate, not save-time validation; ADR-0010). Reads the full
    /// config because runnability resolves each cell/mic id against the pool.
    /// </summary>
    private static IResult GetDevices(ISourceConfigStore configStore)
    {
        var response = StateProjections.BuildDeviceList(configStore.Current);
        return Results.Json(response, RizoCastJsonContext.Default.DeviceListResponse, statusCode: 200);
    }

    // ── Device-scoped diagnostics (W10.9 I3, ADR-0057 (d)) ─────────────────────────────────────

    /// <summary>Resolve a route <paramref name="name"/> against the configured devices (first match — names are the mount key, ADR-0044).</summary>
    private static VirtualDevice? FindDevice(SourceConfig cfg, string name)
        => cfg.Devices.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.Ordinal));

    /// <summary>Canonical 404 for an unknown device name (mirrors the RTSP mount's 404-until-fixed posture).</summary>
    private static IResult DeviceNotFound(string name)
        => ErrorResults.Json(
            ErrorCodes.DeviceNotFound,
            $"No virtual device named '{name}' is configured.",
            statusCode: StatusCodes.Status404NotFound);

    /// <summary>409 <c>device_not_runnable</c> with runnability tokens in <c>details.missingFields</c>.</summary>
    private static IResult DeviceNotRunnable(string name, SubstreamRunnability runnability)
    {
        // Reflection serialization for the freeform details slice — see ErrorResults.JsonForRunnability.
        var details = JsonSerializer.SerializeToElement(new
        {
            device = name,
            missingFields = runnability.MissingFields,
        });
        return ErrorResults.Json(
            code: ErrorCodes.DeviceNotRunnable,
            message: $"Device '{name}' is not runnable — fix the listed fields (pool sources / encoder elements).",
            statusCode: StatusCodes.Status409Conflict,
            details: details);
    }

    /// <summary>
    /// <c>GET /api/devices/{name}/levels</c> — passive read of <see cref="DeviceLevelsSnapshotStore"/>.
    /// 404 unknown device; 409 <c>device_not_runnable</c> (gates on runnability, ADR-0057 (d));
    /// otherwise 200, where an idle device returns <c>{ "channels": [] }</c>. Labels are <c>chN</c> —
    /// device audio is an unpositioned concatenation (ADR-0057 (i)).
    /// </summary>
    private static IResult GetDeviceLevels(
        HttpContext ctx,
        string name,
        ISourceConfigStore configStore,
        DeviceLevelsSnapshotStore store)
    {
        var cfg = configStore.Current;
        var device = FindDevice(cfg, name);
        if (device is null)
        {
            return DeviceNotFound(name);
        }
        var runnability = cfg.CheckDeviceRunnability(device);
        if (!runnability.IsRunnable)
        {
            return DeviceNotRunnable(name, runnability);
        }

        var dto = StateProjections.BuildLevels(store.TryRead(name));
        ctx.Response.Headers.CacheControl = "no-store";
        return Results.Json(dto, RizoCastJsonContext.Default.DeviceLevelsResponse, statusCode: 200);
    }

    /// <summary>
    /// <c>GET /api/devices/{name}/preview</c> — MJPEG (<c>multipart/x-mixed-replace</c>, ADR-0021)
    /// of the device's composited PROCESSED output. The connection's lifetime IS the pipeline
    /// lifetime: opening builds a <see cref="DevicePreviewHost"/> (one <c>"compose"</c> refcount per
    /// distinct device source, by sourceId — a source already opened by a live RTSP client is NOT
    /// re-opened, ADR-0011/0042); closing disposes it → NULL → release → 15 s grace per source.
    /// Force-close: <c>runtime/stop</c> and config change call
    /// <see cref="PreviewConnectionRegistry.CancelAllAsync"/>, firing each per-connection CTS.
    /// </summary>
    private static async Task StreamDevicePreview(
        HttpContext ctx,
        string name,
        ISourceConfigStore configStore,
        DevicePreviewFactory previewFactory,
        PreviewConnectionRegistry connections,
        IHostApplicationLifetime appLifetime,
        ILogger<DevicePreviewFactory> logger)
    {
        var cfg = configStore.Current;
        var device = FindDevice(cfg, name);
        if (device is null)
        {
            await DeviceNotFound(name).ExecuteAsync(ctx).ConfigureAwait(false);
            return;
        }
        // Same gate the RTSP mount applies (ADR-0044 §5 / ADR-0057 (d)): a non-runnable device
        // cannot composite — 409 with the missing-field tokens so the UI highlights the cause.
        var runnability = cfg.CheckDeviceRunnability(device);
        if (!runnability.IsRunnable)
        {
            await DeviceNotRunnable(name, runnability).ExecuteAsync(ctx).ConfigureAwait(false);
            return;
        }
        // Audio-only device (0 video, valid iff ≥1 audio — ADR-0058): no video canvas, so no MJPEG
        // preview. Fail fast with a precise code rather than build a host with no jpeg appsink.
        // Defensive — the UI uses the levels-only modal for audio-only devices, never this.
        if (device.VideoSourceIds.Count == 0)
        {
            await ErrorResults.Json(
                    ErrorCodes.DeviceVideoAbsent,
                    $"Device '{name}' is audio-only (no video sources) — it has no video preview; poll /api/devices/{name}/levels instead.",
                    statusCode: StatusCodes.Status409Conflict)
                .ExecuteAsync(ctx).ConfigureAwait(false);
            return;
        }

        await RunPreviewAsync(ctx, cfg, device, label: name, previewFactory, connections, appLifetime, logger)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// <c>GET /api/sources/{sourceId}/preview</c> — MJPEG of a single video pool source's RAW signal
    /// (ADR-0069), BEFORE device composition/processing. Implemented by synthesising an EPHEMERAL
    /// single-cell <see cref="VirtualDevice"/> (the source as quadrant 0, no audio, no processing) and
    /// running it through the SAME <see cref="DevicePreviewHost"/> path as a device preview — a one-cell
    /// compositor + jpegenc. Because that host acquires the source by <c>sourceId</c> through the shared
    /// refcount (ADR-0011/0042), the preview attaches to the source's existing <see cref="RawFanout"/>
    /// when a device already mounts it (no second hardware open, no RTSP rejection) and opens the producer
    /// on demand when idle (released to the 15 s grace on disconnect).
    /// </summary>
    private static async Task StreamSourcePreview(
        HttpContext ctx,
        string sourceId,
        ISourceConfigStore configStore,
        DevicePreviewFactory previewFactory,
        PreviewConnectionRegistry connections,
        IHostApplicationLifetime appLifetime,
        ILogger<DevicePreviewFactory> logger)
    {
        var cfg = configStore.Current;
        var source = cfg.VideoSources.FirstOrDefault(s => string.Equals(s.Id, sourceId, StringComparison.Ordinal));
        if (source is null)
        {
            // Reuse view_source_unresolved (the canonical "this source id doesn't resolve in its pool"
            // code) at 404 — the route addresses a video pool source, audio sources have no raw video.
            await ErrorResults.Json(
                    ErrorCodes.ViewSourceUnresolved,
                    $"No video source with id '{sourceId}' is configured.",
                    statusCode: StatusCodes.Status404NotFound)
                .ExecuteAsync(ctx).ConfigureAwait(false);
            return;
        }
        // Same fail-fast gate the device mount applies per cell (ADR-0010): an incompletely-configured
        // source (missing deviceId/format/url) can't open — 409 with the missing-field tokens.
        var runnability = source.CheckVideoSourceRunnability();
        if (!runnability.IsRunnable)
        {
            var details = JsonSerializer.SerializeToElement(new { source = sourceId, missingFields = runnability.MissingFields });
            await ErrorResults.Json(
                    ErrorCodes.DeviceNotRunnable,
                    $"Video source '{sourceId}' is not runnable — complete its capture config.",
                    statusCode: StatusCodes.Status409Conflict,
                    details: details)
                .ExecuteAsync(ctx).ConfigureAwait(false);
            return;
        }

        await RunPreviewAsync(ctx, cfg, EphemeralSourcePreviewDevice(sourceId), label: $"source:{sourceId}",
                previewFactory, connections, appLifetime, logger)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Build the throwaway single-cell <see cref="VirtualDevice"/> that backs a per-source preview
    /// (ADR-0069). One video source as quadrant 0, no audio, no processing, terminating in
    /// <c>jpegenc</c> — so the per-device <see cref="DeviceVideoSettings.Codec"/>/<see cref="DeviceAudioSettings"/>
    /// are never read by <see cref="DeviceLaunchBuilder.BuildForPreview"/> (placeholder values). Only
    /// <see cref="DeviceOutput"/> (the preview canvas the source scales into) and
    /// <see cref="DeviceVideoSettings.FrameRateFps"/> matter; a fixed 640×360@15 keeps the diagnostic
    /// cheap. The name is never mounted (preview hosts build a standalone pipeline, not an RTSP mount).
    /// </summary>
    private static VirtualDevice EphemeralSourcePreviewDevice(string sourceId) => new()
    {
        Name = $"__source-preview-{sourceId}",
        VideoSourceIds = new[] { sourceId },
        AudioSourceIds = Array.Empty<string>(),
        // Placeholders — the preview launch terminates in jpegenc, so no encoder settings are consulted.
        Video = new DeviceVideoSettings { Codec = DeviceVideoCodec.H264, BitrateKbps = 2000, FrameRateFps = 15, GopSeconds = 1.6 },
        Audio = new DeviceAudioSettings { Codec = DeviceAudioCodec.Aac, BitrateKbps = 128, SampleRate = 48000 },
        Output = new DeviceOutput { Width = 640, Height = 360 },
        Processing = null,
    };

    /// <summary>
    /// Shared MJPEG streaming engine for both the device-scoped (<see cref="StreamDevicePreview"/>) and
    /// source-scoped (<see cref="StreamSourcePreview"/>) preview endpoints: create the per-connection
    /// <see cref="DevicePreviewHost"/>, start it, stream <c>multipart/x-mixed-replace</c> frames until the
    /// client disconnects or the pipeline faults, and tear the host down (releasing source acquires to the
    /// 15 s grace, ADR-0011). <paramref name="label"/> is the device name or <c>source:&lt;id&gt;</c> for logs.
    /// </summary>
    private static async Task RunPreviewAsync(
        HttpContext ctx,
        SourceConfig cfg,
        VirtualDevice device,
        string label,
        DevicePreviewFactory previewFactory,
        PreviewConnectionRegistry connections,
        IHostApplicationLifetime appLifetime,
        ILogger logger)
    {
        var connectionId = Guid.NewGuid().ToString("n");

        // Link client-aborted AND ApplicationStopping (Ctrl+C / SCM stop) so shutdown drops the
        // stream deterministically without waiting for ShutdownTimeout — same fix as the state-ws.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(
            ctx.RequestAborted,
            appLifetime.ApplicationStopping);
        using var registration = connections.Register(connectionId, cts);

        DevicePreviewHost? preview = null;
        try
        {
            preview = previewFactory.Create(cfg, device);
            // Bounded: per-source producer opens are individually time-budgeted (state-change +
            // first-buffer waits); worst case a few × ~20 s on marginal hardware.
            await preview.StartAsync(cts.Token).ConfigureAwait(false);

            await MjpegPreview.PumpAsync(ctx, preview.Frames, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal: client navigated away / closed tab / operator hit runtime/stop.
        }
        catch (IOException ex)
        {
            // Socket died mid-write; same outcome as cancellation, info-level so tab closes
            // don't pollute the log.
            logger.LogInformation(ex, "preview client write failed (likely disconnect) · target={Target} connectionId={ConnectionId}", label, connectionId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "preview failed · target={Target} connectionId={ConnectionId}", label, connectionId);
            if (!ctx.Response.HasStarted)
            {
                ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                ctx.Response.ContentType = "text/plain; charset=utf-8";
                await ctx.Response.WriteAsync($"Preview unavailable: {ex.Message}", CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            if (preview is not null)
            {
                try
                {
                    // NULL → dispose → release compose handles (15 s grace per source, ADR-0011).
                    await preview.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "preview dispose failed · target={Target} connectionId={ConnectionId}", label, connectionId);
                }
            }
        }
    }

}
