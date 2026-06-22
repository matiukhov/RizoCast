using System;

namespace RizoCast.Hosting.Tls;

/// <summary>
/// Thrown by <see cref="SelfSignedCertProvisioner"/> when self-signed cert generation or the
/// PEM file write fails. Distinguishes a known provisioning failure (mapped to
/// <c>tls_provision_failed</c> 500 by the per-host <c>TlsEndpoints</c>) from an unexpected
/// escape — the inner exception carries the actionable cause (e.g.
/// <see cref="System.IO.IOException"/> for a non-writable <c>data/certs/</c>). See
/// <see href="../../../docs/adr/0054-https-toggle-admin-app-generated-self-signed-cert.md">ADR-0054</see>.
/// </summary>
public sealed class CertProvisionException : Exception
{
    /// <summary>Construct with an operator-facing <paramref name="message"/> and the underlying cause.</summary>
    public CertProvisionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
