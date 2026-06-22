using System.IO;
using System.Security.Cryptography.X509Certificates;
using RizoCast.Contracts.Source;

namespace RizoCast.Hosting.Tls;

/// <summary>
/// Boot-time loader that turns an operator-provisioned <see cref="TlsConfig"/> into a
/// ready-to-serve <see cref="X509Certificate2"/> for Kestrel's HTTPS endpoint. Host-agnostic
/// (Source + Receiver share it). BCL-only on purpose — RizoCast.Hosting carries no ASP.NET
/// Core reference, so the actual UseHttps wiring stays in each host's Program.cs. See
/// <see href="../../../docs/adr/0037-tls-for-http-ws-rtsp-surfaces.md">ADR-0037</see>
/// (operator-provisioned certs, boot-only, fail-fast — never silent plaintext fallback).
/// </summary>
public static class KestrelTlsConfigurator
{
    /// <summary>
    /// Load the server certificate for the given <paramref name="tls"/> config. Relative
    /// <see cref="TlsConfig.CertificatePath"/>/<see cref="TlsConfig.KeyPath"/> resolve against
    /// <paramref name="contentRoot"/>. Any failure (missing file, wrong password, malformed cert)
    /// throws <see cref="InvalidOperationException"/> with a <c>tls_cert_load_failed</c>-aligned
    /// message; the caller must NOT catch it — boot fails loudly per ADR-0037 §Fail-fast.
    /// </summary>
    public static X509Certificate2 LoadCertificate(TlsConfig tls, string contentRoot)
    {
        try
        {
            return tls.CertKind switch
            {
                // PFX = single file (optional password). PEM = cert chain + a separate key file,
                // so KeyPath is mandatory here — a null one is an operator setup error, not a
                // "no key" PEM, hence the fail-fast throw (ADR-0037 §Fail-fast).
                TlsCertKind.Pfx => LoadPfx(Resolve(tls.CertificatePath, contentRoot), tls.Password),
                TlsCertKind.Pem => LoadPem(
                    Resolve(tls.CertificatePath, contentRoot),
                    Resolve(tls.KeyPath ?? throw new InvalidOperationException(
                        "tls_cert_load_failed: certKind=pem requires keyPath, but it was null."), contentRoot)),
                // Closed enum — an unknown kind means the contract drifted; never silently
                // pick a default format (ADR-0037: silent kind-substitution forbidden).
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

    /// <summary>Resolve a possibly-relative cert/key path against the host content root (absolute paths pass through unchanged).</summary>
    private static string Resolve(string path, string contentRoot)
        => Path.IsPathRooted(path) ? path : Path.Combine(contentRoot, path);

    // PFX (single file + optional password). X509CertificateLoader is the non-obsolete .NET 9/10
    // loader (SYSLIB0057 replacement for the X509Certificate2 ctor).
    private static X509Certificate2 LoadPfx(string path, string? password)
    {
        if (!File.Exists(path))
            throw new InvalidOperationException($"tls_cert_load_failed: PFX not found at '{path}'.");
        return X509CertificateLoader.LoadPkcs12FromFile(path, password is { Length: > 0 } ? password : null);
    }

    // PEM (cert chain + separate private-key file).
    private static X509Certificate2 LoadPem(string certPath, string keyPath)
    {
        if (!File.Exists(certPath))
            throw new InvalidOperationException($"tls_cert_load_failed: PEM cert not found at '{certPath}'.");
        if (!File.Exists(keyPath))
            throw new InvalidOperationException($"tls_cert_load_failed: PEM key not found at '{keyPath}'.");
        // CreateFromPemFile yields a cert with an EPHEMERAL private key, which Windows Schannel
        // server-side TLS cannot use for the handshake (client sees "failed to receive handshake").
        // Round-trip through a PKCS#12 blob so the key is in a key-container form Schannel accepts —
        // the same shape the working PFX path produces.
        using var ephemeral = X509Certificate2.CreateFromPemFile(certPath, keyPath);
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pkcs12), password: null);
    }
}
