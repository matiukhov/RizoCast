using RizoCast.Contracts.Source;

namespace RizoCast.Hosting.Tls;

/// <summary>
/// Generates a password-less self-signed PEM cert+key for a host's HTTPS surface and returns the
/// matching <see cref="TlsConfig"/> block for the operator to save. Backs the admin "HTTPS toggle" —
/// the app generates its own cert (ADR-0054). Host-agnostic (ADR-0055): both Source and Receiver
/// provision their OWN listener cert through this generator, supplying the bind address for the SAN.
///
/// <para>
/// CRITICAL (ADR-0010): provisioning writes cert FILES and RETURNS a <see cref="TlsConfig"/>; it
/// MUST NOT write the host's config file — the UI merges the returned block and persists it via
/// <c>PUT /api/config</c>, keeping the full-document, operator-owned config invariant intact.
/// </para>
/// </summary>
public interface ISelfSignedCertProvisioner
{
    /// <summary>
    /// Generate a self-signed cert valid for <c>localhost</c> + loopback + <paramref name="bindAddress"/>,
    /// write the PEM cert+key under <c>&lt;contentRoot&gt;/data/certs/</c> as
    /// <c>{fileStem}.pem</c>/<c>{fileStem}.key</c>, and return the <see cref="TlsConfig"/> to save
    /// (<c>certKind=pem</c>, relative paths, <c>password=null</c>). Host-agnostic: the caller supplies
    /// the file stem and subject so the same generator mints a per-host cert (ADR-0055).
    /// </summary>
    /// <param name="bindAddress">
    /// The calling host's configured <c>listener.bindAddress</c>. Added to the cert's SAN so the
    /// generated cert is valid for whatever the host actually binds to (an IP becomes an
    /// IP-SAN, a hostname a DNS-SAN; the <c>0.0.0.0</c> wildcard is skipped — it is not a
    /// connectable name).
    /// </param>
    /// <param name="fileStem">
    /// The base filename (without extension) for the generated cert+key, e.g. <c>source-tls</c> or
    /// <c>receiver-tls</c>. Drives both the on-disk filenames (<c>{fileStem}.pem</c>/
    /// <c>{fileStem}.key</c>) and the relative paths returned in the <see cref="TlsConfig"/> so each
    /// host writes a self-identifying cert into its own <c>data/certs/</c>.
    /// </param>
    /// <param name="subjectName">
    /// The human-readable host name for the cert subject, e.g. <c>RizoCast Source</c> or
    /// <c>RizoCast Receiver</c>. Emitted as <c>CN={subjectName} (self-signed)</c>. Clients validate
    /// against the SAN and ignore CN, so this is purely for operator legibility when inspecting the
    /// cert.
    /// </param>
    /// <returns>The <see cref="TlsConfig"/> block to merge into the config and save.</returns>
    /// <exception cref="CertProvisionException">
    /// Wraps any RSA/cert/IO failure so the endpoint can map it to <c>tls_provision_failed</c>
    /// (ADR-0054 §Fail-fast — never a half-written cert).
    /// </exception>
    TlsConfig Provision(string bindAddress, string fileStem, string subjectName);
}
