namespace RizoCast.Contracts.Errors;

/// <summary>
/// Stable, snake_case error codes emitted in the <see cref="ErrorResponse.Code"/> field.
/// One code per failure cause; renaming is a breaking change (no backward-compat aliases).
/// Source of truth: <see href="../../docs/error-catalog.md">error-catalog.md</see>. Each
/// constant duplicates its HTTP status / emit layer from the catalog so callers pick the
/// right code without flipping files (CLAUDE.md §Doc maintenance protocol).
/// </summary>
public static class ErrorCodes
{
    /// <summary>409 · Runtime. Config saved but missing required fields (empty deviceId/element) when <c>POST /api/runtime/start</c> runs preflight. Recovery: fill the placeholders.</summary>
    public const string ConfigNotRunnable = "config_not_runnable";

    /// <summary>409 · Runtime. Selected encoder element is absent from the current codec map or its probe returned <c>available: false</c>. Recovery: reprobe or pick a different encoder.</summary>
    public const string EncoderUnavailable = "encoder_unavailable";

    /// <summary>409 · Runtime. Encoder element does not match the device's codec (e.g. <c>nvh264enc</c>
    /// selected as the AV1 element; per-device codecs, ADR-0057 (f)). Recovery: pick a compatible element for the codec.</summary>
    public const string EncoderCodecMismatch = "encoder_codec_mismatch";

    /// <summary>409 · Runtime. Configured capture device ID is not present in the hardware map. Recovery: reprobe or switch devices.</summary>
    public const string CaptureDeviceMissing = "capture_device_missing";

    /// <summary>500 · MediaCore. Physical device open failed at <c>open-capture</c> step (in-use, driver error, hotplug). Recovery: free the device / check drivers; manual retry.</summary>
    public const string CaptureOpenFailed = "capture_open_failed";

    /// <summary>500 · MediaCore. gstreamer-sharp returned an error during <c>gst_parse_launch</c> / link / state change. <c>details.gstreamerError</c> carries the upstream message.</summary>
    public const string PipelineBuildFailed = "pipeline_build_failed";

    /// <summary>500 · MediaCore. <c>gst-rtsp-server-sharp</c> could not bind the mount point. Recovery: verify port / mount / permissions.</summary>
    public const string RtspServerStartFailed = "rtsp_server_start_failed";

    /// <summary>409 · Hardware detection. A conflicting operation tried to run while detection is already in flight. Recovery: poll <c>GET /api/capture/hardware-detection/status</c> until idle.</summary>
    public const string HardwareDetectionBusy = "hardware_detection_busy";

    /// <summary>500 · Hardware detection. The detection routine itself threw. Recovery: <c>POST /api/capture/hardware-detection/rebuild</c>.</summary>
    public const string HardwareDetectionFailed = "hardware_detection_failed";

    /// <summary>409 · Runtime state. Caller requested a transition that the state machine forbids (e.g. <c>start</c> from <c>running</c>). See <see href="../../docs/runtime-states.md">runtime-states.md</see> §Transitions.</summary>
    public const string RuntimeInvalidTransition = "runtime_invalid_transition";

    /// <summary>409 · Runtime. <c>POST /api/runtime/start</c> while state is already <c>running</c>. Recovery: <c>stop</c> first.</summary>
    public const string RuntimeAlreadyRunning = "runtime_already_running";

    /// <summary>409 · Runtime. <c>POST /api/runtime/stop</c> while state is <c>idle</c>. No recovery action — it is already stopped.</summary>
    public const string RuntimeNotRunning = "runtime_not_running";

    // preview_unavailable removed (ADR-0057 (d)): its only emitter was the deleted per-source
    // levels endpoint. Device-scoped GET /api/devices/{name}/levels is always 200 once runnable.

    /// <summary>409 · RTSP. <c>rtsp.credentials.mode == "basic"</c> but only anonymous mode is supported (auth still disabled). Recovery: set <c>rtsp.credentials.mode = "anonymous"</c>, or await a basic-auth ADR.</summary>
    public const string AuthNotSupported = "auth_not_supported";

    /// <summary>500 · RTSP. Encoder/payloader parameter combination rejected at pipeline build (e.g. frame-rate denominator zero → undefined GOP). Caller sees the offending param in <c>details</c>. Recovery: fix the config.</summary>
    public const string EncoderParamInvalid = "encoder_param_invalid";

