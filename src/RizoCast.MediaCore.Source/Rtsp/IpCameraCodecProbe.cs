using System;
using System.Collections.Generic;
using System.Globalization;
using Gst;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Pipeline; // GstElementExtensions.Prop / PropString live here
using GstPipeline = Gst.Pipeline;
// Disambiguate against Gst.DateTime / Gst.Uri which are pulled in by `using Gst`.
using DateTime = System.DateTime;
using Uri = System.Uri;
using UriFormatException = System.UriFormatException;

namespace RizoCast.MediaCore.Source.Rtsp;

/// <summary>
/// Result of an IP-camera RTSP <c>DESCRIBE</c> probe — the raw RTP <c>encoding-name</c> tokens the camera
/// advertised for video and (optional) audio. Media-plane facts from the SDP-derived <c>rtspsrc</c> pad caps
/// (CLAUDE.md §Control vs media plane), NOT config; passthrough keys its re-payload launch string off them.
/// </summary>
/// <param name="VideoEncodingName">
/// RTP <c>encoding-name</c> for the video media (e.g. <c>"H264"</c>, <c>"H265"</c>, <c>"AV1"</c>), or
/// <c>null</c> when the camera advertised no video media. Verbatim SDP token — case as the camera sent it.
/// </param>
/// <param name="AudioEncodingName">
/// RTP <c>encoding-name</c> for the audio media (e.g. <c>"MPEG4-GENERIC"</c> for AAC, <c>"PCMA"</c>,
/// <c>"OPUS"</c>), or <c>null</c> for a video-only camera. Verbatim SDP token.
/// </param>
public sealed record IpCameraCodecs(string? VideoEncodingName, string? AudioEncodingName);

/// <summary>
/// The camera is unreachable, the RTSP <c>DESCRIBE</c> timed out, or authentication/TLS failed.
/// Maps to <see cref="Contracts.Errors.ErrorCodes.IpCameraConnectFailed"/> (<c>ip_camera_connect_failed</c>).
/// Not a save-time validation (ADR-0010) — it surfaces only at probe/mount time.
/// </summary>
public sealed class IpCameraConnectException : Exception
{
    /// <summary>Create the exception with a human-readable message and optional inner cause (e.g. the GStreamer bus <c>GError</c>).</summary>
    public IpCameraConnectException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>
/// A media's RTP <c>encoding-name</c> is outside the ingest policy (passthrough has no matching
/// <c>rtp*pay</c>, or decode mode has no matching decoder). Maps to
/// <see cref="Contracts.Errors.ErrorCodes.IpCameraCodecUnsupported"/> (<c>ip_camera_codec_unsupported</c>).
/// Defined here (the probe only returns raw encoding-names); thrown by the passthrough launch builder and the
/// mount path once they apply the codec→payloader allow-list.
/// </summary>
public sealed class IpCameraCodecUnsupportedException : Exception
{
    /// <summary>Which media carried the unsupported codec — <c>"video"</c> or <c>"audio"</c>.</summary>
    public string Media { get; }

    /// <summary>The offending raw RTP <c>encoding-name</c> token from the camera SDP, or <c>null</c> when the camera advertised no media of this kind at all (distinct from an unsupported-but-present codec).</summary>
    public string? EncodingName { get; }

    /// <summary>Create the exception, carrying the media kind and the rejected encoding-name for the error payload. <paramref name="encodingName"/> is <c>null</c> when the media was absent entirely (not merely unsupported).</summary>
    public IpCameraCodecUnsupportedException(string media, string? encodingName, Exception? inner = null)
        // Two distinct failures share this type: an absent media stream (null) and a present-but-unsupported
        // codec. Different messages so the operator can tell "camera has no video" from "camera uses H.265".
        : base(encodingName is null
            ? $"IP camera {media} has no stream (camera advertised no {media} media)."
            : $"IP camera {media} codec '{encodingName}' is not supported by the ingest path.", inner)
    {
        Media = media;
        EncodingName = encodingName;
    }
}

/// <summary>
/// Short DESCRIBE-probe of an IP camera: builds a throwaway <c>rtspsrc</c> pipeline, reads each SDP-negotiated
/// pad's RTP <c>encoding-name</c>, and returns them as <see cref="IpCameraCodecs"/>. Used by passthrough to pick
/// codec-specific re-payloaders (ADR-0039). Failure maps to <see cref="Contracts.Errors.ErrorCodes.IpCameraConnectFailed"/>.
///
/// <para>
/// <b>Lifecycle (load-bearing).</b> The pipeline is driven to <see cref="State.Null"/> and disposed on EVERY exit
/// path via <c>try/finally</c>; the <c>pad-added</c>/<c>no-more-pads</c> delegates are detached there so no
/// GLib-rooted handler outlives the probe (ADR-0028 finalizer drain works, but we tear down explicitly anyway).
/// </para>
/// </summary>
public static class IpCameraCodecProbe
{
    /// <summary>Event ID range 5840–5849 reserved for IP-camera probe events (RTSP server owns 5800–5839).</summary>
    private static readonly EventId ProbeCompletedEvent = new(5840, "IpCamera-probe-completed");
    private static readonly EventId ProbeFailedEvent = new(5841, "IpCamera-probe-failed");

