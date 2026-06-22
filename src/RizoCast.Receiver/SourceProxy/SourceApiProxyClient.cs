using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Polly.CircuitBreaker;
using Polly.Timeout;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Json;
using RizoCast.Contracts.Runtime;
using RizoCast.Contracts.Source;
using RizoCast.Receiver.Runtime;

namespace RizoCast.Receiver.SourceProxy;

/// <summary>
/// Typed HTTP client for Source's <c>/api/*</c> surface. Each method targets one endpoint
/// and returns the typed Contracts DTO; <see cref="Api.SourceProxyEndpoints"/> re-serializes
/// it to the WebClient via the same source-gen context, preserving the typed contract
/// end-to-end (no YARP byte-stream pass-through).
///
/// <para>
/// <b>Failure model.</b> Network failures (DNS, TCP, TLS, timeout) and 5xx map to
/// <see cref="SourceUnreachableException"/>. 4xx bubble up as <see cref="HttpRequestException"/>
/// with status attached — callers decide to forward verbatim or wrap.
/// </para>
///
/// <para>
/// <b>Resilience.</b> <c>AddStandardResilienceHandler</c> with retries disabled
/// (<c>MaxRetryAttempts = 1</c>) per ADR-0003 fail-fast; per-attempt timeout 5 s, total 6 s.
/// </para>
///
/// <para>
/// <b>Side-effect.</b> Each method flips <see cref="ReceiverRuntimeState"/>'s
/// <see cref="RizoCast.Contracts.Receiver.SourceLinkStatus"/> <c>Reachable=true</c> on
/// success. Failure does NOT auto-flip <c>Reachable=false</c> here — transient blips
/// shouldn't flap status; the W2.4 runtime orchestrator owns the canonical "unreachable"
/// update.
/// </para>
/// </summary>
public sealed class SourceApiProxyClient
{
    private static readonly EventId CallEvent = new(4101, nameof(SourceApiProxyClient));
    private static readonly EventId CallFailedEvent = new(4102, nameof(SourceApiProxyClient) + "-failed");

    private readonly HttpClient _http;
    private readonly ReceiverRuntimeState _runtimeState;
    private readonly ILogger<SourceApiProxyClient> _logger;

    public SourceApiProxyClient(
        HttpClient http,
        ReceiverRuntimeState runtimeState,
        ILogger<SourceApiProxyClient> logger)
    {
        _http = http;
        _runtimeState = runtimeState;
        _logger = logger;
    }