    /// <summary>500 · Any layer. Unhandled exception escaped to the endpoint. Must be accompanied by a full stack in the file log. Recovery: bug report with <c>traceId</c>.</summary>
    public const string InternalError = "internal_error";

    // Phase 2 — Receiver slice. Catalog: docs/error-catalog.md §Receiver.

    /// <summary>502 · Receiver / Source-API proxy. <c>SourceApiProxyClient</c> call timed out or got connection-refused. Recovery: bring Source back up; operator-triggered restart per ADR-0003 (no Receiver-side auto-retry).</summary>
    public const string SourceUnreachable = "source_unreachable";

    /// <summary>409 · Receiver. <c>POST /api/source/runtime/start</c> proxied to Source but Source returned a non-success body. Recovery: inspect Source logs via SourceAdminClient or proxied <c>/api/source/runtime/status</c>.</summary>
    public const string SourceRuntimeFailed = "source_runtime_failed";

    /// <summary>500 · Receiver MediaCore. <c>rtspsrc</c> failed to connect to the built RTSP URL (<see cref="Receiver.SourceLinkConfig.BuildRtspUrl"/>; TCP refused, host unreachable, secure-mode/scheme mismatch). Recovery: verify Source RTSP is bound + reachable and that secure-mode matches both ends (ADR-0055).</summary>
    public const string RtspConnectFailed = "rtsp_connect_failed";

    /// <summary>500 · Receiver MediaCore. RTSP <c>DESCRIBE</c> succeeded transport-wise but yielded no usable SDP (empty media section, unsupported transport). Recovery: check Source's RTSP server logs.</summary>
    public const string RtspDescribeFailed = "rtsp_describe_failed";

    /// <summary>500 · Receiver MediaCore. <c>rtspsrc</c> emitted <c>GstRTSPSrcTimeout</c> — Source stopped sending RTP within the configured <c>tcp-timeout</c>. Recovery: investigate Source-side encoder stall; operator-triggered <c>runtime/restart</c>.</summary>
    public const string RtspStreamTimeout = "rtsp_stream_timeout";

    /// <summary>500 · Receiver MediaCore. <c>rtspsrc</c> emitted EOS while the runtime expected a live stream. Recovery: same as <see cref="RtspStreamTimeout"/>.</summary>
    public const string RtspUnexpectedEos = "rtsp_unexpected_eos";

    /// <summary>500 · Receiver MediaCore. RTP caps surfaced an <c>encoding-name</c> the depay/parse path does not support (not in {<c>H264, AV1, OPUS, MPEG4-GENERIC</c>}). Recovery: change Source's encoder preset to a supported pair.</summary>
    public const string MediaFactsUnsupported = "media_facts_unsupported";

    /// <summary>409 · Receiver runtime preflight. <see cref="Receiver.RecordingConfig.Root"/> does not exist under <c>wwwroot/</c> and could not be created. Recovery: fix permissions or create the directory manually.</summary>
    public const string RecordingRootMissing = "recording_root_missing";

    /// <summary>500 · Receiver MediaCore. <c>filesink</c> reported <c>ENOSPC</c>. Recovery: free disk space; restart.</summary>
    public const string RecordingDiskFull = "recording_disk_full";

    /// <summary>500 · Receiver MediaCore. Recording branch queue overflowed because the muxer/disk could not keep up. Recording MUST NOT drop buffers (CLAUDE.md §Startup gates) — overflow is a hard failure. Recovery: faster storage or reduce bitrate.</summary>
    public const string RecordingOverflow = "recording_overflow";

    /// <summary>409 · Receiver runtime preflight. <see cref="Receiver.RecordingConfig.Container"/> maps to no muxer (unreachable today via closed enum; reserved). Recovery: pick a supported container.</summary>
    public const string RecordingContainerUnsupported = "recording_container_unsupported";

    /// <summary>409 · Receiver runtime preflight. <see cref="Receiver.DashConfig.Root"/> does not exist under <c>wwwroot/</c> and could not be created. Symmetric to <see cref="RecordingRootMissing"/>.</summary>
    public const string DashRootMissing = "dash_root_missing";

