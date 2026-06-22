using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Json;
using RizoCast.Hosting.Tls;
using RizoCast.Source.Config;

namespace RizoCast.Source.Api;

/// <summary>
/// <c>/api/tls</c> group — backs the admin "HTTPS toggle" (ADR-0054). Generates a self-signed
/// cert and RETURNS the matching <see cref="RizoCast.Contracts.Source.TlsConfig"/> block; does
/// NOT persist config — the UI merges and saves it via <c>PUT /api/config</c> (ADR-0010).
/// </summary>
internal static class TlsEndpoints
{
    public static RouteGroupBuilder MapTls(this RouteGroupBuilder group)
    {
        group.MapPost("/provision", Provision);
        return group;
    }

    /// <summary>
    /// Generates a password-less self-signed PEM cert+key under <c>data/certs/</c> and returns the
    /// <see cref="RizoCast.Contracts.Source.TlsConfig"/> block. The cert's SAN includes the configured
    /// <c>listener.bindAddress</c> so it is valid for whatever the host binds to (ADR-0054).
    /// Per ADR-0010 this writes cert FILES only — it does NOT mutate <c>source.config.json</c>;
    /// the store is read-only here, used only for the bind address in the cert SAN.
    /// </summary>
    private static IResult Provision(ISelfSignedCertProvisioner provisioner, ISourceConfigStore store)
    {
        try
        {
            // Source-branded stem + subject (ADR-0055): data/certs/source-tls.{pem,key}.
            var tls = provisioner.Provision(store.Current.Listener.BindAddress, "source-tls", "RizoCast Source");
            return Results.Json(tls, RizoCastJsonContext.Default.TlsConfig, statusCode: 200);
        }
        catch (System.Exception ex)
        {
            // Any generation/IO failure maps to the canonical tls_provision_failed 500; full stack
            // goes to the file log.
            return ErrorResults.Json(
                ErrorCodes.TlsProvisionFailed,
                ex.Message,
                statusCode: 500);
        }
    }
}
