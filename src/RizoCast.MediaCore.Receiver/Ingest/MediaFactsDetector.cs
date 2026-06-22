using System;
using System.Collections.Generic;
using Gst;
using RizoCast.Contracts.Receiver;

namespace RizoCast.MediaCore.Receiver.Ingest;

/// <summary>
/// Builds a <see cref="MediaFactsSnapshot"/> from the raw RTP caps emitted on each
/// <c>rtspsrc</c> <c>recv_rtp_src_*</c> pad. Pure projection — no GStreamer state changes,
/// no event subscriptions; the ingest pipeline calls <see cref="AddPad"/> per pad-added and
/// then <see cref="Build"/> after no-more-pads to materialise the snapshot.
///
/// <para>
/// <b>Source of facts.</b> Per §Control vs media plane, codec/channel-count/payload-type may come
/// ONLY from the RTP caps off <c>rtspsrc</c> (derived from RTSP <c>DESCRIBE</c>'s SDP). Source's
/// HTTP API is forbidden as a media-facts surface even when reachable.
/// </para>
/// </summary>
internal sealed class MediaFactsDetector
{
    private VideoMediaFacts? _video;
    private readonly List<AudioMediaFacts> _audio = new();

    /// <summary>
    /// Project one RTP caps structure (a <c>recv_rtp_src_*</c> pad's <see cref="Pad.CurrentCaps"/>)
    /// into <see cref="VideoMediaFacts"/> or an audio-array entry. Returns the media kind +
    /// encoding name so the caller can pick the right depay/parse pair.
    /// </summary>
    /// <exception cref="MediaFactsUnsupportedException">
    /// Thrown when the caps' <c>encoding-name</c> field is not in
    /// {<c>H264</c>, <c>AV1</c>, <c>OPUS</c>, <c>MULTIOPUS</c>, <c>MPEG4-GENERIC</c>}. The ingest pipeline
    /// catches this and surfaces <see cref="RizoCast.Contracts.Errors.ErrorCodes.MediaFactsUnsupported"/>
    /// through <see cref="IRtspIngestPipeline.Faulted"/>.
    /// </exception>
    public PadFacts AddPad(Caps caps)
    {
        ArgumentNullException.ThrowIfNull(caps);

        // rtspsrc caps carry exactly one structure (application/x-rtp + media fields), so index 0.
        var s = caps.GetStructure(0);
        if (s is null)
        {
            throw new MediaFactsUnsupportedException(
                $"rtspsrc pad caps had no structure · caps='{caps.ToString() ?? "<null>"}'");
        }

        var media = s.GetString("media") ?? string.Empty;
        var encodingName = s.GetString("encoding-name") ?? string.Empty;

        // payload + clock-rate are RFC 3550-required; rtspsrc populates them from SDP.
        // Treat absence (GetInt → false) as unsupported.
        if (!s.GetInt("payload", out var payloadType))
        {
            throw new MediaFactsUnsupportedException(
                $"rtspsrc pad caps missing 'payload' (RTP payload type) · media={media} encoding={encodingName}");
        }
        if (!s.GetInt("clock-rate", out var clockRate))
        {
            throw new MediaFactsUnsupportedException(
                $"rtspsrc pad caps missing 'clock-rate' · media={media} encoding={encodingName}");
        }

        switch (encodingName)
        {
            case "H264":
            case "AV1":
                if (!string.Equals(media, "video", StringComparison.Ordinal))
                {
                    throw new MediaFactsUnsupportedException(
                        $"encoding-name={encodingName} on non-video media='{media}' — RTP caps inconsistent");
                }
                _video = new VideoMediaFacts
                {
                    EncodingName = encodingName,
                    PayloadType = payloadType,
                    ClockRate = clockRate,
                    // Width/Height resolve from parsed-stream caps after the first IDR (H.264)
                    // / sequence header (AV1); null at session start (null = unresolved in the DTO).
                    Width = null,
                    Height = null,
                };
                return new PadFacts(PadKind.Video, encodingName);

            case "OPUS":
            // MULTIOPUS = GStreamer encoding-name for multichannel Opus (>2 ch), advertised when a
            // device track carries 3+ concatenated channels (ADR-0043). The SDP rtpmap's 3rd token
            // (e.g. MULTIOPUS/48000/4) surfaces as caps 'encoding-params', read by priority #2 below
            // with no extra handling. Depayed like OPUS (channel-mapping-family=1 flows to dOps).
            case "MULTIOPUS":
            case "MPEG4-GENERIC":
                if (!string.Equals(media, "audio", StringComparison.Ordinal))
                {
                    throw new MediaFactsUnsupportedException(
                        $"encoding-name={encodingName} on non-audio media='{media}' — RTP caps inconsistent");
                }
                // AAC's AudioSpecificConfig (AOT + sample-rate + channels) ships as the 'config'
                // SDP fmtp field (hex). Opus self-describes via TOC byte, so null for Opus.
                var aacConfig = string.Equals(encodingName, "MPEG4-GENERIC", StringComparison.Ordinal)
                    ? s.GetString("config")
                    : null;

                // Channel count derivation — RTSP-only, no Source-API fallback. Priority:
                //   1. AAC ASC parse (MPEG4-GENERIC) — authoritative (ISO/IEC 14496-3 §1.6.2.1);
                //      the only synchronous truth at DESCRIBE time (rtpmap carries no channels).
                //   2. caps 'encoding-params' — rtpmap's optional channels token (OPUS, RFC 7587).
                //   3. caps 'channels' — alternative key some rtspsrc paths populate.
                //   4. null — unknown; refine via parser caps event later. DashBranch/MpdWriter
                //      tolerate null and defer AudioChannelConfiguration.
                // No "= 2" fallback (it silently mis-advertised multichannel sources).
                int? channels = null;
                if (aacConfig is not null && AacAudioSpecificConfig.TryReadChannelCount(aacConfig, out var aacChannels))
                {
                    channels = aacChannels;
                }
                else if (s.GetInt("encoding-params", out var encParams) && encParams > 0)
                {
                    channels = encParams;
                }
                else if (s.GetInt("channels", out var capsChannels) && capsChannels > 0)
                {
                    channels = capsChannels;
                }

                _audio.Add(new AudioMediaFacts
                {
                    EncodingName = encodingName,
                    PayloadType = payloadType,
                    ClockRate = clockRate,
                    ChannelCount = channels,
                    AacConfig = aacConfig,
                });
                return new PadFacts(PadKind.Audio, encodingName);

            default:
                throw new MediaFactsUnsupportedException(
                    $"encoding-name='{encodingName}' is not in the supported set " +
                    "{H264, AV1, OPUS, MULTIOPUS, MPEG4-GENERIC} — change Source's encoder preset.");
        }
    }

