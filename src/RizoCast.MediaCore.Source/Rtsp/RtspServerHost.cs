using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Encoding;
using RizoCast.MediaCore.Source.Lifecycle;
using RizoCast.MediaCore.Source.Pipeline;
using RizoCast.MediaCore.Source.Rtsp.Native;
using MainLoop = GLib.MainLoop;
using Thread = System.Threading.Thread;
using CancellationToken = System.Threading.CancellationToken;
using Task = System.Threading.Tasks.Task;
using TaskCompletionSource = System.Threading.Tasks.TaskCompletionSource;
using TaskCreationOptions = System.Threading.Tasks.TaskCreationOptions;
using TaskScheduler = System.Threading.Tasks.TaskScheduler;
using Timeout = System.Threading.Timeout;

namespace RizoCast.MediaCore.Source.Rtsp;

/// <summary>
/// Hosted service that owns the GStreamer RTSP server's lifetime: server bind, client connect/disconnect →
/// <see cref="ICaptureLifecycle"/>, shared media factories, and the per-server auth matrix
/// (none / TLS / basic / basic+TLS — <see href="../../../../docs/adr/0071-rtsp-basic-auth.md">ADR-0071</see>,
/// <see href="../../../../docs/adr/0037-tls-for-http-ws-rtsp-surfaces.md">ADR-0037</see>). Architecture
/// per <see href="../../../../docs/adr/0016-gst-rtsp-server-via-pinvoke.md">ADR-0016</see>.
///
/// <para>
/// <b>Boot sequence.</b> Ensure GStreamer init → start the dedicated GLib MainLoop thread (gst-rtsp-server
/// signals/watches fire there) → create server, set service+address, build the auth object (cert and/or basic
/// credential, with the credential fail-fast in <see cref="BindAndAttach"/>), mount the per-device + passthrough
/// factories → hook <c>client-connected</c> → attach to the default GMainContext (non-zero = bound, zero = bind
/// failure).
/// </para>
///
/// <para>
/// <b>Hardware acquire path (since Phase 10 rework).</b> Producers are acquired per-device on
/// <c>media-configure</c>, NOT per RTSP client. A device factory's <c>gst_parse_launch</c> is the full
/// composition pipeline pulling from the producers' raw fan-outs; <c>shared=true</c> means a second concurrent
/// client reuses the same media.
/// </para>
/// </summary>
internal sealed class RtspServerHost : BackgroundService, IRtspClientKicker, IRtspViewerCount, IDeviceRuntimeProvider
{
    /// <summary>Event ID range 5800–5899 reserved for RTSP server events.</summary>
    private static readonly EventId ServerBoundEvent = new(5801, "Rtsp-server-bound");
    private static readonly EventId ServerStartFailedEvent = new(5802, "Rtsp-server-start-failed");
    private static readonly EventId ServerStoppingEvent = new(5803, "Rtsp-server-stopping");
    private static readonly EventId ClientConnectedEvent = new(5810, "Rtsp-client-connected");
    private static readonly EventId ClientClosedEvent = new(5811, "Rtsp-client-closed");
    private static readonly EventId LaunchStringEvent = new(5830, "Rtsp-factory-launch");
    private static readonly EventId MediaErrorEvent = new(5831, "Rtsp-media-bus-error");
    private static readonly EventId MediaWarningEvent = new(5832, "Rtsp-media-bus-warning");

    private readonly ICaptureConfigReader _configReader;
    private readonly ICaptureLifecycle _lifecycle;
    private readonly ICapturePipelineHost _pipelineHost;
    private readonly IRtspSessionLogFactory _sessionLogFactory;
    private readonly Preview.PreviewConnectionRegistry _previewConnections;
    private readonly DeviceLevelsSnapshotStore _deviceLevels;
    private readonly ILogger<RtspServerHost> _logger;
    private readonly IHostApplicationLifetime _appLifetime;

    // Optional cross-layer hook (ADR-0064): invoked when a device media bus reports a hardware
    // video-encoder session-open failure (the hybrid-laptop NVENC priming gap) so the Source layer can
    // re-prime the driver and the client's next reconnect streams. Null when no primer is registered
    // (tests / passthrough-only hosts) — the bus error is then just logged as before.
    private readonly IEncoderRecoveryHook? _encoderRecovery;
    private readonly ConcurrentDictionary<IntPtr, ClientSession> _clients = new();

    // Per-device runtime state for IDeviceRuntimeProvider (ADR-0065).
    // _activeMediaByDevice: count of currently-prepared medias per device name (active = count > 0).
    // _viewersByDevice:     number of clients that issued PLAY for that device (best-effort native).
    private readonly ConcurrentDictionary<string, int> _activeMediaByDevice = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _viewersByDevice = new(StringComparer.Ordinal);

    // Long-lived native pieces. Disposed in StopAsync. SafeHandles guard against
    // double-free even if dispose order is unexpected.
    private RtspServerSafeHandle? _server;
    private RtspMountPointsSafeHandle? _mounts;

    // RTSPS (ADR-0037): TLS cert + auth carrier, alive for the server's lifetime. The server
    // takes its own ref on the auth (set_auth = transfer-none), so we still own + unref these.
    // Rebuilt each BindAndAttach; disposed AFTER the server in both teardown paths.
    private Native.GTlsCertificateSafeHandle? _tlsCert;
    private Native.RtspAuthSafeHandle? _auth;
    private uint _attachId;
    private MainLoop? _loop;
    private Thread? _loopThread;

    // GC root for the server's `client-connected` signal delegate (field, not a lambda, so the GC can't collect it
    // while the native connection is live). No closure-notify needed — the host outlives all clients and the server
    // handle (which severs the connection) is disposed before the field.
    private GstRtspServerInterop.ClientConnectedHandler? _clientConnectedDelegate;

    // Multi-mount table (ADR-0044 §1): one factory per virtual device at /devices/<name>, plus an optional
    // standalone IP-camera passthrough mount. Each mount's signal delegates are GC-rooted in its MountEntry (not
    // host fields), so they survive a per-device recycle that drops one entry but keeps others.
    private readonly RtspMountTable _mountTable = new();

    // GC root for the IP-camera passthrough factory's `media-configure` (bus-watch only — passthrough has no
    // composition wiring). Lives on the host because passthrough is a single standalone mount, not a device.
    private GstRtspServerInterop.MediaConfigureHandler? _passthroughMediaConfigureDelegate;
    private readonly System.Collections.Generic.List<GstRtspServerInterop.BusFunc> _passthroughBusWatchDelegates = new();

    // GC root for an in-flight recycle's idle handler (GLib invokes it from native code). Assigned at
    // OnConfigChanged, cleared inside the handler after the one-shot fires.
    private GLib.IdleHandler? _pendingRecycleHandler;

    // The IP-camera passthrough mount (ADR-0038/0039): a standalone factory bypassing producers/composition
    // (self-contained rtspsrc→depay→parse→rtppay). Non-null = mounted here. Passthrough never acquires producers,
    // so OnClientConnected only tracks sessions for logging + kick.
    private string? _passthroughMountPath;

    // Config last applied to the mounted server. OnConfigChanged diffs it to decide full-rebuild vs per-device
    // recycle (ADR-0044 §4). Written only on the GLib loop thread (no sync needed). Null until the first mount.
    private SourceConfig? _appliedCfg;

    public RtspServerHost(
        ICaptureConfigReader configReader,
        ICaptureLifecycle lifecycle,
        ICapturePipelineHost pipelineHost,
        IRtspSessionLogFactory sessionLogFactory,
        Preview.PreviewConnectionRegistry previewConnections,
        DeviceLevelsSnapshotStore deviceLevels,
        ILogger<RtspServerHost> logger,
        IHostApplicationLifetime appLifetime,
        IEncoderRecoveryHook? encoderRecovery = null)
    {
        _configReader = configReader;
        _lifecycle = lifecycle;
        _pipelineHost = pipelineHost;
        _sessionLogFactory = sessionLogFactory;
        _previewConnections = previewConnections;
        _deviceLevels = deviceLevels;
        _logger = logger;
        _appLifetime = appLifetime;
        // Optional (defaulted null): DI injects the Source-layer NvencPrimer when registered; absent in
        // tests / passthrough-only hosts, where the container supplies the default per the ctor signature.
        _encoderRecovery = encoderRecovery;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cfg = _configReader.Current;

        // GStreamer init is owned by SourceBootstrapHostedService, whose StartAsync runs to completion before ours,
        // so Gst.Application.Init has already run. We do NOT cross-reference RizoCast.Source.Capture from here
        // (arrows point Source → MediaCore.Source, never reverse).

        // GLib main loop must be running BEFORE server.Attach for client-connected signals to fire. Background
        // thread isolates it from ASP.NET's threads; named for dumps.
        _loop = new MainLoop();
        _loopThread = new Thread(_loop.Run)
        {
            IsBackground = true,
            Name = "rzc-rtsp-main-loop",
        };
        _loopThread.Start();

        // Subscribe BEFORE any bind: with deferred server creation the auto-seed ConfigChanged drives the first
        // BindAndAttach, so we must not miss it even if it lands while we're still in ExecuteAsync.
        _configReader.ConfigChanged += OnConfigChanged;

        // Defer server creation until the config is runnable: a boot-time destroy+recreate on the same port (when
        // auto-seed lands seconds after BindAndAttach) races native server finalize on marginal driver state
        // (post-TDR, hybrid GPUs) and crashes the host. Operator-driven recycles run during warm state, so are safe.
        if (IsConfigRunnable(cfg) || cfg.Devices.Count > 0)
        {
            try
            {
                BindAndAttach(cfg);
                _appliedCfg = cfg;
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Error, ServerStartFailedEvent,
                    exception: ex,
                    state: 0,
                    formatter: (_, _) => "rtsp-server start failed");
                // Trigger host shutdown so the operator gets a clear "host crashed on
                // boot" signal instead of a half-running process. Re-throw so the host's
                // start sequence fails with the original exception.
                _appLifetime.StopApplication();
                throw;
            }
        }
        else
        {
            _logger.LogInformation(
                "rtsp-server boot deferred · nothing to mount · videoSources={VideoSources} audioSources={AudioSources} " +
                "devices={Devices}. Server will be created on the next ConfigChanged that brings a mountable config " +
                "(auto-seed after hardware detection completes, or operator save via /admin Settings).",
                cfg.VideoSources.Count,
                cfg.AudioSources.Count,
                cfg.Devices.Count);
        }

