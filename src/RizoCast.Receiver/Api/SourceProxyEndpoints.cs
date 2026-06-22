using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Source;
using RizoCast.Receiver.SourceProxy;

namespace RizoCast.Receiver.Api;

/// <summary>
/// Typed proxy of Source's <c>/api/*</c> under <c>/api/source/*</c>. Per CLAUDE.md
/// "Browser-facing surface only on Receiver": the WebClient never calls Source directly —
/// every cross-process call routes through here, keeping typed marshalling end-to-end and
/// cross-origin rules simple.
/// <b>Failure mapping:</b> <see cref="SourceUnreachableException"/> → 502
/// <see cref="ErrorCodes.SourceUnreachable"/>; 4xx from Source bubble as
/// <see cref="HttpRequestException"/> and re-emit with the same status (a Source 409
/// <c>config_write_locked</c> surfaces as a Receiver 409); anything else → 500
/// <see cref="ErrorCodes.InternalError"/>.
/// </summary>
internal static partial class SourceProxyEndpoints
{
    public static RouteGroupBuilder MapSourceProxy(this RouteGroupBuilder source)
    {
        ArgumentNullException.ThrowIfNull(source);

        source.MapGet("/config", GetConfig);
        source.MapPut("/config", PutConfig);
        source.MapGet("/runtime/status", GetRuntimeStatus);
        source.MapGet("/capture/catalog", GetCatalog);
        source.MapGet("/devices", GetDevices);
        source.MapPost("/runtime/start", StartRuntime);
        source.MapPost("/runtime/stop", StopRuntime);
        source.MapPost("/runtime/restart", RestartRuntime);
        source.MapPost("/capture/reprobe", Reprobe);

        return source;
    }

    private static async Task<IResult> GetConfig(SourceApiProxyClient proxy, CancellationToken ct)
    {
        try
        {
            var cfg = await proxy.GetConfigAsync(ct).ConfigureAwait(false);
            return Results.Json(cfg, RizoCastJsonContext.Default.SourceConfig);
        }
        catch (SourceUnreachableException ex)
        {
            return ErrorResults.Json(ErrorCodes.SourceUnreachable, ex.Message, StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException ex)
        {
            return ForwardStatus(ex);
        }
    }

    private static async Task<IResult> PutConfig(
        SourceConfig body,
        SourceApiProxyClient proxy,
        CancellationToken ct)
    {
        try
        {
            await proxy.PutConfigAsync(body, ct).ConfigureAwait(false);
            return Results.Text("{}", "application/json", statusCode: 200);
        }
        catch (SourceUnreachableException ex)
        {
            return ErrorResults.Json(ErrorCodes.SourceUnreachable, ex.Message, StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException ex)
        {
            return ForwardStatus(ex);
        }
    }

    private static async Task<IResult> GetRuntimeStatus(SourceApiProxyClient proxy, CancellationToken ct)
    {
        try
        {
            var status = await proxy.GetRuntimeStatusAsync(ct).ConfigureAwait(false);
            return Results.Json(status, RizoCastJsonContext.Default.RuntimeStatus);
        }
        catch (SourceUnreachableException ex)
        {
            return ErrorResults.Json(ErrorCodes.SourceUnreachable, ex.Message, StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException ex)
        {
            return ForwardStatus(ex);
        }
    }

    private static async Task<IResult> GetCatalog(SourceApiProxyClient proxy, CancellationToken ct)
    {
        try
        {
            var catalog = await proxy.GetCatalogAsync(ct).ConfigureAwait(false);
            return Results.Json(catalog, RizoCastJsonContext.Default.CaptureCatalog);
        }
        catch (SourceUnreachableException ex)
        {
            return ErrorResults.Json(ErrorCodes.SourceUnreachable, ex.Message, StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException ex)
        {
            return ForwardStatus(ex);
        }
    }

    /// <summary>
    /// GET <c>/api/source/devices</c> → Source <c>GET /api/devices</c>. Forwards the virtual-device
    /// list (name + derived <c>/devices/&lt;name&gt;</c> mount + runnability) for the Settings
    /// mount-picker. Same failure contract as the other proxied GETs. Control-plane metadata,
    /// not media facts.
    /// </summary>
    private static async Task<IResult> GetDevices(SourceApiProxyClient proxy, CancellationToken ct)
    {
        try
        {
            var devices = await proxy.GetDevicesAsync(ct).ConfigureAwait(false);
            return Results.Json(devices, RizoCastJsonContext.Default.DeviceListResponse);
        }
        catch (SourceUnreachableException ex)
        {
            return ErrorResults.Json(ErrorCodes.SourceUnreachable, ex.Message, StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException ex)
        {
            return ForwardStatus(ex);
        }
    }

    private static Task<IResult> StartRuntime(SourceApiProxyClient proxy, CancellationToken ct) =>
        InvokeAsync(proxy.StartSourceRuntimeAsync, ct);

    private static Task<IResult> StopRuntime(SourceApiProxyClient proxy, CancellationToken ct) =>
        InvokeAsync(proxy.StopSourceRuntimeAsync, ct);

    private static Task<IResult> RestartRuntime(SourceApiProxyClient proxy, CancellationToken ct) =>
        InvokeAsync(proxy.RestartSourceRuntimeAsync, ct);

    private static Task<IResult> Reprobe(SourceApiProxyClient proxy, CancellationToken ct) =>
        InvokeAsync(proxy.ReprobeAsync, ct);

    /// <summary>
    /// Shared shim for fire-and-forget POST verbs (start/stop/restart/reprobe). Returns the
    /// same empty-object body as Source's runtime endpoints — proxy surface stays bit-identical.
    /// </summary>
    private static async Task<IResult> InvokeAsync(
        Func<CancellationToken, Task> proxyCall,
        CancellationToken ct)
    {
        try
        {
            await proxyCall(ct).ConfigureAwait(false);
            return Results.Text("{}", "application/json", statusCode: 200);
        }
        catch (SourceUnreachableException ex)
        {
            return ErrorResults.Json(ErrorCodes.SourceUnreachable, ex.Message, StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException ex)
        {
            return ForwardStatus(ex);
        }
    }

    /// <summary>
    /// Maps an <see cref="HttpRequestException"/> from Source to a Receiver response with the
    /// same status. The Source error body is not re-emitted; the Receiver emits a fresh
    /// ErrorResponse with a Receiver-owned code naming the failure category — one code set for
    /// the WebClient, not two.
    /// </summary>
    private static IResult ForwardStatus(HttpRequestException ex)
    {
        var status = ex.StatusCode is null ? StatusCodes.Status502BadGateway : (int)ex.StatusCode;
        // 5xx not already routed through SourceUnreachableException → catch-all internal_error.
        if (status >= 500)
        {
            return ErrorResults.Json(ErrorCodes.InternalError, ex.Message, status);
        }
        // 4xx → source_runtime_failed (runtime/start preflight rejections, config_write_locked,
        // encoder_unavailable, ...); the underlying Source cause shows via /api/source/runtime/status.
        return ErrorResults.Json(ErrorCodes.SourceRuntimeFailed, ex.Message, status);
    }
}
