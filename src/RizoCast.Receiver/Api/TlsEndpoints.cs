using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Json;
using RizoCast.Hosting.Tls;
using RizoCast.Receiver.Config;

namespace RizoCast.Receiver.Api;

/// <summary>
/// HTTP handlers for <c>/api/tls</c> — mirror of Source's <c>TlsEndpoints</c> (ADR-0055). The
/// single endpoint generates a self-signed cert for the Receiver's OWN <c>:5080</c> listener and
/// returns the matching <see cref="RizoCast.Contracts.Source.TlsConfig"/> block; it does NOT
/// persist config — the UI merges the block and saves via <c>PUT /api/config</c>
/// (<see href="../../../docs/adr/0010-no-config-validation-trust-operator.md">ADR-0010</see>:
/// config writes stay full-document, operator-owned). This is the Receiver's own HTTPS cert —
/// unrelated to the Source link. SAN is keyed off the Receiver's own <c>listener.bindAddress</c>
/// via the shared host-agnostic <see cref="ISelfSignedCertProvisioner"/> in <c>RizoCast.Hosting</c>.
/// </summary>
internal static class TlsEndpoints
{
    public static RouteGroupBuilder MapTls(this RouteGroupBuilder group)
    {
        group.MapPost("/provision", Provision);
        return group;
    }

    /// <summary>
    /// <c>POST /api/tls/provision</c> — generate a password-less self-signed PEM cert+key as
    /// <c>data/certs/receiver-tls.{pem,key}</c> (ADR-0055: Receiver-stemmed, distinct from Source's
    /// <c>source-tls</c>) and return the <see cref="RizoCast.Contracts.Source.TlsConfig"/> block for
    /// the operator to save. No request body. SAN includes the Receiver's own
    /// <c>listener.bindAddress</c> (from <see cref="IReceiverConfigStore.Current"/>, loopback
    /// <c>127.0.0.1</c> when blank) so it's valid for whatever the host binds to (ADR-0054).
    /// CRITICAL (ADR-0010): explicit operator action that writes cert FILES — does NOT mutate
    /// <c>receiver.config.json</c>; the store is read-only here, used only for the SAN address.
    /// </summary>
    private static IResult Provision(ISelfSignedCertProvisioner provisioner, IReceiverConfigStore store)
    {
        try
        {
            // Fall back to 127.0.0.1 when bindAddress is blank so the cert always has a
            // connectable SAN (Receiver binds loopback by default).
            var bindAddress = store.Current.Listener.BindAddress;
            if (string.IsNullOrWhiteSpace(bindAddress))
            {
                bindAddress = "127.0.0.1";
            }

            // Receiver-branded stem + subject (ADR-0055): writes receiver-tls.{pem,key}, distinct
            // from Source's source-tls.* cert.
            var tls = provisioner.Provision(bindAddress, "receiver-tls", "RizoCast Receiver");
            // Source-gen JsonTypeInfo<TlsConfig> keeps us off reflection (CLAUDE.md §No reflection).
            return Results.Json(tls, RizoCastJsonContext.Default.TlsConfig, statusCode: 200);
        }
        catch (System.Exception ex)
        {
            // Any generation/IO failure maps to tls_provision_failed 500 for a structured toast;
            // the full stack lands in the file log via the global exception logger.
            return ErrorResults.Json(
                ErrorCodes.TlsProvisionFailed,
                ex.Message,
                statusCode: 500);
        }
    }
}