        // Keep the BackgroundService task alive until shutdown — the GLib loop runs the server in its own thread.
        return Task.Delay(Timeout.Infinite, stoppingToken).ContinueWith(_ => { }, TaskScheduler.Default);
    }

    /// <summary>
    /// "Should ExecuteAsync attempt BindAndAttach?" gate. Since the Phase 10 rework the server
    /// hosts ONLY device mounts + the standalone IP-camera passthrough mount (the legacy global
    /// video/audio substream gates were deleted with ADR-0057): bind when a passthrough candidate
    /// exists — the device-count check lives at the call sites. Cheap — list inspection.
    /// </summary>
    private static bool IsConfigRunnable(SourceConfig cfg) => HasPassthroughCandidate(cfg);

    /// <summary>The pool's first video source is an IP camera in passthrough mode (ADR-0039) — the
    /// standalone passthrough mount target (<see cref="TryMountPassthrough"/>). Preserved Phase 8
    /// first-video semantics over the split pool (ADR-0057 (a)).</summary>
    private static bool HasPassthroughCandidate(SourceConfig cfg)
    {
        var video = cfg.VideoSources.Count > 0 ? cfg.VideoSources[0] : null;
        return video?.Kind == VideoSourceKind.IpCamera && video.IpCamera?.Mode == IpCameraMode.Passthrough;
    }

    /// <summary>
    /// Builds the server, configures address/port, optionally mounts the media factory if
    /// the config is runnable, hooks the client-connected signal, and attaches the server
    /// to the default GMainContext. Throws when the bind fails (e.g. port in use); the
    /// caller decides whether that's a fatal boot error (initial ExecuteAsync) or a
    /// recoverable one (hot-reload — we just log and leave the host running with no RTSP).
    ///
    /// <para>
    /// Must run on the GLib main-loop thread when called from <see cref="OnConfigChanged"/>;
    /// the initial call from ExecuteAsync runs on the BackgroundService task thread, which
    /// is safe because the loop hasn't seen any GstRTSPServer state yet.
    /// </para>
    /// </summary>
    private void BindAndAttach(SourceConfig cfg)
    {
        _server = RtspServerSafeHandle.Create();
        GstRtspServerInterop.RtspServerSetService(_server.Raw, cfg.Rtsp.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        // Bind address from cfg (ADR-0027; default 127.0.0.1). "0.0.0.0" is the operator's explicit opt-in to
        // public exposure (auth/TLS posture unchanged). Empty/null falls back to loopback, not "any interface".
        var bindAddress = string.IsNullOrWhiteSpace(cfg.Rtsp.BindAddress) ? "127.0.0.1" : cfg.Rtsp.BindAddress;
        GstRtspServerInterop.RtspServerSetAddress(_server.Raw, bindAddress);

        // Build + attach the single per-server GstRTSPAuth (TLS cert and/or basic credential), including the
        // basic-auth credential fail-fast. No-op for plaintext anonymous. ADR-0037/0071.
        BuildServerAuth(cfg);

        // Mount-points created ONCE; the server attaches once and serves ALL device factories (ADR-0044 §2).
        // Order: create mount-points, hook client-connected, then mount each runnable device + optional passthrough.
        _mounts = RtspMountPointsSafeHandle.FromServer(_server!);
        HookClientConnected();
        var mountedCount = MountAllDevices(cfg);
        var passthroughMounted = TryMountPassthrough(cfg);
        var factoryMounted = mountedCount > 0 || passthroughMounted;

        // Attach. Non-zero source id = success; 0 = bind failure (port in use, privileged port, or address not on
        // any local NIC) → rtsp_server_start_failed.
        var attachId = GstRtspServerInterop.RtspServerAttach(_server.Raw, IntPtr.Zero);
        if (attachId == 0)
        {
            throw new InvalidOperationException(
                $"gst_rtsp_server_attach returned 0 — bind {bindAddress}:{cfg.Rtsp.Port} failed (port in use, privileged port without permission, or address not assigned to any local interface). Map to error code rtsp_server_start_failed.");
        }
        _attachId = attachId;

        // Scheme: rtsps:// once a cert is attached (ADR-0037), else rtsp://. No single mount point — log the device
        // count + passthrough mount if present.
        var scheme = cfg.Tls is not null ? "rtsps" : "rtsp";
        var baseUrl = $"{scheme}://{bindAddress}:{cfg.Rtsp.Port}";
        var boundUrl = factoryMounted
            ? $"{baseUrl} · devices={mountedCount}" + (passthroughMounted ? $" · passthrough={cfg.Rtsp.MountPoint}" : string.Empty)
            : $"{baseUrl} (idle · no factory mounted)";
        _logger.Log(LogLevel.Information, ServerBoundEvent,
            exception: null,
            state: (boundUrl, factoryMounted),
            formatter: (s, _) => $"rtsp-server-bound · url={s.Item1} · factoryMounted={s.Item2}");
    }

    /// <summary>
    /// Build the single per-server <c>GstRTSPAuth</c> (ADR-0071 OQ1: one credential pair for all mounts) and
    /// attach it to <see cref="_server"/>. It carries the TLS cert (ADR-0037, when secure-mode) AND/OR the
    /// basic-auth credential, covering the {none, TLS, basic, basic+TLS} matrix. No-op for plaintext anonymous
    /// (no auth object → permission checks stay off → byte-identical to pre-Phase-7). The auth + cert handles are
    /// disposed AFTER the server in <see cref="DetachAndTearDown"/> (server → auth → cert teardown order).
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <c>auth_credentials_missing</c> (basic mode with empty username/password — runtime gate; ADR-0010 leaves
    /// save-time unvalidated) or <c>tls_cert_load_failed</c> (cert load / native token alloc failure). Both ride
    /// <see cref="ExecuteAsync"/>'s catch → host shutdown, matching the file's string-prefixed error convention.
    /// </exception>
    private void BuildServerAuth(SourceConfig cfg)
    {
        var creds = cfg.Rtsp.Credentials;
        var basicAuth = creds.Mode == CredentialsMode.Basic;

        // Basic-auth requires both fields. Reaching bind with mode=basic + empty user/pass would create an
        // unsatisfiable login (every client 401s) — fail loud, not silent half-start. Maps to auth_credentials_missing.
        if (basicAuth && (string.IsNullOrEmpty(creds.Username) || string.IsNullOrEmpty(creds.Password)))
        {
            throw new InvalidOperationException(
                "auth_credentials_missing: rtsp.credentials.mode=basic requires non-empty username and password.");
        }

        // No TLS and no basic → no auth object, permission checks stay off (plaintext anonymous). Leave early.
        if (cfg.Tls is null && !basicAuth)
        {
            return;
        }

        _auth = Native.RtspAuthSafeHandle.Create();

        // Create a media-factory-role token, hand it live to <paramref name="use"/>, and ALWAYS unref our ref
        // (the consuming call — add_basic / set_default_token — takes its own ref, transfer-none). Centralizes the
        // native-refcount finally-unref dance so the two credential paths can't drift or leak a token ref.
        void WithRoleToken(string role, Action<IntPtr> use)
        {
            var token = GstRtspServerInterop.RtspTokenNew(
                GstRtspServerInterop.TokenMediaFactoryRole, GstRtspServerInterop.GTypeString, role, IntPtr.Zero);
            if (token == IntPtr.Zero)
                throw new InvalidOperationException($"tls_cert_load_failed: gst_rtsp_token_new returned NULL (role={role}).");
            try { use(token); }
            finally { GstRtspServerInterop.MiniObjectUnref(token); }
        }

        if (cfg.Tls is { } tlsCfg)
        {
            // RTSPS per ADR-0037: load the operator cert and attach it; from this point the server accepts ONLY
            // TLS-negotiated clients (rtsps://). auth-mode stays NONE — TLS is decoupled from client authentication
            // (the basic credential, if any, is layered on independently below).
            var pem = RtspTlsCertificateLoader.ToCombinedPem(tlsCfg, AppContext.BaseDirectory);
            var certPtr = GstRtspServerInterop.TlsCertificateNewFromPem(pem, (IntPtr)(-1), out var errPtr);
            if (certPtr == IntPtr.Zero)
            {
                var msg = ReadGErrorMessage(errPtr) ?? "<no GError>";
                if (errPtr != IntPtr.Zero) GstRtspServerInterop.GErrorFree(errPtr);
                throw new InvalidOperationException($"tls_cert_load_failed: g_tls_certificate_new_from_pem failed — {msg}");
            }
            if (errPtr != IntPtr.Zero) GstRtspServerInterop.GErrorFree(errPtr); // defensive: GIO may set a non-fatal warning
            _tlsCert = Native.GTlsCertificateSafeHandle.Adopt(certPtr);
            GstRtspServerInterop.RtspAuthSetTlsAuthenticationMode(_auth.Raw, GstRtspServerInterop.GTlsAuthenticationNone);
            GstRtspServerInterop.RtspAuthSetTlsCertificate(_auth.Raw, _tlsCert.Raw);
            _logger.LogInformation("rtsp-server TLS enabled (rtsps://) · certKind={CertKind} (ADR-0037)", tlsCfg.CertKind);
        }

        if (basicAuth)
        {
            // Map base64(user:pass) → a token carrying BasicAuthRole; the factory grants that role access+construct
            // (ApplyFactoryTransportAndPermissions). No default token in basic mode → unauthenticated clients get
            // RTSP 401 (that is the whole point). ADR-0071. This holds over both plaintext and TLS: requesting basic
            // intentionally disallows anonymous, so omitting the anonymous default token 401s any client lacking the
            // basic credential.
            WithRoleToken(GstRtspServerInterop.BasicAuthRole, token =>
            {
                var basic = GstRtspServerInterop.RtspAuthMakeBasic(creds.Username!, creds.Password!);
                try { GstRtspServerInterop.RtspAuthAddBasic(_auth!.Raw, basic, token); } // auth refs token; transfer-none
                finally { if (basic != IntPtr.Zero) GstRtspServerInterop.GFree(basic); } // make_basic = transfer-full gchar*
            });
            // SECURITY: log mode + username ONLY (never the password — charter §Security).
            _logger.LogInformation("rtsp-server basic-auth enabled · username={Username} (ADR-0071)", creds.Username);
        }
        else
        {
            // TLS-only (no basic): anonymous-over-TLS keeps the anon default token so unauthenticated rtsps://
            // clients are served (ADR-0037). Attaching auth turns on factory permission checks; without a default
            // token whose role the factory grants, gst-rtsp-server would 401 every client.
            WithRoleToken(GstRtspServerInterop.AnonymousRole, token =>
                GstRtspServerInterop.RtspAuthSetDefaultToken(_auth!.Raw, token));
        }

        GstRtspServerInterop.RtspServerSetAuth(_server!.Raw, _auth.Raw);
    }

    /// <summary>
    /// Mount one factory per RUNNABLE device at <c>/devices/&lt;name&gt;</c> (Phase 10 D1, ADR-0044 §2). Returns
    /// the number of devices mounted. Non-runnable devices are skipped (NOT mounted — RTSP 404 until fixed,
    /// matching the soft-fail posture of the legacy encoder-unavailable path; <c>device_not_runnable</c>). A
    /// duplicate mount path (two devices with the same name) is skipped with <c>device_mount_conflict</c>.
    /// </summary>
    private int MountAllDevices(SourceConfig cfg)
    {
        var count = 0;
        foreach (var device in cfg.Devices)
        {
            if (MountDeviceFactory(cfg, device))
            {
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Inverse of <see cref="BindAndAttach"/>: detach the server's GSource (no new connections), drop client
    /// sessions, dispose mount-points + server SafeHandles. Must run on the GLib loop thread — touching
    /// <see cref="_server"/> mid-iteration is UB in gst-rtsp-server.
    /// </summary>
    private void DetachAndTearDown()
    {
        if (_attachId != 0)
        {
            // GSource removal BEFORE handle disposal: the source's destroy callback releases the server's internal
            // refs; removing first avoids a callback firing against a half-disposed GObject.
            GstRtspServerInterop.GSourceRemove(_attachId);
            _attachId = 0;
        }

        KickClientsLocked(reason: "recycle");

        // Release every device mount's source handles explicitly (ADR-0044 §6): disposing mount-points fires
        // unprepared, but that race is unreliable on full teardown. Each binding's CAS makes a later unprepared a no-op.
        ReleaseAllDeviceBindings(_mountTable.Clear());
        _passthroughMountPath = null;
        _passthroughMediaConfigureDelegate = null;
        _passthroughBusWatchDelegates.Clear();

        // Mount points hold the factories; dispose them first so the factory unref chain runs before the server
        // itself is disposed. Server unref then releases the socket so the new BindAndAttach can grab the port.
        _mounts?.Dispose();
        _mounts = null;
        _server?.Dispose();
        _server = null;
        // Auth holds a ref on the cert; the (now-disposed) server held a ref on the auth. Release in
        // server → auth → cert order so each GObject's refcount unwinds cleanly.
        _auth?.Dispose(); _auth = null;
        _tlsCert?.Dispose(); _tlsCert = null;
        // ClientConnectedDelegate's GC root is no longer needed — the signal connection died with the server unref.
        _clientConnectedDelegate = null;
    }

    /// <summary>
    /// Release every <see cref="DeviceMediaBinding"/> across a set of mount entries (full teardown / full recycle).
    /// Fire-and-forget on the threadpool — releasing a binding may await producer teardown which must not block the
    /// GLib loop thread. Each entry's binding refs are cleared; the binding CAS makes any concurrent unprepared a no-op.
    /// </summary>
    private void ReleaseAllDeviceBindings(System.Collections.Generic.IReadOnlyList<MountEntry> entries)
    {
        foreach (var entry in entries)
        {
            foreach (var binding in entry.Bindings)
            {
                var b = binding;
                _ = Task.Run(async () =>
                {
                    try { await b.ReleaseAsync().ConfigureAwait(false); }
                    catch (Exception ex) { _logger.LogError(ex, "device binding release during teardown threw · device={Device}", b.Device.Name); }
                });
            }
            entry.ClearBindings();
        }
    }

    /// <summary>
    /// Common kick path used by both <see cref="DetachAndTearDown"/> (factory recycle on
    /// config change) and <see cref="KickAllClientsAsync"/> (W1b4/T3 /api/runtime/stop).
    /// Must run on the GLib main-loop thread — <c>gst_rtsp_client_close</c> is not
    /// thread-safe.
    ///
    /// <para>
    /// Two things happen in order per client:
    /// <list type="number">
    ///   <item><description><c>gst_rtsp_client_close</c> — explicit TCP-level termination
    ///     of the RTSP session. Without this, an in-flight VLC keeps its TCP connection
    ///     open through the swap; its session's media gets torn down on our side but the
    ///     client doesn't know, so it sits there displaying the last frame while the time
    ///     bar keeps incrementing locally. The call sends a final RTSP response and
    ///     severs the socket — VLC sees a clean disconnect and either reconnects (typical
    ///     default) or surfaces an end-of-stream.</description></item>
    ///   <item><description>Lifecycle handle release — decrement refcount so
    ///     CaptureLifecycle's bookkeeping matches reality. Done on the threadpool because
    ///     handle.Dispose may await (closing branch pipelines drains buffers) and we can't
    ///     block the GLib loop. After RtspClientClose the client-side TCP is dead, but the
    ///     managed handle survives as a refcount entry until disposed.</description></item>
    /// </list>
    /// </para>
    /// </summary>
    private void KickClientsLocked(string reason)
    {
        foreach (var kvp in _clients)
        {
            var clientPtr = kvp.Key;
            try
            {
                GstRtspServerInterop.RtspClientClose(clientPtr);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "gst_rtsp_client_close failed for client 0x{Ptr:X} during {Reason} — proceeding anyway.",
                    clientPtr.ToInt64(), reason);
            }

            var session = kvp.Value;
            // Per-session log: close the file before tearing down the lifecycle handle.
            // Ordering doesn't strictly matter, but doing it on the GLib loop thread
            // (here) avoids contending with the threadpool-task release below.
            try
            {
                session.SessionLog?.Log("kicked", new Dictionary<string, object?>
                {
                    ["reason"] = reason,
                });
                session.SessionLog?.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "rtsp-session log dispose failed during {Reason} · session={SessionId}", reason, session.SessionId);
            }

            if (!session.AcquireTcs.TrySetCanceled())
            {
                // Already resolved with a handle — dispose off the loop.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var handle = await session.AcquireTcs.Task.ConfigureAwait(false);
                        await handle.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "rtsp-client lifecycle release during {Reason} failed · session={SessionId}",
                            reason, session.SessionId);
                    }
                });
            }
        }
        _clients.Clear();
    }

    /// <inheritdoc cref="IRtspViewerCount.ActiveClientCount"/>
    public int ActiveClientCount => _clients.Count;

    /// <inheritdoc cref="IRtspViewerCount.ActiveClientCountChanged"/>
    public event EventHandler? ActiveClientCountChanged;

    /// <summary>Raises <see cref="ActiveClientCountChanged"/> on the GLib loop thread (safe: event handlers are lightweight).</summary>
    private void RaiseViewerCountChanged() => ActiveClientCountChanged?.Invoke(this, EventArgs.Empty);

    /// <inheritdoc cref="IDeviceRuntimeProvider.DeviceRuntimeChanged"/>
    public event EventHandler? DeviceRuntimeChanged;

    /// <summary>Raises <see cref="DeviceRuntimeChanged"/> on the GLib loop thread.</summary>
    private void RaiseDeviceRuntimeChanged() => DeviceRuntimeChanged?.Invoke(this, EventArgs.Empty);

    /// <inheritdoc cref="IDeviceRuntimeProvider.SnapshotDeviceRuntime"/>
    public IReadOnlyList<DeviceRuntimeEntry> SnapshotDeviceRuntime()
    {
        // Union the keys of both maps: a device appears once any client has prepared or played it.
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in _activeMediaByDevice.Keys) names.Add(key);
        foreach (var key in _viewersByDevice.Keys) names.Add(key);

        var result = new List<DeviceRuntimeEntry>(names.Count);
        foreach (var n in names)
        {
            result.Add(new DeviceRuntimeEntry
            {
                Name = n,
                Active = _activeMediaByDevice.TryGetValue(n, out var a) && a > 0,
                Viewers = _viewersByDevice.TryGetValue(n, out var v) ? v : 0,
            });
        }
        return result;
    }

    /// <inheritdoc cref="IRtspClientKicker.KickAllClientsAsync"/>
    public Task KickAllClientsAsync()
    {
        // Marshal onto the GLib main-loop thread — same machinery the config-change
        // path uses. The TaskCompletionSource gives the caller something to await so the
        // /api/runtime/stop handler can return 202 only after the kick has dispatched.
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        GLib.IdleHandler handler = () =>
        {
            try
            {
                KickClientsLocked(reason: "runtime/stop");
                tcs.TrySetResult(true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "KickAllClientsAsync failed on GLib loop.");
                tcs.TrySetException(ex);
            }
            return false; // one-shot
        };
        GLib.Idle.Add(handler);
        return tcs.Task;
    }

    /// <summary>
    /// <see cref="ICaptureConfigReader.ConfigChanged"/> handler — the single orchestration
    /// point for "operator changed settings, drop everything and let the next consumer
    /// reopen with the new config". Runs on the writer's thread (ASP.NET request worker
    /// for <c>PUT /api/config</c>, seeder continuation for auto-seed) and stages the work
    /// across two contexts:
    /// <list type="number">
    ///   <item><description>GLib main-loop thread (via <c>GLib.Idle.Add</c>): kick every
    ///     tracked RTSP client (<c>gst_rtsp_client_close</c>), tear down the server
    ///     socket + mounted factory, rebuild a fresh server with the new launch string
    ///     mounted. gst-rtsp-server APIs are not thread-safe so this MUST stay on the
    ///     loop thread.</description></item>
    ///   <item><description>Threadpool (via <c>Task.Run</c>): force-close the producer
    ///     pipeline through <see cref="ICaptureLifecycle.ForceCloseAsync"/>. This cancels
    ///     any pending grace timer, disposes all branches (preview, RTSP no-op), drops
    ///     producer to NULL, and clears the consumer-count bookkeeping. CapturePipelineHost
    ///     I/O can run on any thread.</description></item>
    /// </list>
    ///
    /// <para>
    /// <b>No auto-reconnect, no diff-and-skip.</b> Always a full teardown regardless of
    /// which field actually changed. The simpler model matches the operator-facing
    /// contract: "save settings → everything restarts → next preview poll or RTSP
    /// connect reopens hardware with new selection." Trying to be clever (factory-swap
    /// only when encoder changes, producer-swap only when capture changes) added two
    /// race-prone subscriber paths for marginal CPU saving.
    /// </para>
    /// </summary>
    private void OnConfigChanged(object? sender, SourceConfig newCfg)
    {
        // Phase 10 D1 (ADR-0044 §4): decide full-rebuild vs per-device recycle. A change to a SERVER-level field
        // (bind/port/mountPoint, TLS, encoder element/preset, the pool's capture details, or passthrough-ness) needs
        // the full destroy+create (the producers + server socket must rebuild). A change confined to cfg.Devices —
        // add/remove/edit a device — recycles only the affected device mounts, leaving every other device's media
        // pipeline + source acquires + clients untouched (the gate-critical isolation).
        var applied = _appliedCfg;
        var fullRebuild = _server is null || applied is null || RequiresFullRebuild(applied, newCfg);

        if (fullRebuild)
        {
            // Producer recycle: threadpool. CancelAllAsync runs BEFORE ForceCloseAsync so active MJPEG streams drop
            // their handles first. Only on the FULL path — a per-device recycle must NOT ForceClose (it would tear
            // down every producer, breaking other devices' live pipelines).
            _ = Task.Run(async () =>
            {
                try
                {
                    await _previewConnections.CancelAllAsync().ConfigureAwait(false);
                    await _lifecycle.ForceCloseAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "capture-lifecycle recycle on ConfigChanged failed — producer pipeline may be wedged with stale config until next start.");
                }
            });
        }

        // Server + factory work: GLib loop. Capture into a field-rooted delegate so the GC keeps it alive until the
        // idle source fires (a long-blocked main-loop iteration could otherwise finalise it between Idle.Add and dispatch).
        // NOTE on rapid-fire ConfigChanged: GLib.Idle.Add roots the delegate INTERNALLY (the managed source holds a
        // GCHandle until the handler returns false), so overwriting this field never dangles a queued handler — both
        // run, each one-shot. The field is a belt-and-suspenders root + one-shot clear only. A second change arriving
        // before the first idle dispatches is rare (config save is a deliberate "apply now" gesture, ADR-0010); both
        // handlers then run and converge on the latest config.
        if (_pendingRecycleHandler is not null)
        {
            _logger.LogInformation("rtsp-server: ConfigChanged arrived while a prior recycle idle is still queued — both will run (GLib roots each); state converges on the latest config.");
        }
        _pendingRecycleHandler = () =>
        {
            try
            {
                if (_server is null)
                {
                    // First-mount path: boot config wasn't runnable so BindAndAttach was deferred. This event brings
                    // the server into existence (no DetachAndTearDown — nothing to destroy; avoids the boot destroy+create race).
                    if (IsConfigRunnable(newCfg) || newCfg.Devices.Count > 0)
                    {
                        BindAndAttach(newCfg);
                        _appliedCfg = newCfg;
                    }
                    else
                    {
                        _logger.LogInformation("rtsp-server still deferred · ConfigChanged delivered a config with no runnable substream and no devices.");
                    }
                }
                else if (fullRebuild)
                {
                    DetachAndTearDown();
                    BindAndAttach(newCfg);
                    _appliedCfg = newCfg;
                }
                else
                {
                    // Per-device recycle (ADR-0044 §4): diff cfg.Devices and touch only the changed mounts.
                    RecycleChangedDevices(applied!, newCfg);
                    _appliedCfg = newCfg;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "rtsp-server recycle on ConfigChanged failed — server left in last-good state if any.");
            }
            finally
            {
                _pendingRecycleHandler = null; // one-shot
            }
            return false;
        };
        GLib.Idle.Add(_pendingRecycleHandler);
    }

    /// <summary>
    /// Decide whether a config change forces a FULL server rebuild (ADR-0044 §4) rather than a per-device mount
    /// recycle. True iff a server- or producer-level field changed: RTSP bind/port/mount-point, TLS posture, the
    /// encoder element/preset (the device factories embed it), the source POOL's capture details (a producer must
    /// rebuild), or the passthrough first-source. A change confined to <see cref="SourceConfig.Devices"/> returns
    /// false → per-device recycle.
    /// </summary>
    private static bool RequiresFullRebuild(SourceConfig oldCfg, SourceConfig newCfg)
    {
        // RTSP listener + TLS: any change rebuilds the server socket / auth (boot-only, ADR-0037).
        if (!Equals(oldCfg.Rtsp, newCfg.Rtsp) || !Equals(oldCfg.Tls, newCfg.Tls))
        {
            return true;
        }
        // Encoder element map is baked into every device factory launch (codec → element, ADR-0057 (f)).
        if (!Equals(oldCfg.Encoder, newCfg.Encoder))
        {
            return true;
        }
        // The source POOLS' capture details drive the producers (ADR-0057 (a): split video/audio pools;
        // test sources are ordinary pool kinds — the former global test-mode comparison died with it).
        // Any add/remove/edit of a pool source rebuilds them (a per-source producer recycle is
        // W10.4-beyond; for now any pool change is a full rebuild). Records compare structurally, and
        // IReadOnlyList equality is reference-based, so compare element-wise.
        if (oldCfg.VideoSources.Count != newCfg.VideoSources.Count
            || oldCfg.AudioSources.Count != newCfg.AudioSources.Count)
        {
            return true;
        }
        for (var i = 0; i < oldCfg.VideoSources.Count; i++)
        {
            if (!Equals(oldCfg.VideoSources[i], newCfg.VideoSources[i]))
            {
                return true;
            }
        }
        for (var i = 0; i < oldCfg.AudioSources.Count; i++)
        {
            if (!Equals(oldCfg.AudioSources[i], newCfg.AudioSources[i]))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Per-device recycle (ADR-0044 §4): diff <paramref name="oldCfg"/>.Devices vs <paramref name="newCfg"/>.Devices
    /// by mount path + content. Added → mount; removed → unmount + kick that mount's clients; changed → unmount +
    /// remount. Every UNCHANGED device's factory, media, source acquires, and clients are left completely untouched
    /// (the gate-critical isolation). Runs on the GLib loop thread inside the single recycle idle handler.
    /// </summary>
    private void RecycleChangedDevices(SourceConfig oldCfg, SourceConfig newCfg)
    {
        var oldByPath = new Dictionary<string, VirtualDevice>(StringComparer.Ordinal);
        foreach (var d in oldCfg.Devices) oldByPath[RtspMountTable.MountPathFor(d)] = d;
        var newByPath = new Dictionary<string, VirtualDevice>(StringComparer.Ordinal);
        foreach (var d in newCfg.Devices) newByPath[RtspMountTable.MountPathFor(d)] = d;

        // Removed devices: unmount + kick only that mount's clients.
        foreach (var (path, _) in oldByPath)
        {
            if (!newByPath.ContainsKey(path))
            {
                UnmountDevice(path, reason: "device-removed");
            }
        }

        // Added or changed devices.
        foreach (var (path, newDevice) in newByPath)
        {
            if (!oldByPath.TryGetValue(path, out var oldDevice))
            {
                _logger.LogInformation("device recycle · ADDED · {Path}", path);
                MountDeviceFactory(newCfg, newDevice);
            }
            else if (!DevicesEqual(oldDevice, newDevice))
            {
                _logger.LogInformation("device recycle · CHANGED · {Path} — unmount + remount (its clients kicked; other devices untouched)", path);
                UnmountDevice(path, reason: "device-changed");
                MountDeviceFactory(newCfg, newDevice);
            }
            // else unchanged → leave its mount + media + acquires + clients alone.
        }
    }

    /// <summary>
    /// STRUCTURAL device equality for per-device recycle diffing (ADR-0044 §4). <see cref="VirtualDevice"/> is a
    /// record, but its <see cref="VirtualDevice.VideoSourceIds"/> + <see cref="VirtualDevice.AudioSourceIds"/> are
    /// <c>IReadOnlyList</c>s — record equality compares those by REFERENCE, so two deserialized configs would compare
    /// every device unequal (and recycle ALL mounts on any edit). This compares the lists element-wise so an UNCHANGED
    /// device is recognised as unchanged and its mount + clients are left untouched (the gate-critical isolation).
    ///
    /// <para>
    /// <b>INVARIANT — the scalar-record sub-blocks MUST stay collection-free.</b> The
    /// <c>!Equals(a.X, b.X)</c> shortcuts below delegate to record <c>Equals</c> for <c>Video</c>/<c>Audio</c>/
    /// <c>Output</c>/<c>Processing</c> (incl. the nested <see cref="ConfidentialityConfig"/>/<see cref="AudioPrivacyConfig"/>/
    /// <see cref="InstrumentationConfig"/>), which is only structural while every field is a scalar/enum/nested
    /// scalar-record (verified 2026-06-12). If any of those records ever grows an <c>IReadOnlyList</c>/array/dictionary,
    /// record <c>Equals</c> reverts to REFERENCE comparison for that field and this diff silently reports every device
    /// CHANGED on each config save — recycling all mounts and kicking all clients. Add such a field here element-wise
    /// (as the source-id lists already are), or this isolation breaks with no compile error.
    /// </para>
    /// </summary>
    private static bool DevicesEqual(VirtualDevice a, VirtualDevice b)
    {
        // DeviceVideoSettings / DeviceAudioSettings / DeviceOutput / the processing configs are records with
        // only scalar fields → record Equals is structural for them (see the INVARIANT in the method doc — adding
        // a collection field to any of them silently breaks this). Layout is computed (ADR-0057 (e)) so it is
        // implicitly covered by the VideoSourceIds comparison.
        if (a.Name != b.Name || !Equals(a.Video, b.Video) || !Equals(a.Audio, b.Audio)
            || !Equals(a.Output, b.Output) || !Equals(a.Processing, b.Processing))
        {
            return false;
        }
        if (a.VideoSourceIds.Count != b.VideoSourceIds.Count || a.AudioSourceIds.Count != b.AudioSourceIds.Count)
        {
            return false;
        }
        for (var i = 0; i < a.VideoSourceIds.Count; i++)
        {
            if (!string.Equals(a.VideoSourceIds[i], b.VideoSourceIds[i], StringComparison.Ordinal))
            {
                return false;
            }
        }
        for (var i = 0; i < a.AudioSourceIds.Count; i++)
        {
            if (!string.Equals(a.AudioSourceIds[i], b.AudioSourceIds[i], StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Unmount one device factory at <paramref name="mountPath"/> (ADR-0044 §4): remove from mount-points (stops new
    /// connections), kick only that mount's tracked clients, and release its media bindings' source handles (→ 15 s
    /// grace per source). Other mounts are untouched.
    /// </summary>
    private void UnmountDevice(string mountPath, string reason)
    {
        var entry = _mountTable.Remove(mountPath);
        if (entry is null)
        {
            return;
        }
        // Snapshot the bindings (.ToArray): entry.Bindings is a live view of the entry's ConcurrentDictionary;
        // a media-configure could still fire between _mountTable.Remove above and remove_factory below. Matches
        // the defensive snapshot pattern inside DeviceMediaBinding.QuiesceProcessing.
        var bindings = entry.Bindings.ToArray();

        // EOS the device's composition appsrcs FIRST so a CONNECTED client gets a clean end-of-stream and
        // disconnects (then either stops or reconnects to the remounted device — ADR-0044 §4 "clients kicked").
        // A config recycle is NOT a hardware fault, so no RawFanout.SignalFault cascade fires; and we deliberately
        // do NOT call gst_rtsp_client_close (on a live server a tracked client pointer can be mid-teardown →
        // use-after-free crash, host-smoke 2026-06-09). Without this explicit EOS the client is orphaned on the
        // torn-down media — pipeline runs, no a/v (host-smoke 2026-06-13). EOS also idles the processing-bridge
        // pumps the clean (terminal) way, unlike a forced NULL.
        foreach (var binding in bindings)
        {
            binding.SignalEndOfStream();
        }
        // Remove from mount-points so no NEW connection builds media for this path (the remount re-adds it).
        // The existing prepared media of connected clients survives until they disconnect (shared media).
        GstRtspServerInterop.RtspMountPointsRemoveFactory(_mounts!.Raw, mountPath);
        _logger.LogInformation("device unmounted · {Path} · reason={Reason}", mountPath, reason);

        // Defer the quiesce + binding release by one short window. EOS propagation is async (cell → compositor →
        // blur/voice/burst bridge → encoder → payloader → client) and we must NOT block the GLib loop waiting for
        // it. Quiescing/NULLing immediately would flush the in-flight EOS before it reaches the client (the bridge
        // flush-start drops it) — the very freeze we are fixing — and reopen the teardown race. After the window:
        // QuiesceProcessing stops any pump still running (crash-safety net, W10.9 I3 / 2026-06-13 — by now EOS has
        // idled them, so it is belt-and-suspenders) and ReleaseAllDeviceBindings releases the source handles (→ 15 s
        // grace). If the client already left on the EOS, gst-rtsp-server unprepared the media and the binding's own
        // unprepared hook released it (CAS) → this deferred release is a no-op. Runs on the GLib loop thread; the
        // handler is GC-rooted by GLib until it returns false (one-shot). 500 ms ≫ EOS latency through the chain.
        const uint eosDrainBeforeTeardownMs = 500;
        GLib.Timeout.Add(eosDrainBeforeTeardownMs, () =>
        {
            foreach (var binding in bindings)
            {
                binding.QuiesceProcessing();
            }
            ReleaseAllDeviceBindings(new[] { entry });
            return false; // one-shot
        });
    }

    /// <summary>
    /// Mount ONE virtual device's composition factory at <c>/devices/&lt;name&gt;</c> (Phase 10 D1, ADR-0044 §2-3).
    /// The factory launch is the full composition pipeline (<see cref="DeviceLaunchBuilder.Build"/>): compositor +
    /// per-cell appsrc-from-fanout + deinterleave/interleave + per-device encode + <c>pay0..payN</c>. gst-rtsp-server
    /// builds it ONCE (<c>shared=true</c>) and the per-device <c>media-configure</c> hook (<see cref="OnDeviceMediaConfigure"/>)
    /// wires the appsrcs to the W10.2 fan-outs + acquires the device's source refcounts.
    ///
    /// <para>Soft-fail (ADR-0010 — no save-time validation): a non-runnable device is NOT mounted (RTSP 404,
    /// <c>device_not_runnable</c>); a duplicate mount path is skipped (<c>device_mount_conflict</c>). An encoder
    /// element the operator mis-typed surfaces as <c>encoder_unavailable</c> from the launch builder → log + skip.
    /// Returns <c>true</c> iff the factory was added to mount-points.</para>
    /// </summary>
    private bool MountDeviceFactory(SourceConfig cfg, VirtualDevice device)
    {
        var mountPath = RtspMountTable.MountPathFor(device);

        // Duplicate-name guard: two devices resolving to the same /devices/<name> would collide on add_factory
        // (the second silently shadowing the first). Skip + log device_mount_conflict (charter §Fail fast).
        if (_mountTable.Contains(mountPath) || string.Equals(mountPath, _passthroughMountPath, StringComparison.Ordinal))
        {
            _logger.Log(LogLevel.Warning, ServerStartFailedEvent,
                exception: null, state: "device_mount_conflict",
                formatter: (s, _) => $"rtsp-server device NOT mounted · {s} · mountPath='{mountPath}' already in use (duplicate device name '{device.Name}'). Rename the device.");
            return false;
        }

        // Runnability gate (ADR-0044 §5): all cells + mics resolve in the pool AND are runnable; distinct quadrants;
        // 1..4 cells. Non-runnable → not mounted (device_not_runnable). Unresolved id → view_source_unresolved is
        // surfaced via the same missing-fields list (the API layer maps it; here we log + skip, no reconnect loop).
        var runnability = cfg.CheckDeviceRunnability(device);
        if (!runnability.IsRunnable)
        {
            _logger.Log(LogLevel.Warning, ServerStartFailedEvent,
                exception: null, state: "device_not_runnable",
                formatter: (s, _) => $"rtsp-server device NOT mounted · {s} · device='{device.Name}' missing=[{string.Join(",", runnability.MissingFields)}]. RTSP 404 at {mountPath} until the pool/device is fixed.");
            return false;
        }

        string launchString;
        try
        {
            // The whole composition (compositor + appsrc-from-fanout + encode + pay) IS the factory launch
            // (charter §Streaming correctness). gst-rtsp-server runs gst_parse_launch on it per shared media.
            launchString = DeviceLaunchBuilder.Build(cfg, device);
        }
        catch (EncoderUnavailableException ex)
        {
            _logger.Log(LogLevel.Warning, ServerStartFailedEvent, exception: ex, state: ex.ElementName,
                formatter: (name, _) => $"rtsp-server device '{device.Name}' NOT mounted · encoder unavailable · element='{name}'. Fix encoder config + restart.");
            return false;
        }
        catch (EncoderParamInvalidException ex)
        {
            _logger.Log(LogLevel.Warning, ServerStartFailedEvent, exception: ex, state: (ex.Parameter, ex.Value),
                formatter: (s, _) => $"rtsp-server device '{device.Name}' NOT mounted · encoder param invalid · {s.Parameter}='{s.Value}'.");
            return false;
        }

        _logger.Log(LogLevel.Information, LaunchStringEvent, exception: null, state: (device.Name, launchString),
            formatter: (s, _) => $"rtsp-factory-launch · device={s.Name} · launchString={s.launchString}");

        // Build the factory. The per-device media-configure delegate closes over (cfg, device) and is GC-rooted in
        // the MountEntry (charter §GC-root delegates per mount) so the GC cannot finalise it while the native
        // factory still holds its function pointer (the ADR-0028 bug class). Created BEFORE add_factory so the
        // signal connection survives the transfer-full into mount-points.
        var factory = RtspMediaFactorySafeHandle.Create();
        factory.SetLaunch(launchString);
        factory.SetShared(true); // ADR-0011: one composition pipeline per mount shared across all device clients.
        // Live appsrc-fed media must NOT be suspended between DESCRIBE and PLAY — the default reset/pause tears the
        // appsrc streaming loop down ("Internal data stream error" on every cell/mic appsrc). ADR-0044 / D1 host-smoke.
        factory.SetSuspendMode(GstRtspServerInterop.GstRtspSuspendMode.None);
        ApplyFactoryTransportAndPermissions(cfg, factory);

        var factoryPtr = factory.Raw;
        GstRtspServerInterop.MediaConfigureHandler mediaConfigure =
            (fPtr, mPtr, _) => OnDeviceMediaConfigure(fPtr, mPtr, cfg, device);
        var entry = new MountEntry(mountPath, device, factoryPtr, mediaConfigure);

        var mediaConfigurePtr = Marshal.GetFunctionPointerForDelegate(mediaConfigure);
        var handlerId = GstRtspServerInterop.GSignalConnectData(
            factoryPtr, "media-configure", mediaConfigurePtr, data: IntPtr.Zero, destroyData: IntPtr.Zero, flags: 0);
        if (handlerId == 0)
        {
            _logger.LogWarning("device '{Device}': g_signal_connect_data 'media-configure' returned 0 — composition appsrcs will not be wired (mount will not stream).", device.Name);
        }

        // Transfer-full into mount-points (ADR-0044 §1). After this the SafeHandle is neutered; the MountEntry
        // keeps the raw pointer ONLY for callback→entry matching, never as an owning ref.
        factory.ReleaseToMountPoints(_mounts!, mountPath);
        factory.Dispose(); // wrapper holds no other state; the native ref now lives in mount-points.
        _mountTable.Add(entry);

        _logger.LogInformation("rtsp-server device mounted · {MountPath} · device='{Device}' layout={Layout} videoSources={VideoSources} audioSources={AudioSources}",
            mountPath, device.Name,
            // Layout is computed from the video source count (ADR-0057 (e)) — never stored. An audio-only
            // device (0 video, valid iff ≥1 audio — ADR-0058) derives NO video geometry, so log "none"
            // rather than calling ComputedLayout out of contract (it would report a misleading "2x2").
            device.VideoSourceIds.Count < 1
                ? "none"
                : VirtualDeviceLayout.ComputedLayout(device.VideoSourceIds.Count).ToString(),
            device.VideoSourceIds.Count, device.AudioSourceIds.Count);
        return true;
    }

    /// <summary>
    /// Mount the standalone IP-camera PASSTHROUGH factory (ADR-0038/0039) at <c>cfg.Rtsp.MountPoint</c> when the
    /// pool's first video source is an IP camera in passthrough mode. This is OUT of Phase 10 device scope — it
    /// bypasses producers/composition entirely (self-contained <c>rtspsrc→depay→parse→rtppay</c> bin), so it gets
    /// its OWN mount path and never registers a <see cref="DeviceMediaBinding"/>. Preserved verbatim from Phase 8.
    /// Returns <c>true</c> iff a passthrough factory was mounted.
    /// </summary>
    private bool TryMountPassthrough(SourceConfig cfg)
    {
        // Preserved Phase 8 first-video semantics over the split pool (ADR-0057 (a)): the pool's FIRST
        // video source decides the standalone passthrough mount.
        var video = cfg.VideoSources.Count > 0 ? cfg.VideoSources[0] : null;
        if (video?.Kind != VideoSourceKind.IpCamera || video.IpCamera?.Mode != IpCameraMode.Passthrough)
        {
            return false;
        }

        // DESCRIBE-probe the camera → codec-specific re-payload launch (ADR-0039). Synchronous + 10 s bounded;
        // on the recycle path this runs on the GLib loop thread (known Phase 8 limitation — bounded/transient).
        IpCameraCodecs codecs;
        try
        {
            codecs = IpCameraCodecProbe.Probe(video.IpCamera!, TimeSpan.FromSeconds(10), _logger);
        }
        catch (IpCameraConnectException ex)
        {
            _logger.Log(LogLevel.Warning, ServerStartFailedEvent, exception: ex, state: "ip_camera_connect_failed",
                formatter: (s, _) => $"rtsp-server passthrough NOT mounted · {s} · IP camera unreachable / DESCRIBE failed. RTSP 404 until addressing is fixed.");
            return false;
        }

        string launchString;
        try
        {
            launchString = IpCameraPassthroughLaunchBuilder.Build(video.IpCamera!, codecs);
        }
        catch (IpCameraCodecUnsupportedException ex)
        {
            _logger.Log(LogLevel.Warning, ServerStartFailedEvent, exception: ex, state: "ip_camera_codec_unsupported",
                formatter: (s, _) => $"rtsp-server passthrough NOT mounted · {s} · IP camera {ex.Media} codec '{ex.EncodingName}' out of passthrough policy.");
            return false;
        }

        // SECURITY: redact inline camera credentials before logging (IpCameraConfig redaction invariant).
        static string RedactLaunchCredentials(string launch)
        {
            launch = System.Text.RegularExpressions.Regex.Replace(launch, "user-pw=\"[^\"]*\"", "user-pw=\"***\"");
            launch = System.Text.RegularExpressions.Regex.Replace(launch, "user-id=\"[^\"]*\"", "user-id=\"***\"");
            return System.Text.RegularExpressions.Regex.Replace(launch, "(location=\"rtsps?://)[^\"@/]+@", "$1***@");
        }
        _logger.Log(LogLevel.Information, LaunchStringEvent, exception: null, state: RedactLaunchCredentials(launchString),
            formatter: (s, _) => $"rtsp-factory-launch · passthrough · launchString={s}");

        var factory = RtspMediaFactorySafeHandle.Create();
        factory.SetLaunch(launchString);
        factory.SetShared(true);
        ApplyFactoryTransportAndPermissions(cfg, factory);

        // Passthrough media-configure installs ONLY a bus watch (no composition wiring / no acquire — passthrough
        // never touches producers). Rooted on the host (single standalone mount, not a per-device entry).
        _passthroughMediaConfigureDelegate = OnPassthroughMediaConfigure;
        var mcPtr = Marshal.GetFunctionPointerForDelegate(_passthroughMediaConfigureDelegate);
        var mcId = GstRtspServerInterop.GSignalConnectData(
            factory.Raw, "media-configure", mcPtr, data: IntPtr.Zero, destroyData: IntPtr.Zero, flags: 0);
        if (mcId == 0)
        {
            _logger.LogWarning("passthrough: g_signal_connect_data 'media-configure' returned 0 — media bus errors will not surface.");
        }

        factory.ReleaseToMountPoints(_mounts!, cfg.Rtsp.MountPoint);
        factory.Dispose();
        _passthroughMountPath = cfg.Rtsp.MountPoint;
        _logger.LogInformation("rtsp-server passthrough mounted · {MountPath} (ADR-0039, out of Phase 10 device scope)", cfg.Rtsp.MountPoint);
        return true;
    }

    /// <summary>
    /// Apply the TCP-only transport (ADR-0019) + the per-server auth-role factory permissions (ADR-0037 / ADR-0071)
    /// shared by every mounted factory (device + passthrough). TCP-only keeps RTP/RTCP interleaved over the RTSP
    /// connection; when a cert is configured, TLS is OR'd in. Permission checks turn on as soon as ANY auth object
    /// is set on the server, so the role that the active credential path carries (BasicAuthRole when basic, else the
    /// anonymous role for anonymous-over-TLS) is granted access+construct. No auth → no perms (plaintext anonymous,
    /// byte-identical to pre-Phase-7).
    /// </summary>
    private static void ApplyFactoryTransportAndPermissions(SourceConfig cfg, RtspMediaFactorySafeHandle factory)
    {
        var transports = GstRtspServerInterop.GstRtspLowerTrans.Tcp;
        if (cfg.Tls is not null) transports |= GstRtspServerInterop.GstRtspLowerTrans.Tls;
        factory.SetProtocols(transports);

        var basicAuth = cfg.Rtsp.Credentials.Mode == CredentialsMode.Basic;
        // No auth object on the server (no TLS, no basic) means no permission checks — granting a role would be a
        // deviation from the plaintext-anonymous path. Skip so it stays byte-identical to pre-Phase-7. ADR-0037/0071.
        if (cfg.Tls is null && !basicAuth) return;

        // Grant the role the active credential carries: BasicAuthRole (basic token, ADR-0071) else the anonymous
        // role (anonymous-over-TLS default token, ADR-0037). Without an explicit grant a factory denies everyone.
        var role = basicAuth ? GstRtspServerInterop.BasicAuthRole : GstRtspServerInterop.AnonymousRole;
        var perms = GstRtspServerInterop.RtspPermissionsNew();
        if (perms == IntPtr.Zero)
        {
            throw new InvalidOperationException("rtsp_server_start_failed: gst_rtsp_permissions_new returned NULL.");
        }
        try
        {
            GstRtspServerInterop.RtspPermissionsAddPermissionForRole(
                perms, role, GstRtspServerInterop.PermMediaFactoryAccess, GstRtspServerInterop.GTrue);
            GstRtspServerInterop.RtspPermissionsAddPermissionForRole(
                perms, role, GstRtspServerInterop.PermMediaFactoryConstruct, GstRtspServerInterop.GTrue);
            GstRtspServerInterop.RtspMediaFactorySetPermissions(factory.Raw, perms);
        }
        finally
        {
            GstRtspServerInterop.MiniObjectUnref(perms);
        }
    }

    /// <summary>
    /// Hook the server's <c>client-connected</c> signal ONCE per server (ADR-0044 §2 — the server is shared across
    /// all device mounts). The delegate is GC-rooted in <see cref="_clientConnectedDelegate"/> for the server's
    /// lifetime; the connection dies with the server unref in <see cref="DetachAndTearDown"/>/<see cref="StopAsync"/>.
    /// </summary>
    private void HookClientConnected()
    {
        _clientConnectedDelegate = OnClientConnected;
        var clientConnectedPtr = Marshal.GetFunctionPointerForDelegate(_clientConnectedDelegate);
        var handlerId = GstRtspServerInterop.GSignalConnectData(
            _server!.Raw, "client-connected", clientConnectedPtr, data: IntPtr.Zero, destroyData: IntPtr.Zero, flags: 0);
        if (handlerId == 0)
        {
            throw new InvalidOperationException("g_signal_connect_data for 'client-connected' returned 0 — signal not connected.");
        }
    }

    /// <summary>
    /// <c>client-connected</c> signal handler. Allocates a session id, opens a per-session log, and hooks
    /// <c>closed</c> on the client for the disconnect notification.
    ///
    /// <para>
    /// <b>Phase 10 D1: NO per-client acquire (ADR-0044 §5).</b> The B1 interim acquired the producer here (per
    /// client, on the GLib thread). In the device model the source refcounts are acquired in the per-device
    /// <c>media-configure</c> (<see cref="OnDeviceMediaConfigure"/>) — ONCE per shared media, regardless of how
    /// many clients connect — and released on <c>unprepared</c>. So this handler is now purely session tracking:
    /// it resolves <see cref="ClientSession.AcquireTcs"/> with a <see cref="NoopLifecycleHandle"/> so the uniform
    /// kick/close path can await <c>DisposeAsync</c> without special-casing. (A device with no clients holds no
    /// hardware because gst-rtsp-server unprepares its shared media when the last client leaves → media-unprepared
    /// → source release → 15 s grace.)
    /// </para>
    /// </summary>
    private void OnClientConnected(IntPtr serverPtr, IntPtr clientPtr, IntPtr userData)
    {
        try
        {
            var sessionId = "rtsp-" + Guid.NewGuid().ToString("N")[..8];
            // Per-session log file (W1b4/V1). Non-fatal if it fails — main JSON-Lines log still records connect/close.
            IRtspSessionLog? sessionLog = null;
            try
            {
                sessionLog = _sessionLogFactory.Create(sessionId);
            }
            catch (Exception logEx)
            {
                _logger.LogWarning(logEx, "rtsp-session log file creation failed · sessionId={SessionId} — proceeding without per-session log.", sessionId);
            }
            var session = new ClientSession(sessionId, clientPtr) { SessionLog = sessionLog };
            _clients[clientPtr] = session;

            // Hook `closed` immediately so we can't miss a fast disconnect. The handler delegate is stored on the
            // session so the GC keeps it alive for the connection's lifetime.
            session.ClosedDelegate = OnClientClosed;
            var closedPtr = Marshal.GetFunctionPointerForDelegate(session.ClosedDelegate);
            var handlerId = GstRtspServerInterop.GSignalConnectData(
                clientPtr, "closed", closedPtr, data: IntPtr.Zero, destroyData: IntPtr.Zero, flags: 0);
            if (handlerId == 0)
            {
                _logger.LogWarning("rtsp-client-connected: g_signal_connect_data 'closed' returned 0 — release on disconnect won't fire (sessionId={SessionId})", sessionId);
            }

            // ADR-0065: hook `play-request` (best-effort) so we can resolve which device this client is
            // viewing and increment its viewer count. Crash-safe: any failure leaves viewers at 0 (correct
            // for the "best-effort native" guarantee in the spec).
            session.PlayRequestDelegate = OnClientPlayRequest;
            var playPtr = Marshal.GetFunctionPointerForDelegate(session.PlayRequestDelegate);
            var playHandlerId = GstRtspServerInterop.GSignalConnectData(
                clientPtr, "play-request", playPtr, data: IntPtr.Zero, destroyData: IntPtr.Zero, flags: 0);
            if (playHandlerId == 0)
            {
                // Non-fatal: viewer count stays at 0 for this client; overall active tracking is unaffected.
                _logger.LogDebug("rtsp-client-connected: g_signal_connect_data 'play-request' returned 0 — per-device viewer count for sessionId={SessionId} will not increment", sessionId);
            }

            _logger.Log(LogLevel.Information, ClientConnectedEvent,
                exception: null, state: sessionId, formatter: (id, _) => $"rtsp-client-connected · session={id}");

            // No per-client refcount in the device model — the source handles are held by the per-device media
            // binding (acquired in media-configure). Resolve with a no-op so kick/close await uniformly.
            session.AcquireTcs.TrySetResult(NoopLifecycleHandle.Instance);
            RaiseViewerCountChanged();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OnClientConnected callback threw — swallowing to keep GLib loop alive");
        }
    }

    /// <summary>
    /// <c>play-request</c> signal handler (ADR-0065, best-effort native viewer count). Fires when a client
    /// sends a PLAY request; resolves the device via the GstRTSPContext <c>media</c> pointer read directly
    /// out of the struct (rtsp-context.h — gst-rtsp-server exposes no managed accessor on the signal arg).
    /// Increments the per-device viewer count AT MOST ONCE per client (play-request can fire multiple times
    /// for the same client; <see cref="ClientSession.DeviceName"/> tracks the latch). Crash-safe: any
    /// null/offset/resolve failure leaves viewers at 0 (never throws into the GLib loop).
    /// </summary>
    private void OnClientPlayRequest(IntPtr clientPtr, IntPtr contextPtr, IntPtr userData)
    {
        try
        {
            if (contextPtr == IntPtr.Zero) return;
            // GstRTSPContext field order (rtsp-context.h, stable ABI). NOTE the field at slot 5 is the
            // GstRTSPMethod ENUM (4 bytes), not a pointer — on x64 (the only target, ADR-0013) its 4 bytes
            // + 4 padding consume exactly one pointer slot, so every field after it stays slot-aligned:
            //   0 server · 1 conn · 2 client · 3 request · 4 uri · 5 method(enum+pad) · 6 auth · 7 token ·
            //   8 session · 9 sessmedia · 10 factory · 11 media · 12 stream · 13 response · 14 trans
            // Read the `media` pointer at slot 11. (The prior value 8 read `session` → FindByMedia never
            // matched and per-device viewers stuck at 0 even while a client was playing; host-smoke 2026-06-20.)
            var mediaPtr = Marshal.ReadIntPtr(contextPtr, 11 * IntPtr.Size);
            var name = mediaPtr == IntPtr.Zero
                ? null
                : _mountTable.FindByMedia(mediaPtr)?.TryGetBinding(mediaPtr)?.Device.Name;
            if (name is null) return; // Offset/version mismatch or unresolved → leave viewers at 0 (safe).
            if (!_clients.TryGetValue(clientPtr, out var session)) return;
            // Count each client at most once per device: play-request can fire on PAUSE→PLAY transitions too.
            if (session.DeviceName is not null) return;
            session.DeviceName = name;
            _viewersByDevice.AddOrUpdate(name, 1, (_, c) => c + 1);
            RaiseDeviceRuntimeChanged();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OnClientPlayRequest failed — viewer count for this client skipped (best-effort)");
        }
    }

    /// <summary>
    /// Per-device <c>media-configure</c> handler (Phase 10 D1, the heart — ADR-0044 §3-5). Fires when
    /// gst-rtsp-server constructs the shared composition media for this device's factory. Three steps, all on the
    /// gst-rtsp-server media-construction thread:
    /// <list type="number">
    ///   <item><description>install a bus watch on the media's pipeline (composition errors surface in the JSON log);</description></item>
    ///   <item><description>build a <see cref="DeviceMediaBinding"/> + <see cref="DeviceMediaBinding.WireAndAcquire"/>
    ///     — register each cell/mic appsrc with its source's <see cref="RawFanout"/> and acquire one <c>"compose"</c>
    ///     handle per distinct source (opens the producers, ADR-0042);</description></item>
    ///   <item><description>hook the media's <c>unprepared</c> signal so the handles are released + appsrcs
    ///     unregistered when gst-rtsp-server tears the media down (last client gone → 15 s grace per source),
    ///     and its <c>prepared</c> signal so the device-levels tap attaches once the media's bus is final
    ///     (W10.9 I3, <see cref="OnDeviceMediaPrepared"/>).</description></item>
    /// </list>
    /// </summary>
    private void OnDeviceMediaConfigure(IntPtr factoryPtr, IntPtr mediaPtr, SourceConfig cfg, VirtualDevice device)
    {
        try
        {
            _logger.Log(LogLevel.Information, new EventId(5833, "Rtsp-media-configure"),
                exception: null, state: (device.Name, mediaPtr.ToInt64()),
                formatter: (s, _) => $"rtsp-media-configure · device={s.Name} mediaPtr=0x{s.Item2:X}");

            if (mediaPtr == IntPtr.Zero) return;
            var entry = _mountTable.FindByFactory(factoryPtr);
            if (entry is null)
            {
                _logger.LogWarning("media-configure for device '{Device}' but no mount entry matched factory 0x{Ptr:X} — wiring skipped.", device.Name, factoryPtr.ToInt64());
                return;
            }

            // gst_rtsp_media_get_element is transfer-full. Wrap it as a managed Gst.Pipeline WITHOUT owning the ref
            // (owned:false) and unref the native ref ourselves after wiring — the wiring only needs GetByName, and
            // the elements live on inside the media for its lifetime.
            var elementPtr = GstRtspServerInterop.RtspMediaGetElement(mediaPtr);
            if (elementPtr == IntPtr.Zero)
            {
                _logger.LogWarning("media-configure: gst_rtsp_media_get_element returned NULL for device '{Device}'; cannot wire composition.", device.Name);
                return;
            }
            try
            {
                InstallMediaBusWatch(elementPtr, entry.BusWatchDelegates);

                // owned:false — the media owns the element; we hold our own transfer-full ref (unref'd in finally).
                // gst-rtsp-server wraps the launch string in a Gst.Bin (NOT a Gst.Pipeline), so wire against Bin —
                // GetByName is a GstBin method and is all the wiring needs.
                var bin = (Gst.Bin)GLib.Object.GetObject(elementPtr, false);

                // Register the binding with the entry + hook unprepared BEFORE the throwable wiring, so that if
                // WireAndAcquire fails partway (e.g. 2 of 3 sources acquired, 3rd throws) the binding is still
                // table-reachable: media-unprepared / DetachAndTearDown will find it and release any partial
                // acquires. WireAndAcquire's own catch ALSO releases synchronously; the CAS in ReleaseAsync
                // makes the two paths idempotent (no double-release).
                var binding = new DeviceMediaBinding(cfg, device, _pipelineHost, _lifecycle, _deviceLevels, _logger);
                entry.AddBinding(mediaPtr, binding);

                // Hook unprepared so the binding releases on media teardown (charter §media-unprepared release).
                GstRtspServerInterop.MediaUnpreparedHandler unprepared = (mPtr, _) => OnDeviceMediaUnprepared(mPtr);
                entry.UnpreparedDelegates.Add(unprepared); // GC root until the entry is dropped.
                var upPtr = Marshal.GetFunctionPointerForDelegate(unprepared);
                var upId = GstRtspServerInterop.GSignalConnectData(
                    mediaPtr, "unprepared", upPtr, data: IntPtr.Zero, destroyData: IntPtr.Zero, flags: 0);
                if (upId == 0)
                {
                    _logger.LogWarning("device '{Device}': g_signal_connect_data 'unprepared' returned 0 — source handles will not auto-release on last-client-disconnect (held until recycle/teardown).", device.Name);
                }

                // Hook prepared so the binding's level tap attaches AFTER gst-rtsp-server parents the bin into
                // its media pipeline (W10.9 I3, ADR-0057 (d)): gst_bin_add at prepare REPLACES the bin's bus, so
                // a tap subscribed here at configure-time would sit on an orphaned bus and never see a level
                // message. Same delegate shape as `unprepared` (media* + user_data), rooted in the same entry.
                GstRtspServerInterop.MediaUnpreparedHandler prepared = (mPtr, _) => OnDeviceMediaPrepared(mPtr);
                entry.UnpreparedDelegates.Add(prepared); // GC root until the entry is dropped (shared root list — same lifetime).
                var prepPtr = Marshal.GetFunctionPointerForDelegate(prepared);
                var prepId = GstRtspServerInterop.GSignalConnectData(
                    mediaPtr, "prepared", prepPtr, data: IntPtr.Zero, destroyData: IntPtr.Zero, flags: 0);
                if (prepId == 0)
                {
                    _logger.LogWarning("device '{Device}': g_signal_connect_data 'prepared' returned 0 — device levels will stay idle during RTSP playback (preview still publishes).", device.Name);
                }

                // Hook target-state so the processing-bridge pumps quiesce BEFORE the media pipeline's NULL
                // transition (W10.9 I3 deadlock fix): a push blocked inside a block=true bridge appsrc pins
                // its streaming thread's stream locks, the NULL transition (sinks first) waits on that
                // thread forever, and the wedged unprepare freezes the mount for every later client.
                // target-state fires before gst_rtsp_media touches the pipeline state — the only pre-NULL
                // seam gst-rtsp-server offers ('unprepared' is post-NULL, i.e. post-deadlock).
                GstRtspServerInterop.MediaTargetStateHandler targetState =
                    (mPtr, state, _) => OnDeviceMediaTargetState(mPtr, state);
                entry.TargetStateDelegates.Add(targetState); // GC root until the entry is dropped.
                var tsPtr = Marshal.GetFunctionPointerForDelegate(targetState);
                var tsId = GstRtspServerInterop.GSignalConnectData(
                    mediaPtr, "target-state", tsPtr, data: IntPtr.Zero, destroyData: IntPtr.Zero, flags: 0);
                if (tsId == 0)
                {
                    _logger.LogWarning("device '{Device}': g_signal_connect_data 'target-state' returned 0 — media teardown may deadlock if a bridge push is in flight (W10.9 I3).", device.Name);
                }

                // The heart: register appsrcs to fan-outs + acquire the device's source refcounts (synchronous,
                // bounded — see WireAndAcquire's perf note; this thread is NOT the GLib loop thread). Throws are
                // caught below; the binding (registered above) guarantees partial acquires are still released.
                binding.WireAndAcquire(bin, CancellationToken.None);
            }
            finally
            {
                GstRtspServerInterop.GObjectUnref(elementPtr);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OnDeviceMediaConfigure threw for device '{Device}' — swallowing to keep gst-rtsp-server alive; mount will not stream.", device.Name);
        }
    }

    /// <summary>
    /// <c>target-state</c> handler for a device's shared media (W10.9 I3 deadlock fix): when the media's
    /// target becomes NULL (teardown imminent, pipeline state not yet touched), quiesce the binding's
    /// processing-bridge pumps — stop them and flush/unblock their <c>block=true</c> appsrcs — so the
    /// following NULL transition can never wait on a streaming thread pinned inside a blocked push (the
    /// 2026-06-11 host-smoke wedge: blocked push → sink pad can't deactivate → unprepare deadlocks →
    /// mount frozen for all later clients). Fires on a gst-rtsp-server thread; per-element appsrc NULL
    /// is bounded (flush + task stop, no streaming-thread join through the blocked path).
    /// </summary>
    private void OnDeviceMediaTargetState(IntPtr mediaPtr, int state)
    {
        try
        {
            const int GstStateNull = 1; // GST_STATE_NULL
            if (state != GstStateNull)
            {
                return; // Only teardown needs the pre-NULL quiesce.
            }
            var binding = _mountTable.FindByMedia(mediaPtr)?.TryGetBinding(mediaPtr);
            if (binding is null)
            {
                return;
            }
            _logger.Log(LogLevel.Information, new EventId(5835, "Rtsp-media-target-null"),
                exception: null, state: (binding.Device.Name, mediaPtr.ToInt64()),
                formatter: (s, _) => $"rtsp-media-target-null · device={s.Name} mediaPtr=0x{s.Item2:X} (quiescing bridges pre-NULL)");
            binding.QuiesceProcessing();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OnDeviceMediaTargetState threw — swallowing to keep gst-rtsp-server alive.");
        }
    }

    /// <summary>
    /// <c>prepared</c> handler for a device's shared media (W10.9 I3, ADR-0057 (d)): the media's bin is now
    /// parented into gst-rtsp-server's pipeline, so <c>gst_element_get_bus</c> finally returns the bus every
    /// level message forwards through — attach the binding's <see cref="DeviceMediaBinding.AttachLevelTap"/>
    /// here (attaching at media-configure subscribed an orphaned pre-parenting bus; see the binding's doc).
    /// Fires on a gst-rtsp-server thread; everything here is non-blocking.
    /// </summary>
    private void OnDeviceMediaPrepared(IntPtr mediaPtr)
    {
        try
        {
            var binding = _mountTable.FindByMedia(mediaPtr)?.TryGetBinding(mediaPtr);
            if (binding is null)
            {
                return; // Concurrent recycle/teardown already dropped the binding — nothing to tap.
            }

            // ADR-0065: increment the prepared-media count for this device so IDeviceRuntimeProvider
            // can report active=true while at least one shared media is prepared.
            var deviceName = binding.Device.Name;
            _activeMediaByDevice.AddOrUpdate(deviceName, 1, (_, c) => c + 1);
            RaiseDeviceRuntimeChanged();

            var elementPtr = GstRtspServerInterop.RtspMediaGetElement(mediaPtr);
            if (elementPtr == IntPtr.Zero)
            {
                _logger.LogWarning("media-prepared: gst_rtsp_media_get_element returned NULL for device '{Device}'; levels stay idle for this media.", binding.Device.Name);
                return;
            }
            try
            {
                // owned:false — the media owns the element; we only need a bus to tap.
                var bin = (Gst.Bin)GLib.Object.GetObject(elementPtr, false);
                // Climb to the TOP-LEVEL media pipeline: level messages are re-posted hop-by-hop up the
                // bin hierarchy and only the topmost pipeline's bus is guaranteed to see them via
                // gst_bus_post (the factory bin's own bus is an intermediate child bus — subscribing
                // there observed zero messages, W10.9 I3 host-smoke). gst-rtsp-server's own media watch
                // lives on the same top bus; the tap's sync-message emission is non-consuming, so the
                // two coexist.
                Gst.Element top = bin;
                while (top.Parent is Gst.Element parent)
                {
                    top = parent;
                }
                if (top is Gst.Bin topBin)
                {
                    binding.AttachLevelTap(topBin);
                    _logger.Log(LogLevel.Information, new EventId(5834, "Rtsp-media-prepared"),
                        exception: null, state: (DeviceName: binding.Device.Name, Ptr: mediaPtr.ToInt64(), Top: top.Name),
                        formatter: (s, _) => $"rtsp-media-prepared · device={s.DeviceName} mediaPtr=0x{s.Ptr:X} top={s.Top} (level tap attached)");
                }
                else
                {
                    _logger.LogWarning("media-prepared: top-level parent of device '{Device}' media bin is not a bin — levels stay idle for this media.", binding.Device.Name);
                }
            }
            finally
            {
                GstRtspServerInterop.GObjectUnref(elementPtr);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OnDeviceMediaPrepared threw — swallowing to keep gst-rtsp-server alive (levels stay idle for this media).");
        }
    }

    /// <summary>
    /// <c>unprepared</c> handler for a device's shared media (ADR-0044 §5). Finds the owning mount entry by media
    /// pointer, removes the matching <see cref="DeviceMediaBinding"/>, and releases it (unregister appsrcs +
    /// release source handles → 15 s grace per source). Double-fire safe: <see cref="MountEntry.RemoveBinding"/>
    /// returns null if a concurrent recycle already released it, and the binding's own CAS guards the rest.
    /// </summary>
    private void OnDeviceMediaUnprepared(IntPtr mediaPtr)
    {
        try
        {
            var entry = _mountTable.FindByMedia(mediaPtr);

            // ADR-0065: resolve the device name BEFORE removing the binding so we can update the
            // per-device runtime counters even if RemoveBinding returns null (concurrent recycle).
            var deviceNameForRuntime = entry?.TryGetBinding(mediaPtr)?.Device.Name;

            var binding = entry?.RemoveBinding(mediaPtr);

            // ADR-0065: decrement prepared-media count; reset viewers to 0 (all clients gone when media unprepares).
            if (deviceNameForRuntime is not null)
            {
                _activeMediaByDevice.AddOrUpdate(deviceNameForRuntime, 0, (_, c) => Math.Max(0, c - 1));
                _viewersByDevice[deviceNameForRuntime] = 0;
                RaiseDeviceRuntimeChanged();
            }

            if (binding is null)
            {
                return; // Already released by a concurrent recycle/teardown — nothing to do.
            }
            // Release off the gst-rtsp-server thread: handle.DisposeAsync may await (producer teardown drains
            // buffers) and we must not block the media-unprepare path.
            _ = Task.Run(async () =>
            {
                try { await binding.ReleaseAsync().ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogError(ex, "device media-unprepared release threw · device={Device}", binding.Device.Name); }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OnDeviceMediaUnprepared threw — swallowing to keep gst-rtsp-server alive.");
        }
    }

    /// <summary>
    /// Install a bus watch on a media's pipeline element so composition errors/warnings surface in the JSON log
    /// (shared by device + passthrough media-configure). The delegate is rooted in <paramref name="rootList"/>
    /// (GC root, same finalizer-race rationale as ADR-0028). The watch is severed implicitly when the media's bus
    /// is destroyed on unprepare.
    /// </summary>
    private void InstallMediaBusWatch(IntPtr elementPtr, System.Collections.Generic.List<GstRtspServerInterop.BusFunc> rootList)
    {
        var busPtr = GstRtspServerInterop.ElementGetBus(elementPtr);
        if (busPtr == IntPtr.Zero)
        {
            _logger.LogWarning("media-configure: gst_element_get_bus returned NULL; cannot install bus watch.");
            return;
        }
        try
        {
            var busFunc = new GstRtspServerInterop.BusFunc(OnMediaBusMessage);
            rootList.Add(busFunc);
            var funcPtr = Marshal.GetFunctionPointerForDelegate(busFunc);
            var watchId = GstRtspServerInterop.BusAddWatch(busPtr, funcPtr, IntPtr.Zero);
            if (watchId == 0)
            {
                _logger.LogWarning("media-configure: gst_bus_add_watch returned 0; bus errors will not surface.");
                rootList.Remove(busFunc);
            }
        }
        finally
        {
            GstRtspServerInterop.GObjectUnref(busPtr);
        }
    }

    /// <summary>
    /// Passthrough factory <c>media-configure</c> handler (ADR-0038/0039 standalone mount). Installs ONLY a bus
    /// watch on the media's pipeline so the camera-pull errors surface in our JSON log — passthrough has no
    /// composition wiring + no producer acquire (it bypasses the producers entirely). The bus-watch delegate is
    /// rooted in <see cref="_passthroughBusWatchDelegates"/> (GC root, ADR-0028 finalizer-race rationale).
    /// </summary>
    private void OnPassthroughMediaConfigure(IntPtr factoryPtr, IntPtr mediaPtr, IntPtr userData)
    {
        try
        {
            _logger.Log(LogLevel.Information, new EventId(5833, "Rtsp-media-configure"),
                exception: null, state: mediaPtr.ToInt64(),
                formatter: (s, _) => $"rtsp-media-configure · passthrough · mediaPtr=0x{s:X}");

            if (mediaPtr == IntPtr.Zero) return;
            var elementPtr = GstRtspServerInterop.RtspMediaGetElement(mediaPtr);
            if (elementPtr == IntPtr.Zero)
            {
                _logger.LogWarning("passthrough media-configure: gst_rtsp_media_get_element returned NULL; cannot install bus watch.");
                return;
            }
            try
            {
                InstallMediaBusWatch(elementPtr, _passthroughBusWatchDelegates);
            }
            finally
            {
                GstRtspServerInterop.GObjectUnref(elementPtr);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OnPassthroughMediaConfigure threw — swallowing to keep gst-rtsp-server alive.");
        }
    }

    /// <summary>
    /// Bus-watch callback for the consumer pipeline. Logs every ERROR and WARNING
    /// message at the corresponding severity, with the <c>GError.message</c> and the
    /// debug string concatenated (same format we use for the producer pipeline's
    /// <see cref="Pipeline.CapturePipelineHost"/> bus extractor). Returns TRUE to keep
    /// the watch installed — only the media unprepare path removes it.
    /// </summary>
    private int OnMediaBusMessage(IntPtr busPtr, IntPtr messagePtr, IntPtr userData)
    {
        try
        {
            if (messagePtr == IntPtr.Zero) return 1;
            var type = GstRtspServerInterop.MessageGetType(messagePtr);
            if (type == GstRtspServerInterop.GstMessageType.Error)
            {
                var parsed = LogParsedBusMessage(messagePtr, isError: true);
                // Self-heal hook (ADR-0064): a hardware video-encoder session-open failure (the hybrid-
                // laptop NVENC priming gap) is recoverable by re-priming the driver in the Source layer.
                // Classify narrowly so an unrelated encoder error never triggers a re-prime; the hook is
                // non-blocking and debounces the ~9-error burst a single failed preroll emits.
                if (parsed is { } p && _encoderRecovery is not null
                    && IsHardwareEncoderSessionFailure(p.Message, p.Debug))
                {
                    _encoderRecovery.NotifyEncoderSessionFailed("device-media", p.Debug);
                }
            }
            else if (type == GstRtspServerInterop.GstMessageType.Warning)
            {
                LogParsedBusMessage(messagePtr, isError: false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OnMediaBusMessage threw — swallowing.");
        }
        return 1; // keep the watch
    }

    /// <summary>
    /// Parses + logs an ERROR/WARNING bus message and returns the (GError.message, debug) pair so the
    /// caller can classify it (e.g. the ADR-0064 nvenc session-open self-heal). Returns the parsed pair
    /// on success; the pair is also what was logged.
    /// </summary>
    private (string Message, string Debug) LogParsedBusMessage(IntPtr messagePtr, bool isError)
    {
        IntPtr errPtr = IntPtr.Zero;
        IntPtr debugPtr = IntPtr.Zero;
        try
        {
            if (isError)
            {
                GstRtspServerInterop.MessageParseError(messagePtr, out errPtr, out debugPtr);
            }
            else
            {
                GstRtspServerInterop.MessageParseWarning(messagePtr, out errPtr, out debugPtr);
            }

            var errMsg = ReadGErrorMessage(errPtr) ?? "<no-message>";
            var debugStr = ReadAndFreeUtf8(debugPtr) ?? "<no-debug>";
            var level = isError ? LogLevel.Error : LogLevel.Warning;
            var evt = isError ? MediaErrorEvent : MediaWarningEvent;
            var label = isError ? "error" : "warning";
            _logger.Log(level, evt,
                exception: null,
                state: (errMsg, debugStr),
                formatter: (s, _) => $"rtsp-media-bus-{label} · message={s.Item1} · debug={s.Item2}");
            return (errMsg, debugStr);
        }
        finally
        {
            if (errPtr != IntPtr.Zero) GstRtspServerInterop.GErrorFree(errPtr);
            // debugPtr is freed inside ReadAndFreeUtf8 when it returns a non-null string.
            // If it didn't (early return / zero ptr), GFree(zero) would be a no-op but we
            // skip the call to avoid relying on libc behaviour.
        }
    }

    /// <summary>
    /// Classifies a device media bus ERROR as the recoverable hybrid-laptop NVENC session-open failure
    /// (ADR-0064). Matches narrowly — an nvcodec/nvenc element marker AND a session-open signal — so a
    /// generic encoder error (e.g. caps negotiation, software encoder) never triggers a driver re-prime.
    /// The debug string looks like
    /// <c>../sys/nvcodec/gstnvencoder.cpp(1263): gst_nv_encoder_init_session (): …GstNvH264Enc:…: Failed to open session</c>.
    /// </summary>
    private static bool IsHardwareEncoderSessionFailure(string message, string debug)
    {
        static bool Has(string haystack, string needle) =>
            haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;

        var nvEncoder = Has(debug, "nvcodec") || Has(debug, "nvenc") || Has(debug, "nvh264") || Has(debug, "nvav1");
        var sessionFailure = Has(debug, "Failed to open session")
            || Has(debug, "open_encode_session")
            || Has(debug, "INVALID_VERSION")
            || Has(debug, "CUDA_ERROR_NO_DEVICE")
            || Has(message, "Could not encode");
        return nvEncoder && sessionFailure;
    }

    private static string? ReadGErrorMessage(IntPtr errPtr)
    {
        if (errPtr == IntPtr.Zero) return null;
        var err = Marshal.PtrToStructure<GstRtspServerInterop.GError>(errPtr);
        return err.Message == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(err.Message);
    }

    private static string? ReadAndFreeUtf8(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return null;
        var s = Marshal.PtrToStringUTF8(ptr);
        GstRtspServerInterop.GFree(ptr);
        return s;
    }

    private void OnClientClosed(IntPtr clientPtr, IntPtr userData)
    {
        try
        {
            if (!_clients.TryRemove(clientPtr, out var session))
            {
                _logger.LogWarning("rtsp-client-closed for unknown client pointer 0x{Ptr:X} — already removed?", clientPtr.ToInt64());
                return;
            }
            RaiseViewerCountChanged();

            // ADR-0065: if this client had issued a PLAY for a device, decrement that device's viewer count.
            if (session.DeviceName is { } dname)
            {
                _viewersByDevice.AddOrUpdate(dname, 0, (_, c) => Math.Max(0, c - 1));
                RaiseDeviceRuntimeChanged();
            }

            _logger.Log(LogLevel.Information, ClientClosedEvent,
                exception: null,
                state: session.SessionId,
                formatter: (id, _) => $"rtsp-client-closed · session={id}");

            // Per-session log file: write the close breadcrumb and dispose. SessionLog
            // may be null if file creation failed at connect time (logged as warning
            // back then); null-conditional avoids a second cascading failure.
            session.SessionLog?.Log("client-closed", new Dictionary<string, object?>
            {
                ["sessionId"] = session.SessionId,
            });
            session.SessionLog?.Dispose();

            // Release the lifecycle handle. The acquire might still be in flight — await
            // it on a threadpool task so the GLib loop is not blocked.
            _ = Task.Run(async () =>
            {
                try
                {
                    var handle = await session.AcquireTcs.Task.ConfigureAwait(false);
                    await handle.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "rtsp-client release failed · session={SessionId}", session.SessionId);
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OnClientClosed callback threw — swallowing to keep GLib loop alive");
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.Log(LogLevel.Information, ServerStoppingEvent,
            exception: null,
            state: 0,
            formatter: (_, _) => "rtsp-server stopping");

        // Unsubscribe FIRST so a late ConfigChanged event during shutdown can't queue an
        // idle source against the loop we're about to quit. The handler captures `this`,
        // not `sender`, so a missed event mid-shutdown is benign — but a queued recycle
        // running concurrently with our manual teardown would race on _server/_mounts.
        _configReader.ConfigChanged -= OnConfigChanged;

        // Detach the server's GSource so the loop's last iteration doesn't dispatch a
        // callback against a soon-to-be-disposed handle. Same rationale as the recycle
        // path's first step.
        if (_attachId != 0)
        {
            GstRtspServerInterop.GSourceRemove(_attachId);
            _attachId = 0;
        }

        // Quit the main loop AFTER detaching so the loop's final iteration unwinds clean.
        _loop?.Quit();
        if (_loopThread is not null)
        {
            // Wait up to 2 seconds for the loop thread to exit. A clean exit is
            // expected; if it hangs we proceed to dispose the server handle anyway —
            // GLib's MainLoop.Quit is documented to return immediately after marking
            // the loop for exit, and Run() returns once the current iteration finishes.
            _loopThread.Join(TimeSpan.FromSeconds(2));
        }

        // Phase 10 D1: release every device mount's source handles before the mount-points/server are disposed
        // (ADR-0044 §6). The 15 s grace per source then expires under the lifecycle's force-close at process exit.
        ReleaseAllDeviceBindings(_mountTable.Clear());

        // Dispose handles. Mount points before server: mount-points hold the factory
        // reference internally, and disposing the server while mount points are alive
        // is documented to be safe but the explicit order makes intent clear.
        _mounts?.Dispose();
        _mounts = null;
        _server?.Dispose();
        _server = null;
        // Same server → auth → cert teardown order as DetachAndTearDown: the server held a ref
        // on the auth, the auth holds a ref on the cert (ADR-0037).
        _auth?.Dispose(); _auth = null;
        _tlsCert?.Dispose(); _tlsCert = null;
        _loop = null;

        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Per-client state pinned for the duration of the client's connection. Holds a
    /// <see cref="System.Threading.Tasks.TaskCompletionSource"/> with the lifecycle
    /// handle (becomes available once AcquireAsync resolves) and the pinned `closed`
    /// signal callback delegate.
    /// </summary>
    private sealed class ClientSession
    {
        public ClientSession(string sessionId, IntPtr clientPtr)
        {
            SessionId = sessionId;
            ClientPtr = clientPtr;
        }

        public string SessionId { get; }
        public IntPtr ClientPtr { get; }

        public TaskCompletionSource<IAsyncDisposable> AcquireTcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GstRtspServerInterop.ClientClosedHandler? ClosedDelegate { get; set; }

        /// <summary>
        /// Pinned <c>play-request</c> signal delegate (ADR-0065). Stored here to prevent GC
        /// collection while the native signal connection is live (same pattern as ClosedDelegate).
        /// </summary>
        public GstRtspServerInterop.PlayRequestHandler? PlayRequestDelegate { get; set; }

        /// <summary>
        /// Device name resolved on the first PLAY request (ADR-0065 best-effort viewer count).
        /// Non-null after the first play-request fires; used as a latch so multi-PLAY clients
        /// are counted at most once, and to decrement the count on close.
        /// </summary>
        public string? DeviceName { get; set; }

        /// <summary>
        /// Per-session JSON Lines log file (W1b4 V1). Null if factory creation failed at
        /// connect time — see <see cref="OnClientConnected"/>. Disposed by
        /// <see cref="OnClientClosed"/> or by the factory recycle path.
        /// </summary>
        public IRtspSessionLog? SessionLog { get; set; }
    }

    /// <summary>
    /// No-op lifecycle handle for IP-camera PASSTHROUGH sessions (ADR-0038/0039). Passthrough
    /// mounts never call <see cref="ICaptureLifecycle.AcquireAsync"/> — the factory's rtspsrc bin
    /// is self-contained and the producer is not built — so there is no real refcount handle to
    /// resolve <see cref="ClientSession.AcquireTcs"/> with. This singleton lets the kick/teardown
    /// path (<see cref="KickClientsLocked"/> / <see cref="OnClientClosed"/>) await
    /// <see cref="DisposeAsync"/> uniformly for every session kind without a null/branch check.
    /// Stateless ⇒ a single shared instance is safe across all passthrough sessions.
    /// </summary>
    private sealed class NoopLifecycleHandle : IAsyncDisposable
    {
        /// <summary>The shared, stateless instance handed to every passthrough session.</summary>
        public static readonly NoopLifecycleHandle Instance = new();

        private NoopLifecycleHandle() { }

        /// <summary>Releases nothing — passthrough holds no producer refcount. Completes synchronously.</summary>
        public System.Threading.Tasks.ValueTask DisposeAsync() => System.Threading.Tasks.ValueTask.CompletedTask;
    }
}
