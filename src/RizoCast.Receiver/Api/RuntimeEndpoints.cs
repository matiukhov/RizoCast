using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Receiver;
using RizoCast.Receiver.Runtime;
using RizoCast.Receiver.SourceProxy;

namespace RizoCast.Receiver.Api;

/// <summary>
/// Runtime control + status endpoints. <c>GET /api/runtime/status</c> is a read-only snapshot
/// from <see cref="IReceiverRuntimeStateProvider"/>; <c>POST /api/runtime/start|stop|restart</c>
/// delegate to <see cref="ReceiverRuntimeOrchestrator"/>.
/// </summary>
internal static class RuntimeEndpoints
{
    public static RouteGroupBuilder MapRuntime(this RouteGroupBuilder group)
    {
        group.MapGet("/status", GetStatus);
        group.MapPost("/start", Start);
        group.MapPost("/stop", Stop);
        group.MapPost("/restart", Restart);
        return group;
    }

    private static IResult GetStatus(IReceiverRuntimeStateProvider runtime) =>
        Results.Json(runtime.Current, RizoCastJsonContext.Default.ReceiverRuntimeStatus, statusCode: 200);

    /// <summary>
    /// Drive the orchestrator's StartAsync. 202 + <c>{"state":"running"}</c> on success;
    /// typed Receiver runtime exceptions map to their canonical HTTP status/error code.
    /// 499 (client-closed-request) when the operator cancels mid-start.
    /// </summary>
    private static async Task<IResult> Start(
        RuntimeStartRequest request,
        ReceiverRuntimeOrchestrator orch,
        ILogger<ReceiverRuntimeOrchestrator> logger,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.DeviceName))
        {
            return ErrorResults.Json(ErrorCodes.DeviceNameRequired,
                "POST /api/runtime/start requires a non-empty 'deviceName'.", statusCode: 400);
        }
        try
        {
            await orch.StartAsync(request.DeviceName, cancellationToken).ConfigureAwait(false);
            return Results.Json(new { state = "running" }, statusCode: 202);
        }
        catch (ReceiverAlreadyRunningException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (DeviceNotFoundException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 404);
        }
        catch (DeviceNotRunnableException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (NoUsableBranchException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (RecordingRootMissingException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (DashRootMissingException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (ReceiverInvalidTransitionException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (BranchStartupTimeoutException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 500);
        }
        catch (SourceUnreachableException ex)
        {
            return ErrorResults.Json(ErrorCodes.SourceUnreachable, ex.Message, statusCode: 502);
        }
        catch (HttpRequestException ex)
        {
            return ErrorResults.Json(ErrorCodes.SourceRuntimeFailed, ex.Message, statusCode: 502);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "runtime/start: unexpected failure");
            return ErrorResults.Json(ErrorCodes.InternalError, $"{ex.GetType().Name}: {ex.Message}", statusCode: 500);
        }
    }

    private static async Task<IResult> Stop(
        ReceiverRuntimeOrchestrator orch,
        ILogger<ReceiverRuntimeOrchestrator> logger,
        CancellationToken cancellationToken)
    {
        try
        {
            await orch.StopAsync(cancellationToken).ConfigureAwait(false);
            return Results.Json(new { state = "idle" }, statusCode: 202);
        }
        catch (ReceiverInvalidTransitionException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "runtime/stop: unexpected failure");
            return ErrorResults.Json(ErrorCodes.InternalError, $"{ex.GetType().Name}: {ex.Message}", statusCode: 500);
        }
    }

    private static async Task<IResult> Restart(
        RuntimeStartRequest request,
        ReceiverRuntimeOrchestrator orch,
        ILogger<ReceiverRuntimeOrchestrator> logger,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.DeviceName))
        {
            return ErrorResults.Json(ErrorCodes.DeviceNameRequired,
                "POST /api/runtime/restart requires a non-empty 'deviceName'.", statusCode: 400);
        }
        try
        {
            await orch.RestartAsync(request.DeviceName, cancellationToken).ConfigureAwait(false);
            return Results.Json(new { state = "running" }, statusCode: 202);
        }
        catch (ReceiverAlreadyRunningException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (DeviceNotFoundException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 404);
        }
        catch (DeviceNotRunnableException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (NoUsableBranchException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (RecordingRootMissingException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (DashRootMissingException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (ReceiverInvalidTransitionException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 409);
        }
        catch (BranchStartupTimeoutException ex)
        {
            return ErrorResults.Json(ex.ErrorCode, ex.Message, statusCode: 500);
        }
        catch (SourceUnreachableException ex)
        {
            return ErrorResults.Json(ErrorCodes.SourceUnreachable, ex.Message, statusCode: 502);
        }
        catch (HttpRequestException ex)
        {
            return ErrorResults.Json(ErrorCodes.SourceRuntimeFailed, ex.Message, statusCode: 502);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "runtime/restart: unexpected failure");
            return ErrorResults.Json(ErrorCodes.InternalError, $"{ex.GetType().Name}: {ex.Message}", statusCode: 500);
        }
    }
}
