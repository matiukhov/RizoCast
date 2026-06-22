using RizoCast.Contracts.Source;

namespace RizoCast.Source.Config;

/// <summary>
/// Produces the first-run <see cref="SourceConfig"/> written when no <c>source.config.json</c>
/// exists. Deliberately <b>not runnable</b> (device IDs and encoder elements are empty) but every
/// required field is present so the document round-trips and the operator fills it in via the UI.
///
/// <para>
/// Elements/deviceIds aren't pre-guessed: real values come from <see cref="CaptureCatalog"/> after
/// detection, and guessing would mean a hard-coded device name (forbidden) or a fragile hardware
/// guess. Empty string + runtime preflight rejection
/// (<see cref="RizoCast.Contracts.Errors.ErrorCodes.ConfigNotRunnable"/>) is the honest path.
/// </para>
/// </summary>
public static class SourceConfigDefaults
{
    /// <summary>
    /// Build the bootstrap <see cref="SourceConfig"/>. Pure (no I/O); values match the
    /// contracts.md example payload so first-run JSON is the documented shape verbatim.
    /// </summary>
    public static SourceConfig FirstRun() => new()
    {
        Listener = new ListenerConfig
        {
            // Loopback only — public bind is disallowed in Phase 1 (contracts.md §Field rules).
            BindAddress = "127.0.0.1",
            Port = 5444,
        },
        Auth = new AuthConfig
        {
            // Only valid value in Phase 1; future modes require an ADR.
            Mode = AuthMode.Disabled,
        },
        // null = plaintext HTTP/WS/RTSP (ADR-0037). TLS is operator opt-in via Settings — same
        // opt-in posture as RTSP bindAddress 0.0.0.0 (ADR-0027). Default behaviour is unchanged.
        Tls = null,
        // Both pools start EMPTY (ADR-0042/0057). The seeder
        // (SourceStartupHostedService.BuildSeededConfig) populates them after the first hardware-map
        // build (every camera + mic; ADR-0057 (h) seed-once). Placeholders are forbidden, so empty
        // pools + preflight rejection is the honest first-run state. Devices[] also starts empty.
        // All three default to empty, so omitted here.
        //
        // Element-per-codec map (ADR-0057 (f)): empty = not selected → devices using the codec stay
        // non-runnable until the operator/auto-seeder picks elements. Bitrate/fps/GOP are per-device;
        // audio encodes at the constant 48 kHz working rate (ADR-0051/0053 amended by ADR-0057).
        Encoder = new EncoderConfig
        {
            H264 = new EncoderElementConfig { Element = string.Empty },
            Av1 = new EncoderElementConfig { Element = string.Empty },
            Aac = new EncoderElementConfig { Element = string.Empty },
            Opus = new EncoderElementConfig { Element = string.Empty },
        },
        Rtsp = new RtspConfig
        {
            // Loopback default (ADR-0027) — Receiver same-host + local VLC. Operators needing
            // external RTSP clients flip to "0.0.0.0"/NIC IP via Settings.
            BindAddress = "127.0.0.1",
            // 8554 = IANA RTSP port, the default for VLC/ffplay/the Receiver proxy. Operator can
            // change it via Settings if taken.
            Port = 8554,
            // /live retained for the IP-camera passthrough mount only — virtual devices mount at
            // /devices/<name> (ADR-0044), so this no longer names the primary media surface.
            MountPoint = "/live",
            Credentials = new RtspCredentials
            {
                Mode = CredentialsMode.Anonymous,
            },
        },
        // ADR-0057: former global testMode/instrumentation/confidentiality/audioPrivacy blocks are
        // gone — test sources are pool kinds, processing is per-device (devices[].processing, null
        // = off), so a fresh config carries neither.
    };
}