    /// <summary>
    /// Materialise the snapshot after <c>no-more-pads</c>. Always non-null even with no pads
    /// (empty audio, null video) — callers detect "nothing usable" by inspecting both fields.
    /// </summary>
    public MediaFactsSnapshot Build() => new()
    {
        Video = _video,
        Audio = _audio.ToArray(),
    };
}

/// <summary>What kind of media a single rtspsrc pad turned out to be. Returned by <see cref="MediaFactsDetector.AddPad"/> so the caller can pick the right depay/parse pair.</summary>
internal enum PadKind
{
    Video,
    Audio,
}

/// <summary>Per-pad result of <see cref="MediaFactsDetector.AddPad"/>. <see cref="EncodingName"/> is the raw caps value (<c>H264</c>/<c>AV1</c>/<c>OPUS</c>/<c>MPEG4-GENERIC</c>).</summary>
internal readonly record struct PadFacts(PadKind Kind, string EncodingName);

/// <summary>
/// Marker exception thrown when a pad's RTP caps cannot be projected onto a
/// <see cref="MediaFactsSnapshot"/>. Mapped to error code
/// <see cref="RizoCast.Contracts.Errors.ErrorCodes.MediaFactsUnsupported"/> by the ingest
/// pipeline's bus worker.
/// </summary>
internal sealed class MediaFactsUnsupportedException : Exception
{
    public MediaFactsUnsupportedException(string message) : base(message) { }
}
