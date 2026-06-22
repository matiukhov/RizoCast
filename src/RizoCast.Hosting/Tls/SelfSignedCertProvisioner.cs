using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RizoCast.Contracts.Source;

namespace RizoCast.Hosting.Tls;

/// <summary>
/// Default <see cref="ISelfSignedCertProvisioner"/>: generates an RSA-2048 <c>serverAuth</c>
/// self-signed cert and writes a password-less PEM cert+key under <c>&lt;contentRoot&gt;/data/certs/</c>.
/// Backs the admin HTTPS toggle (ADR-0054). Host-agnostic (ADR-0055): both Source and Receiver mint
/// their OWN cert, SAN keyed off the caller's bind address. Password-less PEM keeps the toggle
/// zero-config (a PFX would need a <see cref="TlsConfig.Password"/>); the PEM→PKCS#12 round-trip in
/// <c>KestrelTlsConfigurator</c> is what lets Schannel serve the ephemeral-keyed PEM (ADR-0037).
///
/// <para>
/// CRITICAL (ADR-0010): writes cert FILES only — never the host config file; the returned
/// <see cref="TlsConfig"/> is for the UI to merge and persist via <c>PUT /api/config</c>.
/// </para>
/// </summary>
public sealed class SelfSignedCertProvisioner : ISelfSignedCertProvisioner
{
    /// <summary>SAN OID for TLS server authentication (<c>id-kp-serverAuth</c>). Schannel requires it for a server cert.</summary>
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

    /// <summary>Subdirectory under the content root that holds the generated cert+key. Matches the relative path returned in the <see cref="TlsConfig"/>.</summary>
    private static readonly string[] CertsDirSegments = { "data", "certs" };

    /// <inheritdoc />
    public TlsConfig Provision(string bindAddress, string fileStem, string subjectName)
    {
        // Derive per-host filenames from the caller-supplied stem (W7.6 / ADR-0055): the Source
        // passes "source-tls", the Receiver "receiver-tls", so each host's data/certs/ holds a
        // self-identifying cert+key instead of both writing Source-branded "source-tls.*".
        var certFileName = $"{fileStem}.pem";
        var keyFileName = $"{fileStem}.key";
        try
        {
            // RSA-2048 + SHA-256 is the conventional baseline for a server cert; 2048 keeps
            // generation near-instant on the host while staying above any modern minimum.
            // `using` guarantees the private key material is disposed even if a later step throws
            // (ADR-0054 §Fail-fast — explicit lifecycle, no leaked key handles).
            using var rsa = RSA.Create(2048);
            // CN is host-supplied (e.g. "RizoCast Source" / "RizoCast Receiver") so the subject
            // reads correctly when an operator inspects the cert; clients validate the SAN only and
            // ignore CN, so this is legibility, not a trust input (W7.6 / ADR-0055).
            var request = new CertificateRequest(
                $"CN={subjectName} (self-signed)",
                rsa,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);

            // Mark as an end-entity (non-CA) cert. critical=true matches what real server certs ship.
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            // DigitalSignature + KeyEncipherment is the TLS-server key-usage pair (RSA handshake).
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                critical: true));
            // EKU = serverAuth; Schannel rejects a server cert without it.
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid(ServerAuthOid) },
                critical: false));

            // SAN: localhost + both loopbacks always (the admin UI is hit via 127.0.0.1), plus the
            // operator's bindAddress so the cert is valid for whatever NIC they actually bind. Modern
            // TLS clients ignore CN and validate against SAN only, so this list IS the hostname surface.
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("localhost");
            san.AddIpAddress(IPAddress.Loopback);
            san.AddIpAddress(IPAddress.IPv6Loopback);
            // 0.0.0.0 is a bind wildcard, not a connectable name — adding it as an IP-SAN would be
            // meaningless (no client connects to 0.0.0.0), so skip it and rely on the loopback SANs.
            if (!string.IsNullOrWhiteSpace(bindAddress) && bindAddress != "0.0.0.0")
            {
                if (IPAddress.TryParse(bindAddress, out var ip))
                {
                    san.AddIpAddress(ip);
                }
                else
                {
                    // Non-IP bindAddress = hostname; add as a DNS-SAN so name-based access validates.
                    san.AddDnsName(bindAddress);
                }
            }

            request.CertificateExtensions.Add(san.Build());

            // notBefore = yesterday absorbs minor clock skew between Source and any client (e.g. the
            // Receiver) so a freshly minted cert isn't "not yet valid". 2-year validity is generous
            // for a self-signed dev/LAN cert; re-toggling regenerates a fresh one.
            using var cert = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1),
                DateTimeOffset.UtcNow.AddYears(2));

            // Resolve against BaseDirectory (the exe/content root) — the SAME base
            // KestrelTlsConfigurator.Resolve uses for the relative paths we return, so boot finds the
            // files we just wrote. NOT --data-dir: the boot-time resolver has no knowledge of it.
            var certsDir = Path.Combine(AppContext.BaseDirectory, Path.Combine(CertsDirSegments));
            Directory.CreateDirectory(certsDir);
            var certPath = Path.Combine(certsDir, certFileName);
            var keyPath = Path.Combine(certsDir, keyFileName);

            // Export cert chain + PKCS#8 private key as plain PEM (ADR-0054).
            File.WriteAllText(certPath, cert.ExportCertificatePem());
            File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());

            return new TlsConfig
            {
                CertKind = TlsCertKind.Pem,
                // Relative to the content root — KestrelTlsConfigurator.Resolve rebases these against
                // AppContext.BaseDirectory at boot, matching where we wrote them above.
                CertificatePath = $"{CertsDirSegments[0]}/{CertsDirSegments[1]}/{certFileName}",
                KeyPath = $"{CertsDirSegments[0]}/{CertsDirSegments[1]}/{keyFileName}",
                Password = null, // password-less PEM — explicit null so the field round-trips cleanly
            };
        }
        catch (Exception ex)
        {
            // Wrap every failure as one known type so the endpoint returns tls_provision_failed (500)
            // instead of leaking the raw crypto/IO exception. No mid-flight cleanup of a partial write:
            // provisioning is idempotent (next toggle overwrites) and boot still fails loudly via
            // tls_cert_load_failed on a half-baked block (ADR-0054 §Fail-fast). The endpoint owns the
            // error code; this message is just the human-readable cause.
            throw new CertProvisionException(
                $"Self-signed cert provisioning failed ({ex.GetType().Name}): {ex.Message}", ex);
        }
    }
}
