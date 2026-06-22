using System.Collections.Generic;
using RizoCast.Contracts.Source;

namespace RizoCast.Source.Logging;

/// <summary>
/// Projects a <see cref="SourceConfig"/> to a log-safe structured object (no passwords). Redacts
/// RTSP basic-auth credentials and TLS PFX <see cref="TlsConfig.Password"/>; mirrors every other
/// field so logs match the on-disk shape.
/// </summary>
public static class SourceConfigLogProjection
{
    private const string Redacted = "***";

    /// <summary>
    /// Build the log-safe projection (lives in a <see cref="RizoCast.Contracts.Media.LogRecord"/>
    /// <c>props</c> bag). Nested objects are <see cref="IReadOnlyDictionary{TKey,TValue}"/> to keep
    /// AOT type-info out of the logger pipeline.
    /// </summary>
    public static IReadOnlyDictionary<string, object?> LogSafe(this SourceConfig config)
    {
        return new Dictionary<string, object?>
        {
            ["listener"] = new Dictionary<string, object?>
            {
                ["bindAddress"] = config.Listener.BindAddress,
                ["port"] = config.Listener.Port,
            },
            ["auth"] = new Dictionary<string, object?>
            {
                ["mode"] = config.Auth.Mode.ToString(),
            },
            ["tls"] = config.Tls is { } tls
                ? new Dictionary<string, object?>
                {
                    ["certKind"] = tls.CertKind.ToString(),
                    ["certificatePath"] = tls.CertificatePath,   // path is not a secret
                    ["keyPath"] = tls.KeyPath,
                    ["password"] = tls.Password is { Length: > 0 } ? Redacted : null,
                }
                : null,
            // Split pools (ADR-0057 (a)): per-source addressing summaries (no secrets). Per-entry
            // id/kind/deviceId lets the operator correlate boot logs with /admin pool lists; full
            // format detail stays on disk.
            ["videoSources"] = ProjectVideoSources(config.VideoSources),
            ["audioSources"] = ProjectAudioSources(config.AudioSources),
            ["devices"] = new Dictionary<string, object?>
            {
                ["count"] = config.Devices.Count,
            },
            // Element-per-codec map (ADR-0057 (f)) — bitrate/fps/GOP are per-device, not logged here.
            ["encoder"] = new Dictionary<string, object?>
            {
                ["h264"] = config.Encoder.H264.Element,
                ["av1"] = config.Encoder.Av1.Element,
                ["aac"] = config.Encoder.Aac.Element,
                ["opus"] = config.Encoder.Opus.Element,
            },
            ["rtsp"] = new Dictionary<string, object?>
            {
                ["port"] = config.Rtsp.Port,
                ["mountPoint"] = config.Rtsp.MountPoint,
                ["credentials"] = RedactCredentials(config.Rtsp.Credentials),
            },
        };
    }

    /// <summary>Log-safe video pool projection: id/kind/addressing only (the ipcamera URL may embed
    /// credentials, so only its presence is logged).</summary>
    private static List<Dictionary<string, object?>> ProjectVideoSources(IReadOnlyList<VideoPoolSource> sources)
    {
        var list = new List<Dictionary<string, object?>>(sources.Count);
        foreach (var s in sources)
        {
            list.Add(new Dictionary<string, object?>
            {
                ["id"] = s.Id,
                ["kind"] = s.Kind.ToString(),
                ["deviceId"] = s.DeviceId,
                ["hasIpCamera"] = s.IpCamera is not null,
                ["monitorIndex"] = s.Desktop?.MonitorIndex,
                ["hasVideoFormat"] = s.VideoFormat is not null,
                ["hasTestVideo"] = s.TestVideo is not null,
            });
        }
        return list;
    }

    /// <summary>Log-safe audio pool projection (see <see cref="ProjectVideoSources"/>).</summary>
    private static List<Dictionary<string, object?>> ProjectAudioSources(IReadOnlyList<AudioPoolSource> sources)
    {
        var list = new List<Dictionary<string, object?>>(sources.Count);
        foreach (var s in sources)
        {
            list.Add(new Dictionary<string, object?>
            {
                ["id"] = s.Id,
                ["kind"] = s.Kind.ToString(),
                ["deviceId"] = s.DeviceId,
                ["sampleRate"] = s.AudioFormat?.SampleRate,
                ["channelCount"] = s.AudioFormat?.ChannelCount ?? s.TestAudio?.ChannelCount,
            });
        }
        return list;
    }

    /// <summary>
    /// Redact the RTSP basic-auth credentials block (all other fields are plain config). Add
    /// redaction for any future secret-carrying field in the same PR that introduces it.
    /// </summary>
    private static Dictionary<string, object?> RedactCredentials(RtspCredentials credentials)
    {
        var result = new Dictionary<string, object?>
        {
            ["mode"] = credentials.Mode.ToString(),
        };

        // Anonymous mode has no Username/Password by definition; skip to avoid a misleading marker.
        if (credentials.Mode == CredentialsMode.Basic)
        {
            if (credentials.Username is { Length: > 0 })
                result["username"] = Redacted;

            if (credentials.Password is { Length: > 0 })
                result["password"] = Redacted;
        }

        return result;
    }
}