    /// <summary>
    /// GET Source's <c>/api/config</c>. Returns the Source-side <see cref="SourceConfig"/>
    /// DTO verbatim. The Receiver does not cache this — every call hits Source.
    /// </summary>
    /// <exception cref="SourceUnreachableException">Network failure, timeout, circuit-broken, or Source 5xx.</exception>
    public async Task<SourceConfig> GetConfigAsync(CancellationToken cancellationToken)
    {
        return await GetTypedAsync("api/config", RizoCastJsonContext.Default.SourceConfig, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>PUT Source's <c>/api/config</c>. Forwards an operator-supplied <see cref="SourceConfig"/> from the WebClient. Surfaces Source's 409 <c>config_write_locked</c> via <see cref="HttpRequestException.StatusCode"/>.</summary>
    public async Task PutConfigAsync(SourceConfig body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        try
        {
            using var response = await _http.PutAsJsonAsync(
                "api/config",
                body,
                RizoCastJsonContext.Default.SourceConfig,
                cancellationToken).ConfigureAwait(false);
            await EnsureSuccessOrThrowAsync(response, cancellationToken).ConfigureAwait(false);
            NoteReachable();
        }
        catch (HttpRequestException ex) when (IsNetworkFailure(ex))
        {
            throw MapNetworkFailure(ex);
        }
        catch (TimeoutRejectedException ex)
        {
            throw new SourceUnreachableException("Source request timed out (resilience pipeline).", ex);
        }
        catch (BrokenCircuitException ex)
        {
            throw new SourceUnreachableException("Source circuit-breaker open.", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SourceUnreachableException("Source request timed out.", ex);
        }
    }

    /// <summary>GET Source's <c>/api/runtime/status</c>. Returns Source's <see cref="RuntimeStatus"/> snapshot.</summary>
    public Task<RuntimeStatus> GetRuntimeStatusAsync(CancellationToken cancellationToken) =>
        GetTypedAsync("api/runtime/status", RizoCastJsonContext.Default.RuntimeStatus, cancellationToken);

    /// <summary>GET Source's <c>/api/capture/catalog</c>. Returns the hardware catalog so the WebClient mirror page can render Source devices without a direct cross-origin call.</summary>
    public Task<CaptureCatalog> GetCatalogAsync(CancellationToken cancellationToken) =>
        GetTypedAsync("api/capture/catalog", RizoCastJsonContext.Default.CaptureCatalog, cancellationToken);

    /// <summary>
    /// GET Source's <c>/api/devices</c>. Returns configured virtual devices with derived
    /// mount path (<c>/devices/&lt;name&gt;</c>, ADR-0044) + runnability so the WebClient
    /// Settings picker can list mounts. Control-plane metadata, NOT media facts (CLAUDE.md
    /// §Control vs media plane). Passive on Source (reads config; no runtime needed).
    /// </summary>
    public Task<DeviceListResponse> GetDevicesAsync(CancellationToken cancellationToken) =>
        GetTypedAsync("api/devices", RizoCastJsonContext.Default.DeviceListResponse, cancellationToken);

    /// <summary>POST Source's <c>/api/runtime/start</c>. Fire-and-forget triggers Source to enter <c>starting</c>; status polling is the operator's loop (no body returned).</summary>
    public Task StartSourceRuntimeAsync(CancellationToken cancellationToken) =>
        PostEmptyAsync("api/runtime/start", cancellationToken);

    /// <summary>POST Source's <c>/api/runtime/stop</c>.</summary>
    public Task StopSourceRuntimeAsync(CancellationToken cancellationToken) =>
        PostEmptyAsync("api/runtime/stop", cancellationToken);

    /// <summary>POST Source's <c>/api/runtime/restart</c>.</summary>
    public Task RestartSourceRuntimeAsync(CancellationToken cancellationToken) =>
        PostEmptyAsync("api/runtime/restart", cancellationToken);

    /// <summary>POST Source's <c>/api/capture/reprobe</c>. Triggers Source's hardware detection rerun.</summary>
    public Task ReprobeAsync(CancellationToken cancellationToken) =>
        PostEmptyAsync("api/capture/reprobe", cancellationToken);

    private async Task<T> GetTypedAsync<T>(
        string requestUri,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _http.GetFromJsonAsync(requestUri, typeInfo, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new SourceUnreachableException($"Source returned empty body for GET {requestUri}.");
            NoteReachable();
            return result;
        }
        catch (HttpRequestException ex) when (IsNetworkFailure(ex))
        {
            throw MapNetworkFailure(ex);
        }
        catch (TimeoutRejectedException ex)
        {
            throw new SourceUnreachableException($"Source request timed out (resilience pipeline) for GET {requestUri}.", ex);
        }
        catch (BrokenCircuitException ex)
        {
            throw new SourceUnreachableException($"Source circuit-breaker open for GET {requestUri}.", ex);
        }
        catch (JsonException ex)
        {
            // Malformed JSON ⇒ "Source unreachable" semantically — Source is unhealthy and
            // the operator's response is the same. Wrap to preserve the cause for the log.
            _logger.Log(LogLevel.Warning, CallFailedEvent, exception: ex,
                state: ex, formatter: (_, e) => $"Source returned malformed JSON: {e?.Message}");
            throw new SourceUnreachableException($"Source returned malformed JSON for GET {requestUri}.", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SourceUnreachableException($"Source request timed out for GET {requestUri}.", ex);
        }
    }

    private async Task PostEmptyAsync(string requestUri, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.PostAsync(requestUri, content: null, cancellationToken)
                .ConfigureAwait(false);
            await EnsureSuccessOrThrowAsync(response, cancellationToken).ConfigureAwait(false);
            NoteReachable();
        }
        catch (HttpRequestException ex) when (IsNetworkFailure(ex))
        {
            throw MapNetworkFailure(ex);
        }
        catch (TimeoutRejectedException ex)
        {
            throw new SourceUnreachableException($"Source request timed out (resilience pipeline) for POST {requestUri}.", ex);
        }
        catch (BrokenCircuitException ex)
        {
            throw new SourceUnreachableException($"Source circuit-breaker open for POST {requestUri}.", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SourceUnreachableException($"Source request timed out for POST {requestUri}.", ex);
        }
    }

    private static async Task EnsureSuccessOrThrowAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        // 5xx → Source-unreachable. 4xx → HttpRequestException with status attached so
        // the caller can forward verbatim.
        var status = (int)response.StatusCode;
        if (status >= 500)
        {
            var body = await TryReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
            throw new SourceUnreachableException($"Source returned {status} for {response.RequestMessage?.RequestUri}: {body}");
        }

        // 4xx: bubble up with the status so SourceProxyEndpoints can forward it; the proxy
        // handler reads StatusCode off the exception.
        var msg = await TryReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
        throw new HttpRequestException(
            $"Source returned {status} for {response.RequestMessage?.RequestUri}: {msg}",
            inner: null,
            statusCode: response.StatusCode);
    }

    private static async Task<string> TryReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// True for network failures mapped to <see cref="SourceUnreachableException"/>: a null
    /// StatusCode means no response was received (connection refused, DNS, TLS, socket reset).
    /// 5xx (status present) is handled in <see cref="EnsureSuccessOrThrowAsync"/>, which needs
    /// the response body.
    /// </summary>
    private static bool IsNetworkFailure(HttpRequestException ex) => ex.StatusCode is null;

    private static SourceUnreachableException MapNetworkFailure(HttpRequestException ex) =>
        ex.StatusCode switch
        {
            null => new SourceUnreachableException("Source connection failed (connection refused or DNS error).", ex),
            HttpStatusCode s when (int)s >= 500 => new SourceUnreachableException($"Source returned {(int)s}.", ex),
            // Defensive default; IsNetworkFailure gates 4xx out so this arm is mostly unreachable.
            HttpStatusCode s => new SourceUnreachableException($"Source error: {(int)s}.", ex),
        };

    /// <summary>
    /// Stamp <see cref="RizoCast.Contracts.Receiver.SourceLinkStatus"/> after a successful
    /// call — every success is a freshness proof.
    /// </summary>
    private void NoteReachable()
    {
        var current = _runtimeState.Current;
        if (current.SourceLink.Reachable && current.SourceLink.LastReachableAt is not null)
        {
            // Already reachable + stamped — skip the write to avoid a StateChanged broadcast
            // on every proxy call; emit only on transitions.
            return;
        }

        var snapshot = current with
        {
            SourceLink = current.SourceLink with
            {
                Reachable = true,
                LastReachableAt = DateTimeOffset.UtcNow,
            },
        };
        _runtimeState.Publish(snapshot);
    }
}
