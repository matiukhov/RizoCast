using System;
using System.Net;
using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using RizoCast.Receiver.Config;

namespace RizoCast.Receiver.SourceProxy;

/// <summary>
/// DI wiring for <see cref="SourceApiProxyClient"/>, kept next to the proxy class so its
/// resilience parameters are easy to find.
///
/// <para>
/// <b>BaseAddress derivation.</b> Resolved from <see cref="IReceiverConfigStore.Current"/>
/// each time the factory builds an <see cref="HttpClient"/> (per request — the
/// <see cref="HttpMessageHandler"/> pool is what's pooled, not the client). Base URL is
/// built from <see cref="Contracts.Receiver.SourceLinkConfig"/> host/port + secure-mode
/// (<c>Tls != null</c> ⇒ https) per
/// <see href="../../../docs/adr/0055-unified-secure-mode-receiver-toggle-and-sourcelink-redesign.md">ADR-0055</see>.
/// So an operator PUT to <c>/api/config</c> changing Source host/port or secure-mode takes
/// effect on the next proxy call without a host restart.
/// </para>
/// </summary>
public static class SourceApiProxyServicesExtensions
{
    /// <summary>Per-attempt timeout. 5 s is generous for loopback HTTP; bumps catch the rare case of Source mid-recycle (factory rebuild on PUT /api/config can stall ~1-2 s).</summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Total request timeout (across the disabled retries). 6 s = AttemptTimeout + a small slack so the resilience pipeline doesn't trip the outer timer before the attempt timer fires.</summary>
    private static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(6);

    /// <summary>HttpClient-level timeout. Higher than TotalTimeout so the resilience pipeline owns the timing; this is the absolute backstop.</summary>
    private static readonly TimeSpan HttpClientTimeout = TimeSpan.FromSeconds(10);

    public static IServiceCollection AddSourceApiProxy(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddHttpClient<SourceApiProxyClient>((sp, http) =>
            {
                // Store has loaded before any proxy call (startup hosted service gates
                // Kestrel on LoadAsync), so Current is safe to read.
                var cfg = sp.GetRequiredService<IReceiverConfigStore>().Current;
                // Scheme = https iff secure-mode on (Tls != null), ADR-0055 — which is also
                // exactly when the trust callback below fires.
                http.BaseAddress = new Uri(cfg.Source.BuildApiBaseUrl(cfg.Tls != null));
                http.Timeout = HttpClientTimeout;
                // HTTP/1.1 on loopback — no h2 benefit; skipping negotiation shaves a few ms
                // off the first call after handler pool churn.
                http.DefaultRequestVersion = HttpVersion.Version11;
            })
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                // Loopback target — redirects/cookies/proxies are noise; disabling avoids
                // WinHTTP discovery delays on the handler's first request.
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                SslOptions =
                {
                    // HTTPS trust (ADR-0037): Source cert is operator-provisioned, usually
                    // self-signed over loopback. Per ADR-0010 (trust the operator) we accept
                    // unconditionally — same posture as RTSP bindAddress 0.0.0.0 (ADR-0027) and
                    // rtspsrc tls-validation-flags=0. Only fires for https:// BaseAddresses.
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                },
            })
            .AddStandardResilienceHandler(o =>
            {
                // Retries disabled per ADR-0003 fail-fast: a failed Source call is the
                // operator's signal, not a transient to paper over. Handler still gives
                // per-attempt timeout + circuit breaker.
                o.Retry.MaxRetryAttempts = 1;
                o.AttemptTimeout.Timeout = AttemptTimeout;
                o.TotalRequestTimeout.Timeout = TotalTimeout;
            });

        return services;
    }
}