    /// <summary>500 · Receiver MediaCore. <c>cmafmux</c> emitted bus error (init segment malformed, fragment alignment failure). Recovery: check Source's encoder output via VLC pull from <c>rtsp://&lt;source&gt;</c>; reset Source pipeline.</summary>
    public const string DashBranchFailed = "dash_branch_failed";

    /// <summary>409 · Receiver runtime preflight. Both <see cref="Receiver.RecordingConfig.Enabled"/> and <see cref="Receiver.DashConfig.Enabled"/> are false. Recovery: enable at least one branch.</summary>
    public const string NoUsableBranch = "no_usable_branch";

    /// <summary>500 · Receiver MediaCore. A branch (recording or LL-DASH) failed to reach <c>PLAYING</c> within the startup deadline. Recovery: inspect bus errors from the failing branch in the file log.</summary>
    public const string BranchStartupTimeout = "branch_startup_timeout";

    // Phase 7 — Secure transport (TLS for HTTP/WS/RTSP). Catalog: docs/error-catalog.md §TLS.
    // All three are boot/ingest fail-fast paths — TLS misconfig never degrades to silent
    // plaintext (ADR-0037 + CLAUDE.md §Fail fast).

    /// <summary>500 · Hosting / MediaCore. Boot-time TLS cert load/parse/password failure — Kestrel PFX/PEM (Source + Receiver) or Source RTSP's <c>g_tls_certificate_new_from_pem</c>. No plaintext fallback (<see href="../../../docs/adr/0037-tls-for-http-ws-rtsp-surfaces.md">ADR-0037</see>). Recovery: fix cert path/password, restart (certs are boot-only).</summary>
    public const string TlsCertLoadFailed = "tls_cert_load_failed";

    /// <summary>500 · Receiver MediaCore. <c>rtspsrc</c> TLS handshake with the Source RTSPS endpoint failed (server cert untrusted, expired, or hostname mismatch). Ingest faults rather than silently downgrading. Recovery: trust or renew the operator-provisioned Source cert on the Receiver.</summary>
    public const string RtspsHandshakeFailed = "rtsps_handshake_failed";

    /// <summary>502 · Receiver / Source-API proxy. <c>SourceApiProxyClient</c> TLS validation against the Source <c>https://</c> API failed (untrusted/expired/mismatched cert). Distinct from <see cref="SourceUnreachable"/> (which is transport-reachability). Recovery: pin or trust the operator-provisioned Source cert on the Receiver.</summary>
    public const string TlsTrustFailed = "tls_trust_failed";

    /// <summary>500 · Source API. <c>POST /api/tls/provision</c> failed to generate/write the app-generated self-signed cert (RSA/cert build error or PEM write failure). Provisioning writes cert FILES only, never config (<see href="../../../docs/adr/0054-https-toggle-admin-app-generated-self-signed-cert.md">ADR-0054</see> + ADR-0010). Recovery: ensure <c>data/certs/</c> is writable with free disk, retry.</summary>
    public const string TlsProvisionFailed = "tls_provision_failed";

    // Phase 8 — External IP camera source. Catalog: docs/error-catalog.md §IP camera. ADR-0038/0039.

    /// <summary>500 · Source MediaCore. <c>rtspsrc</c> could not connect to <see cref="Source.IpCameraConfig.Url"/> (unreachable, refused, RTSP auth rejected, or TLS handshake failure on <c>rtsps://</c>). Surfaces at mount/probe, not save-time (ADR-0010). Recovery: verify URL/credentials/reachability.</summary>
    public const string IpCameraConnectFailed = "ip_camera_connect_failed";

    /// <summary>500 · Source MediaCore. The camera's RTSP <c>DESCRIBE</c> advertised a codec the ingest path cannot handle (passthrough: no matching <c>rtp*pay</c>; decode: no matching decoder). Codec facts come from the camera, never config (CLAUDE.md §Control vs media plane). Recovery: reconfigure the camera to a supported codec.</summary>
    public const string IpCameraCodecUnsupported = "ip_camera_codec_unsupported";

    // Phase 9 — Desktop / screen capture source. Catalog: docs/error-catalog.md §Desktop capture. ADR-0040.

