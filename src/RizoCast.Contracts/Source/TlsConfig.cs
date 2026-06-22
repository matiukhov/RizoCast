namespace RizoCast.Contracts.Source;

/// <summary>
/// TLS config for a host's HTTP/WS surface (Kestrel) and — Source-only — its RTSP server.
/// Fills <see cref="SourceConfig.Tls"/> / <c>ReceiverConfig.Tls</c>. A <c>null</c> parent =
/// plaintext HTTP/WS/RTSP; non-null ⇒ HTTPS-only + WSS + RTSPS, no dual-listen, no plaintext
/// fallback. Operator-provisioned certs
/// (<see href="../../../docs/adr/0037-tls-for-http-ws-rtsp-surfaces.md">ADR-0037</see>); no
/// save-time validation
/// (<see href="../../../docs/adr/0010-no-config-validation-trust-operator.md">ADR-0010</see>)
/// — bad paths/passwords fail at boot, not save. See
/// <see href="../../../docs/contracts.md">contracts.md §tls</see>.
/// </summary>
public sealed record TlsConfig
{
    /// <summary>Whether to load a single PFX/PKCS#12 file or a PEM cert+key pair. Closed enum — silent kind-substitution forbidden (CLAUDE.md §Fail fast).</summary>
    public required TlsCertKind CertKind { get; init; }

    /// <summary>PFX path (when <see cref="CertKind"/> = <see cref="TlsCertKind.Pfx"/>) OR PEM certificate-chain path (when <see cref="TlsCertKind.Pem"/>). Absolute or relative to the host content root. Existence is checked at boot, not save (ADR-0010).</summary>
    public required string CertificatePath { get; init; }

    /// <summary>PEM private-key path. Required iff <see cref="CertKind"/> = <see cref="TlsCertKind.Pem"/>; ignored (should be null) for PFX. Encrypted PEM keys are out of scope.</summary>
    public string? KeyPath { get; init; }

    /// <summary>PFX password. Required iff the PFX is password-protected; null for PEM or a password-less PFX. Redacted to <c>***</c> in logs.</summary>
    public string? Password { get; init; }
}
