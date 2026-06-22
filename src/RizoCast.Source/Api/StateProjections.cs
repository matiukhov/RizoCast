using System;
using System.Collections.Generic;
using System.Globalization;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Lifecycle;
using RizoCast.MediaCore.Source.Pipeline;
using RizoCast.Source.Capture;

namespace RizoCast.Source.Api;

/// <summary>
/// Pure projection builders shared by the REST endpoints and the state feed
/// (<see cref="StateFeedBroadcaster"/>), centralised so the wire shape can't drift between a REST GET
/// and the WebSocket snapshot (ADR-0065).
/// </summary>
internal static class StateProjections
{
    /// <summary>The split-pool envelope (mirror of <c>GET /api/sources</c>, ADR-0057 (a)).</summary>
    public static SourceListResponse BuildSourceList(ISourcePoolRegistry pool)
        => new() { VideoSources = pool.ListVideo(), AudioSources = pool.ListAudio() };

    /// <summary>Device projection with derived mountPath/computedLayout/runnable/missingFields
    /// (mirror of <c>GET /api/devices</c>, ADR-0044/0010). Layout falls back to OneUp for a 0-video
    /// device (ComputedLayout requires count>=1; runnability already flags the emptiness).</summary>
    public static DeviceListResponse BuildDeviceList(SourceConfig cfg)
    {
        var entries = new List<DeviceListEntry>(cfg.Devices.Count);
        foreach (var device in cfg.Devices)
        {
            var runnability = cfg.CheckDeviceRunnability(device);
            // Layout computed from the video source count (ADR-0057 (e)). A 0-source device violates
            // ComputedLayout's precondition (count >= 1) and would project a misleading "2x2";
            // runnability already reports the emptiness, so use a neutral OneUp placeholder.
            var computedLayout = device.VideoSourceIds.Count < 1
                ? ViewLayout.OneUp
                : VirtualDeviceLayout.ComputedLayout(device.VideoSourceIds.Count);
            entries.Add(new DeviceListEntry
            {
                Device = device,
                // Mount path is derived, never stored — from the device's optional prefix/suffix
                // around the name (default prefix "devices"; ADR-0044), same builder as the Source mount.
                MountPath = device.MountPath(),
                ComputedLayout = computedLayout,
                Runnable = runnability.IsRunnable,
                MissingFields = runnability.MissingFields,
            });
        }
        return new DeviceListResponse { Devices = entries };
    }

    /// <summary>Builds the <see cref="CaptureStatus"/> DTO, shared by REST and
    /// <see cref="StateFeedBroadcaster"/> so the wire shape cannot drift (ADR-0065).</summary>
    internal static CaptureStatus BuildCaptureStatus(SourceConfig cfg, CaptureLifecycleStatus lifecycle, int viewers)
    {
        var pipelineHoldsDevice = lifecycle.Pipeline != LifecycleStateValue.Closed;
        return new CaptureStatus
        {
            Video = new CaptureChannelStatus
            {
                // Split pools (ADR-0057 (a)): first video pool source deviceId (informational summary).
                DeviceId = (cfg.VideoSources.Count > 0 ? cfg.VideoSources[0].DeviceId : null) ?? string.Empty,
                // open == device held by the shared pipeline — true during both Open AND Grace
                // (grace still owns the hardware in case a new consumer races in; ADR-0011).
                Open = pipelineHoldsDevice,
            },
            Audio = new CaptureChannelStatus
            {
                // Split pools (ADR-0057 (a)): first audio pool source deviceId.
                DeviceId = (cfg.AudioSources.Count > 0 ? cfg.AudioSources[0].DeviceId : null) ?? string.Empty,
                Open = pipelineHoldsDevice,
            },
            Lifecycle = lifecycle,
            Viewers = viewers,
        };
    }

    /// <summary>
    /// Empty placeholder catalog (<see cref="CaptureCatalog.Revision"/> = 0, so the UI's
    /// revision-bumped cache invalidation doesn't fire) used when no detection has run.
    /// </summary>
    internal static CaptureCatalog EmptyCatalog() => new()
    {
        Revision = 0,
        GeneratedAt = System.DateTimeOffset.UnixEpoch,
        Video = new CaptureCatalogVideo { Devices = System.Array.Empty<VideoDevice>() },
        Audio = new CaptureCatalogAudio { Devices = System.Array.Empty<AudioDevice>() },
        CodecMap = new CodecMap
        {
            Video = new CodecMapVideo
            {
                Av1 = System.Array.Empty<EncoderEntry>(),
                H264 = System.Array.Empty<EncoderEntry>(),
            },
            Audio = new CodecMapAudio
            {
                Opus = System.Array.Empty<EncoderEntry>(),
                Aac = System.Array.Empty<EncoderEntry>(),
            },
            RtpPay = new RtpPayMap
            {
                Av1 = new RtpPayEntry { Element = "rtpav1pay", Available = false, UnavailableReason = "no_detection" },
                H264 = new RtpPayEntry { Element = "rtph264pay", Available = false, UnavailableReason = "no_detection" },
                Opus = new RtpPayEntry { Element = "rtpopuspay", Available = false, UnavailableReason = "no_detection" },
                Aac = new RtpPayEntry { Element = "rtpmp4apay", Available = false, UnavailableReason = "no_detection" },
            },
        },
    };

    /// <summary>Device levels DTO from a snapshot store reading (mirror of <c>GET /api/devices/{name}/levels</c>).
    /// Null snapshot ⇒ idle (<c>channels: []</c>). Labels are neutral <c>chN</c> (ADR-0057 (i)).</summary>
    public static DeviceLevelsResponse BuildLevels(DeviceLevelsSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return new DeviceLevelsResponse { GeneratedAt = null, Channels = Array.Empty<LevelsChannel>() };
        }
        var count = Math.Min(snapshot.Peak.Length, snapshot.Rms.Length);
        var channels = new LevelsChannel[count];
        for (var i = 0; i < count; i++)
        {
            channels[i] = new LevelsChannel
            {
                Label = string.Create(CultureInfo.InvariantCulture, $"ch{i + 1}"),
                Peak = snapshot.Peak[i],
                Rms = snapshot.Rms[i],
            };
        }
        return new DeviceLevelsResponse { GeneratedAt = snapshot.GeneratedAt, Channels = channels };
    }
}