    /// <summary>500 · Source MediaCore. Desktop capture could not start: <c>d3d11screencapturesrc</c> absent from the bundle (missing <c>gstd3d11.dll</c>), or <see cref="Source.DesktopCaptureConfig.MonitorIndex"/> out of range. Fail-fast at producer-open / runtime-start, no soft retry (ADR-0010, mirrors <see cref="EncoderUnavailable"/>). See <see href="../../../docs/adr/0040-windows-screen-capture-element-and-addressing.md">ADR-0040</see>. Recovery: install the d3d11 plugin and pick a valid monitor index.</summary>
    public const string DesktopCaptureUnavailable = "desktop_capture_unavailable";

    // Phase 10 — Virtual devices (multi-source composition + multi-mount RTSP).
    // Catalog: docs/error-catalog.md §Virtual devices. ADR-0042/0043/0044.

    /// <summary>409/500 · Source. A <see cref="Source.VirtualDevice"/> references a pool source id
    /// (<see cref="Source.VirtualDevice.VideoSourceIds"/> / <see cref="Source.VirtualDevice.AudioSourceIds"/>)
    /// that does not resolve in its pool (<see cref="Source.SourceConfig.VideoSources"/> /
    /// <see cref="Source.SourceConfig.AudioSources"/>, ADR-0057 (a)). Surfaced at device mount by
    /// <see cref="Source.SourceConfigRunnability.CheckDeviceRunnability"/> (CLAUDE.md §Fail fast), not save-time
    /// (<see href="../../../docs/adr/0044-multi-mount-rtsp-virtual-devices.md">ADR-0044</see> + ADR-0010).
    /// Recovery: fix the references or add the missing pool source.</summary>
    public const string ViewSourceUnresolved = "view_source_unresolved";

    /// <summary>409/500 · Source. A <see cref="Source.VirtualDevice"/> cannot mount: structural rule violated
    /// (cell count outside 1..4, duplicate/out-of-range quadrant) or a resolved pool source is not itself
    /// runnable (missing deviceId/format/url). Companion of <see cref="ViewSourceUnresolved"/> for
    /// "resolves but cannot run". Surfaced by <see cref="Source.SourceConfigRunnability.CheckDeviceRunnability"/>.
    /// ADR-0044. Recovery: complete the source's capture config or fix the device layout.</summary>
    public const string DeviceNotRunnable = "device_not_runnable";

    /// <summary>500 · Source RTSP. Two <see cref="Source.VirtualDevice"/> entries claim the same mount segment
    /// (<see cref="Source.VirtualDevice.Name"/> → <c>/devices/&lt;name&gt;</c>). Fail-fast at mount, no silent
    /// last-writer-wins (<see href="../../../docs/adr/0044-multi-mount-rtsp-virtual-devices.md">ADR-0044</see>).
    /// Recovery: give each device a unique name.</summary>
    public const string DeviceMountConflict = "device_mount_conflict";

    /// <summary>400 · Receiver runtime. <c>POST /api/runtime/start</c> body absent or <c>deviceName</c> blank
    /// (client bug — WebClient always sends the selected device). Recovery: supply a non-blank <c>deviceName</c>.</summary>
    public const string DeviceNameRequired = "device_name_required";

    /// <summary>404 · Source / Receiver. Source: a device-scoped endpoint (<c>GET /api/devices/{name}/preview</c> /
    /// <c>/levels</c>, <see href="../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057</see> (d))
    /// names no configured <see cref="Source.VirtualDevice"/> (mirrors the RTSP mount's 404-until-fixed posture;
    /// recovery: create the device or fix the URL). Receiver: <c>POST /api/runtime/start</c> named a device that
    /// Source's <c>GET /api/devices</c> no longer lists (recovery: refresh the device list and retry).</summary>
    public const string DeviceNotFound = "device_not_found";

    /// <summary>409 · Source. <c>GET /api/devices/{name}/preview</c> (MJPEG) called on an audio-only
    /// <see cref="Source.VirtualDevice"/> (0 video sources, valid iff ≥1 audio, ADR-0058) — no video canvas to
    /// stream; preview is levels-only (SourceAdminClient polls <c>/levels</c>). Defensive fail-fast so a stray
    /// call gets a precise diagnostic, not a silent empty stream. See
    /// <see href="../../../docs/adr/0058-audio-only-virtual-device.md">ADR-0058</see>. Recovery: use <c>/levels</c>.</summary>
    public const string DeviceVideoAbsent = "device_video_absent";
}
