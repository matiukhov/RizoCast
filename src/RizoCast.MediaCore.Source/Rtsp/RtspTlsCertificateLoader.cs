using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RizoCast.Contracts.Source;

namespace RizoCast.MediaCore.Source.Rtsp;

/// <summary>
/// Loads the operator's TLS material (<see cref="TlsConfig"/>) into the concatenated
/// cert+key PEM string that GIO's <c>g_tls_certificate_new_from_pem</c> consumes for the
/// RTSP server (ADR-0037). PEM kind is read+concatenated directly; PFX is loaded via
/// X509CertificateLoader and re-exported to PEM — a single native code path
/// (<c>new_from_pem</c>) covers both. Fail-fast: any IO/crypto error throws
/// <see cref="InvalidOperationException"/> with a <c>tls_cert_load_failed</c>-aligned message.
/// </summary>
internal static class RtspTlsCertificateLoader
{
    /// <summary>
    /// Resolve + read the operator's cert material into a single PEM string (cert chain
    /// followed by the private key) for <c>g_tls_certificate_new_from_pem</c>. Relative
    /// <see cref="TlsConfig.CertificatePath"/>/<see cref="TlsConfig.KeyPath"/> resolve against
    /// <paramref name="baseDir"/>. Boot-only (ADR-0037); never falls back to plaintext.
    /// </summary>
    public static string ToCombinedPem(TlsConfig tls, string baseDir)
    {
        try
        {
            return tls.CertKind switch
            {
                // PEM = cert chain + a separate key file, so KeyPath is mandatory here — a null
                // one is an operator setup error, not a "no key" PEM, hence the fail-fast throw.
                TlsCertKind.Pem => ReadPemPair(Resolve(tls.CertificatePath, baseDir),
                    Resolve(tls.KeyPath ?? throw new InvalidOperationException(
                        "tls_cert_load_failed: certKind=pem requires keyPath, but it was null."), baseDir)),
                TlsCertKind.Pfx => PfxToPem(Resolve(tls.CertificatePath, baseDir), tls.Password),
                // Closed enum — an unknown kind means the contract drifted; never silently pick a
                // default format (ADR-0037: silent kind-substitution forbidden).
                _ => throw new InvalidOperationException($"tls_cert_load_failed: unknown certKind '{tls.CertKind}'."),
            };
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            // Wrap IO/crypto exceptions so the boot log carries the canonical code + actionable
            // inner. We deliberately do NOT swallow — rethrowing keeps the fail-fast contract
            // (ADR-0037 §Fail-fast: never fall back to plaintext on a TLS error).
            throw new InvalidOperationException($"tls_cert_load_failed: {ex.GetType().Name}: {ex.Message}", ex);
        }
    }

    /// <summary>Resolve a possibly-relative cert/key path against <paramref name="baseDir"/> (absolute paths pass through unchanged).</summary>
    private static string Resolve(string path, string baseDir) => Path.IsPathRooted(path) ? path : Path.Combine(baseDir, path);

    private static string ReadPemPair(string certPath, string keyPath)
    {
        if (!File.Exists(certPath)) throw new InvalidOperationException($"tls_cert_load_failed: PEM cert not found at '{certPath}'.");
        if (!File.Exists(keyPath)) throw new InvalidOperationException($"tls_cert_load_failed: PEM key not found at '{keyPath}'.");
        // Concatenate cert chain + private key; g_tls_certificate_new_from_pem parses both PEM blocks.
        return File.ReadAllText(certPath).TrimEnd() + "\n" + File.ReadAllText(keyPath).TrimEnd() + "\n";
    }

    private static string PfxToPem(string pfxPath, string? password)
    {
        if (!File.Exists(pfxPath)) throw new InvalidOperationException($"tls_cert_load_failed: PFX not found at '{pfxPath}'.");
        var pw = password is { Length: > 0 } ? password : null;
        // Exportable so the key can be re-emitted as PEM for GIO. Deliberately NO EphemeralKeySet: on Windows it
        // forces the key into CNG (AllowExport but NOT AllowPlaintextExport), so ExportPkcs8PrivateKeyPem throws
        // for CNG/ECDSA PFXs (dotnet/runtime#76449). Plain Exportable stays plaintext-exportable;
        // LoadPkcs12FromFile (.NET 9+) doesn't persist to a machine store, and `using` disposes the key immediately.
        using var cert = X509CertificateLoader.LoadPkcs12FromFile(
            pfxPath, pw, X509KeyStorageFlags.Exportable);
        var certPem = cert.ExportCertificatePem();
        var keyPem = ExportPrivateKeyPem(cert);
        return certPem + "\n" + keyPem + "\n";
    }

    // Algorithm-agnostic private-key PEM export (RSA / ECDSA cover the operator's realistic certs).
    private static string ExportPrivateKeyPem(X509Certificate2 cert)
    {
        using AsymmetricAlgorithm? key =
            (AsymmetricAlgorithm?)cert.GetRSAPrivateKey() ?? cert.GetECDsaPrivateKey();
        if (key is null) throw new InvalidOperationException("tls_cert_load_failed: PFX has no exportable RSA/ECDSA private key.");
        return key.ExportPkcs8PrivateKeyPem();
    }
}