    /// <summary>
    /// Probe the camera at <paramref name="ip"/> and return its advertised video/audio RTP
    /// <c>encoding-name</c>s. <b>Synchronous</b> by contract: it drives an internal completion gate with a
    /// <paramref name="timeout"/> wall-clock budget and tears everything down before returning.
    /// </summary>
    /// <param name="ip">Camera addressing (URL + optional credentials + transport). Credentials are redacted in all logs.</param>
    /// <param name="timeout">Overall budget for connect + DESCRIBE + SETUP. Also passed to <c>rtspsrc tcp-timeout</c>.</param>
    /// <param name="logger">Borrowed host logger; structured-event style matches <see cref="RtspServerHost"/>.</param>
    /// <returns>The advertised codecs; audio is <c>null</c> for a video-only camera.</returns>
    /// <exception cref="IpCameraConnectException">Camera unreachable, DESCRIBE timed out, auth/TLS failed, or no media pads appeared.</exception>
    /// <exception cref="InvalidOperationException">A required GStreamer element (e.g. <c>rtspsrc</c>) is missing from the bundle.</exception>
    public static IpCameraCodecs Probe(IpCameraConfig ip, TimeSpan timeout, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(ip);
        ArgumentNullException.ThrowIfNull(logger);

        // Redacted form for every log line in this method — never the raw Username/Password.
        var redactedUrl = RedactUrl(ip.Url, ip.Username);

        // Created before the try so finally always has a non-null handle to NULL + dispose, even if rtspsrc
        // creation throws. rtspsrc is created inside the try and owned by the pipeline once Add'd.
        var pipeline = new GstPipeline($"ipcam_probe_{Guid.NewGuid():N}");
        Element? src = null;

        // Codec map keyed by SDP media name ("video"/"audio"); OrdinalIgnoreCase because the SDP
        // `media` token case is camera-dependent. Populated from the pad-added handler.
        var codecsByMedia = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mapLock = new object();

        // Completion gate. Resolved by no-more-pads (all media negotiated) OR by a bus ERROR; if neither
        // fires within `timeout`, the wait loop below times out → IpCameraConnectException.
        using var doneSignal = new System.Threading.ManualResetEventSlim(false);
        Exception? busError = null;

        // Managed signal handlers held in locals so the GC keeps them rooted for the probe's lifetime;
        // detached in finally so nothing stays pinned to the (default-context) GLib loop afterwards.
        PadAddedHandler? onPadAdded = null;
        EventHandler? onNoMorePads = null;

        try
        {
            src = ElementFactory.Make("rtspsrc", "probe_src")
                ?? throw new InvalidOperationException("rtspsrc missing — gstrtsp.dll not in bundle whitelist?");
            pipeline.Add(src);

            // rtspsrc config. protocols set via the string form (PropString → gst_util_set_object_arg) because
            // the binding's int Prop overload boxes the wrong GType for a flags property; "tcp" keeps RTP
            // interleaved over the RTSP socket. latency small so caps settle fast. tcp-timeout is in MICROSECONDS,
            // bounding DESCRIBE to `timeout` instead of rtspsrc's multi-second default.
            src.Prop("location", ip.Url);
            src.PropString("protocols", "tcp");
            src.Prop("latency", (uint)200);
            src.Prop("tcp-timeout", (ulong)(timeout.TotalMilliseconds * 1000.0));
            // Credentials only when present — leaving user-id/user-pw unset is the anonymous path.
            if (!string.IsNullOrEmpty(ip.Username)) src.Prop("user-id", ip.Username);
            if (!string.IsNullOrEmpty(ip.Password)) src.Prop("user-pw", ip.Password!);

            // pad-added: rtspsrc creates one dynamic src pad per SDP media after SETUP. Read structure[0]'s
            // `media` + `encoding-name` and record them, then drain each pad into a throwaway fakesink so it
            // prerolls — without a downstream no-more-pads might never settle.
            onPadAdded = (_, args) =>
            {
                try
                {
                    var pad = args.NewPad;
                    if (pad is null) return;

                    // CurrentCaps once negotiated, else QueryCaps — either carries the SDP-derived
                    // `media`/`encoding-name` rtspsrc stamps on the depayloader-facing pad.
                    using var caps = pad.CurrentCaps ?? pad.QueryCaps();
                    if (caps is not null && caps.Size > 0)
                    {
                        using var s = caps.GetStructure(0);
                        var media = s?.GetString("media");
                        var enc = s?.GetString("encoding-name");
                        if (!string.IsNullOrEmpty(media) && !string.IsNullOrEmpty(enc))
                        {
                            lock (mapLock)
                            {
                                // First-writer-wins per media kind — a camera with multiple video media
                                // (rare) keeps the first; passthrough re-payloads a single mount anyway.
                                codecsByMedia.TryAdd(media!, enc!);
                            }
                        }
                    }

                    // Throwaway fakesink so the pad can flow. sync=false (drop the RTP burst, don't gate on clock)
                    // + async=false (don't hold the parent's state-change), mirroring the producer's leaf sinks.
                    var sink = ElementFactory.Make("fakesink", null);
                    if (sink is not null)
                    {
                        sink.Prop("sync", false);
                        sink.Prop("async", false);
                        pipeline.Add(sink);
                        sink.SyncStateWithParent();
                        using var sinkPad = sink.GetStaticPad("sink");
                        if (sinkPad is not null)
                        {
                            // Link failure is non-fatal for the probe: we already harvested the caps above,
                            // which is all B1 needs. Log at debug-equivalent and move on.
                            if (pad.Link(sinkPad) != PadLinkReturn.Ok)
                            {
                                logger.LogDebug("ipcam-probe: pad→fakesink link failed (caps already harvested) · url={Url}", redactedUrl);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    // Never let a handler exception escape into the GLib streaming thread — record it as a
                    // connect failure and release the gate so the wait below surfaces it deterministically.
                    busError ??= ex;
                    doneSignal.Set();
                }
            };

            // no-more-pads: rtspsrc has created a pad for every SDP media → DESCRIBE/SETUP is complete and
            // the codec map is fully populated. Release the completion gate.
            onNoMorePads = (_, _) => doneSignal.Set();

            src.PadAdded += onPadAdded;
            src.NoMorePadsEvent += onNoMorePads;

            // Drive to PLAYING, NOT PAUSED. rtspsrc is a LIVE source: in PAUSED it returns NO_PREROLL and never
            // emits its SDP-derived media pads (verified vs mediamtx — PAUSED times out, PLAYING gets pads <1s).
            // The pads (carrying encoding-name) appear only after SETUP/PLAY; the pad-added fakesinks absorb the
            // brief RTP burst and we tear down to NULL once no-more-pads settles, so only a few buffers flow. ADR-0039.
            var change = pipeline.SetState(State.Playing);
            if (change == StateChangeReturn.Failure)
            {
                throw new IpCameraConnectException(
                    $"rtspsrc could not reach PLAYING for {redactedUrl} (DESCRIBE/SETUP failed). Map to ip_camera_connect_failed.");
            }

            // Wait for no-more-pads, a bus ERROR, or timeout. Poll the bus in a short loop so an rtspsrc ERROR
            // (connection refused, 401, TLS failure) surfaces promptly. "≥1 pad with caps harvested by the
            // deadline" counts as success even if no-more-pads never fires, so a quirky camera still yields codecs.
            var deadline = DateTime.UtcNow + timeout;
            using (var bus = pipeline.Bus)
            {
                while (!doneSignal.IsSet && DateTime.UtcNow < deadline)
                {
                    // 50 ms slice: responsive to no-more-pads (which Sets the event) while still draining
                    // bus ERROR/EOS messages. TimedPopFiltered blocks at most 50 ms per iteration.
                    using var msg = bus?.TimedPopFiltered(50UL * 1_000_000UL, MessageType.Error | MessageType.Eos);
                    if (msg is null) continue;
                    if (msg.Type == MessageType.Error)
                    {
                        msg.ParseError(out var gerr, out var debug);
                        var gerrMsg = gerr?.Message ?? "<no GError message>";
                        busError = new IpCameraConnectException(
                            $"rtspsrc error for {redactedUrl}: {gerrMsg} (debug: {debug ?? "<none>"}). Map to ip_camera_connect_failed.");
                        break;
                    }
                    // EOS before any pad means the server closed the session immediately — treat as connect failure.
                    if (msg.Type == MessageType.Eos)
                    {
                        busError ??= new IpCameraConnectException(
                            $"rtspsrc reached EOS before any media pad for {redactedUrl}. Map to ip_camera_connect_failed.");
                        break;
                    }
                }
            }

            if (busError is not null)
            {
                logger.Log(LogLevel.Error, ProbeFailedEvent,
                    exception: busError,
                    state: redactedUrl,
                    formatter: (u, _) => $"ipcam-probe-failed · url={u}");
                throw busError is IpCameraConnectException
                    ? busError
                    : new IpCameraConnectException($"IP camera probe failed for {redactedUrl}.", busError);
            }

            string? video;
            string? audio;
            lock (mapLock)
            {
                codecsByMedia.TryGetValue("video", out video);
                codecsByMedia.TryGetValue("audio", out audio);
            }

            // Zero pads + no bus error within the budget == unreachable/silent camera → connect failure.
            if (video is null && audio is null)
            {
                var ex = new IpCameraConnectException(
                    $"No RTSP media pads appeared for {redactedUrl} within {timeout.TotalSeconds:0.#}s (DESCRIBE timed out or returned no media). Map to ip_camera_connect_failed.");
                logger.Log(LogLevel.Error, ProbeFailedEvent,
                    exception: ex,
                    state: redactedUrl,
                    formatter: (u, _) => $"ipcam-probe-failed · url={u}");
                throw ex;
            }

            logger.Log(LogLevel.Information, ProbeCompletedEvent,
                exception: null,
                state: (redactedUrl, video ?? "<none>", audio ?? "<none>"),
                formatter: (s, _) => $"ipcam-probe-completed · url={s.Item1} · video={s.Item2} · audio={s.Item3}");

            return new IpCameraCodecs(video, audio);
        }
        finally
        {
            // Detach handlers BEFORE teardown so the NULL transition can't re-enter them and no managed delegate
            // stays pinned to the native signal connection. src is null only if rtspsrc creation threw (no handler attached).
            if (src is not null)
            {
                if (onPadAdded is not null) src.PadAdded -= onPadAdded;
                if (onNoMorePads is not null) src.NoMorePadsEvent -= onNoMorePads;
            }

            // Explicit NULL teardown on every exit path — GStreamer lifecycle invariant (CLAUDE.md §Lifetime):
            // drive to NULL before disposing so sockets/threads release deterministically, not at finalization.
            try { pipeline.SetState(State.Null); }
            catch (Exception ex) { logger.LogWarning(ex, "ipcam-probe: pipeline SetState(NULL) threw during teardown — disposing anyway."); }

            pipeline.Dispose();
        }
    }

    /// <summary>
    /// Credential-safe rendering of <paramref name="url"/> for logging: masks the password to
    /// <c>&lt;scheme&gt;://&lt;user&gt;:***@host…</c> (splicing in <paramref name="username"/> if the URL has no
    /// userinfo). NEVER emits the password; an unparseable URL falls back to a sentinel rather than leaking.
    /// </summary>
    private static string RedactUrl(string? url, string? username)
    {
        if (string.IsNullOrEmpty(url)) return "<empty-url>";
        try
        {
            var u = new Uri(url);
            // Uri.UserInfo holds "user:pass" when the URL embeds credentials — mask the password half.
            var user = !string.IsNullOrEmpty(u.UserInfo)
                ? u.UserInfo.Split(':', 2)[0]
                : username;
            var authority = u.Port >= 0 && !u.IsDefaultPort
                ? $"{u.Host}:{u.Port.ToString(CultureInfo.InvariantCulture)}"
                : u.Host;
            var path = u.AbsolutePath;
            return string.IsNullOrEmpty(user)
                ? $"{u.Scheme}://{authority}{path}"
                : $"{u.Scheme}://{user}:***@{authority}{path}";
        }
        catch (UriFormatException)
        {
            // Unparseable URL: never echo it verbatim (it may inline credentials). Host-redacted sentinel.
            return "<unparseable-url-redacted>";
        }
    }
}
