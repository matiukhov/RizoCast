using System;
using System.Runtime.InteropServices;

namespace RizoCast.MediaCore.Source.Rtsp.Native;

/// <summary>
/// Minimal P/Invoke surface against <c>libgstrtspserver-1.0-0.dll</c> and
/// <c>libgobject-2.0-0.dll</c>. Covers only the entry points required by Phase 1b's
/// shared RTSP media factory + client lifecycle hooks. See
/// <see href="../../../../../docs/adr/0016-gst-rtsp-server-via-pinvoke.md">ADR-0016</see>
/// for the rationale (the gstreamer-sharp managed binding omits the <c>Gst.RtspServer</c>
/// namespace; native DLL is bundled per ADR-0013).
///
/// <para>
/// <b>String marshalling.</b> All char-pointer arguments are UTF-8. <see cref="LPUtf8Str"/>
/// (the <c>UnmanagedType.LPUTF8Str</c> alias built into .NET 6+) converts on the way in.
/// Returned native strings (not used in this surface) would need explicit marshalling;
/// we route around that by passing only managed-owned strings.
/// </para>
///
/// <para>
/// <b>GObject reference ownership.</b> Functions documented as <c>transfer-full</c> in
/// gst-rtsp-server return a reference the caller owns and must release via
/// <see cref="GObjectUnref"/>. <c>transfer-floating</c> means the returned object has a
/// floating reference that <c>g_object_ref_sink</c> consumes — none of the entry points
/// we use return floating refs (factories and servers are full-transfer), so the helper
/// is not bound here.
/// </para>
///
/// <para>
/// <b>Why not SafeHandle on every pointer.</b> SafeHandle adds GC root pinning that
/// helps prevent finalizer races but complicates the signal-callback path: a
/// <c>GstRTSPClient*</c> arriving in the <c>client-connected</c> callback is short-lived
/// from .NET's perspective (we hook <c>closed</c> immediately, then forget the pointer),
/// and wrapping it in a SafeHandle would either require taking an extra <c>g_object_ref</c>
/// (which we'd then have to release in <c>closed</c>) or expose a non-owning handle —
/// both more complex than raw <c>IntPtr</c> with disciplined refs. The long-lived
/// objects (server, factory, mount points) ARE wrapped in
/// <see cref="RtspServerSafeHandle"/> / <see cref="RtspMediaFactorySafeHandle"/> /
/// <see cref="RtspMountPointsSafeHandle"/> because their disposal must compose with
/// .NET shutdown semantics.
/// </para>
/// </summary>
internal static class GstRtspServerInterop
{
    private const string GstRtspServerLib = "gstrtspserver-1.0-0";
    private const string GstLib = "gstreamer-1.0-0";
    private const string GObjectLib = "gobject-2.0-0";
    private const string GLibLib = "glib-2.0-0";

    // GIO carries the TLS certificate type (GTlsCertificate) + its OpenSSL backend
    // (gioopenssl module) — the RTSPS cert is built via g_tls_certificate_new_from_pem
    // from here (ADR-0037). Bundled alongside the GStreamer runtime (ADR-0013).
    private const string GioLib = "gio-2.0-0";

    /// <summary>GLib boolean: 0 = false, non-zero = true. We use 1 explicitly.</summary>
    internal const int GTrue = 1;
    internal const int GFalse = 0;

    // -------- Server lifecycle (gstrtspserver-1.0-0) --------

    /// <summary>
    /// <c>GstRTSPServer * gst_rtsp_server_new(void)</c> — allocates a new server with
    /// default settings (binds <c>"*"</c>, port <c>"8554"</c>, no auth). Returns a
    /// transfer-full reference. Caller is responsible for <see cref="GObjectUnref"/> on
    /// shutdown.
    /// </summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_server_new", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr RtspServerNew();

    /// <summary>
    /// <c>void gst_rtsp_server_set_service(GstRTSPServer*, const gchar*)</c>. The port
    /// is set as a string (matches IETF service-name semantics; gst-rtsp-server parses
    /// it as a port number internally).
    /// </summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_server_set_service", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    internal static extern void RtspServerSetService(IntPtr server, [MarshalAs(UnmanagedType.LPUTF8Str)] string service);

    /// <summary>
    /// <c>void gst_rtsp_server_set_address(GstRTSPServer*, const gchar*)</c>. Pass
    /// <c>"127.0.0.1"</c> for loopback bind per OQ5. Default is <c>"0.0.0.0"</c> which
    /// would listen on all interfaces.
    /// </summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_server_set_address", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    internal static extern void RtspServerSetAddress(IntPtr server, [MarshalAs(UnmanagedType.LPUTF8Str)] string address);

    /// <summary>
    /// <c>GstRTSPMountPoints * gst_rtsp_server_get_mount_points(GstRTSPServer*)</c>.
    /// Returns transfer-full — caller unrefs.
    /// </summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_server_get_mount_points", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr RtspServerGetMountPoints(IntPtr server);

    /// <summary>
    /// <c>guint gst_rtsp_server_attach(GstRTSPServer*, GMainContext*)</c>. Passing
    /// <see cref="IntPtr.Zero"/> for the context attaches to the default GMainContext;
    /// requires that a GMainLoop is running on that context. Returns 0 on failure
    /// (typical cause: port in use).
    /// </summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_server_attach", CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint RtspServerAttach(IntPtr server, IntPtr mainContext);

    // -------- MediaFactory --------

    /// <summary>
    /// <c>GstRTSPMediaFactory * gst_rtsp_media_factory_new(void)</c>. Transfer-full.
    /// </summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_media_factory_new", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr RtspMediaFactoryNew();

    /// <summary>
    /// <c>void gst_rtsp_media_factory_set_launch(GstRTSPMediaFactory*, const gchar*)</c>
    /// — sets the gst-launch description used to construct the underlying media pipeline
    /// each time a client connects.
    /// </summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_media_factory_set_launch", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    internal static extern void RtspMediaFactorySetLaunch(IntPtr factory, [MarshalAs(UnmanagedType.LPUTF8Str)] string launch);

    /// <summary>
    /// <c>void gst_rtsp_media_factory_set_shared(GstRTSPMediaFactory*, gboolean)</c>.
    /// When TRUE, all clients of one mount point share a single underlying pipeline —
    /// hardware opens once, ADR-0015 inter-element fan-out's RTSP consumer pipeline is
    /// reused across clients.
    /// </summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_media_factory_set_shared", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void RtspMediaFactorySetShared(IntPtr factory, int shared);

    /// <summary>
    /// <c>void gst_rtsp_media_factory_set_suspend_mode(GstRTSPMediaFactory*, GstRTSPSuspendMode)</c>. Controls what
    /// gst-rtsp-server does to a prepared media between DESCRIBE and PLAY. Phase 10 D1: device factories are fed by
    /// live managed <c>appsrc</c>s off the <see cref="!:RawFanout"/> — the DEFAULT reset/pause suspend tears the
    /// appsrc streaming loop down between preroll and PLAY, which surfaces as "Internal data stream error" on every
    /// cell/mic appsrc. <see cref="GstRtspSuspendMode.None"/> (0) keeps the media PLAYING through the DESCRIBE→PLAY
    /// gap so the appsrc-fed pipeline never suspends (ADR-0044; standard requirement for appsrc-based factories).
    /// </summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_media_factory_set_suspend_mode", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void RtspMediaFactorySetSuspendMode(IntPtr factory, int mode);

    /// <summary><c>GstRTSPSuspendMode</c> (rtsp-media.h): NONE=0 (don't suspend — required for live appsrc factories),
    /// PAUSE=1, RESET=2. RizoCast pins NONE on every device factory so the appsrc-fed composition survives DESCRIBE→PLAY.</summary>
    internal enum GstRtspSuspendMode
    {
        None = 0,
        Pause = 1,
        Reset = 2,
    }

    /// <summary>
    /// <c>void gst_rtsp_media_factory_set_protocols(GstRTSPMediaFactory*, GstRTSPLowerTrans)</c>.
    /// Restricts the lower-layer transports advertised in the SDP and accepted at SETUP
    /// to the bitmask given. RizoCast pins <see cref="GstRtspLowerTrans.Tcp"/> so RTP/RTCP
    /// always interleaves over the existing RTSP TCP connection — no separate UDP sockets,
    /// no firewall surprises, and packet ordering is delivered by TCP rather than by the
    /// receiver's jitter buffer.
    /// </summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_media_factory_set_protocols", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void RtspMediaFactorySetProtocols(IntPtr factory, uint protocols);

    /// <summary>
    /// <c>GstRTSPLowerTrans</c> enum from <c>gst-rtsp/gstrtsptransport.h</c>. Bitmask of
    /// transport protocols a media factory will advertise/accept. We only use TCP (4)
    /// today; future TLS support would OR in 32.
    /// </summary>
    [System.Flags]
    internal enum GstRtspLowerTrans : uint
    {
        Unknown = 0,
        Udp = 1u << 0,
        UdpMulticast = 1u << 1,
        Tcp = 1u << 2,
        Http = 1u << 4,
        Tls = 1u << 5,
    }

    /// <summary>
    /// <c>void gst_rtsp_mount_points_add_factory(GstRTSPMountPoints*, const gchar* path,
    /// GstRTSPMediaFactory* factory)</c>. <b>Transfers full reference</b> on
    /// <paramref name="factory"/>: caller must NOT unref the factory after this call.
    /// </summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_mount_points_add_factory", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    internal static extern void RtspMountPointsAddFactory(IntPtr mounts, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr factory);

    // -------- RTSPS / TLS (ADR-0037) --------

    /// <summary><c>GTlsCertificate * g_tls_certificate_new_from_pem(const gchar* data, gssize length, GError**)</c>. length = -1 ⇒ NUL-terminated. Transfer-full; release via <see cref="GObjectUnref"/>. data = PEM cert+key concatenated. error out-param non-zero ⇒ read GError.message + free.</summary>
    [DllImport(GioLib, EntryPoint = "g_tls_certificate_new_from_pem", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr TlsCertificateNewFromPem([MarshalAs(UnmanagedType.LPUTF8Str)] string data, IntPtr length, out IntPtr error);

    /// <summary><c>GstRTSPAuth * gst_rtsp_auth_new(void)</c>. Transfer-full. Here used purely as a TLS-cert carrier — auth mode stays NONE (TLS ≠ auth, ADR-0037).</summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_auth_new", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr RtspAuthNew();

    /// <summary><c>void gst_rtsp_auth_set_tls_certificate(GstRTSPAuth*, GTlsCertificate*)</c>. Once a cert is set, the server only accepts TLS-negotiated (rtsps://) clients. The auth keeps its own ref on the cert.</summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_auth_set_tls_certificate", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void RtspAuthSetTlsCertificate(IntPtr auth, IntPtr cert);

    /// <summary><c>void gst_rtsp_auth_set_tls_authentication_mode(GstRTSPAuth*, GTlsAuthenticationMode)</c>. We pass NONE (0): TLS without client-cert auth — anonymous-over-TLS, decoupled from auth (ADR-0037).</summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_auth_set_tls_authentication_mode", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void RtspAuthSetTlsAuthenticationMode(IntPtr auth, int mode);

    /// <summary><c>void gst_rtsp_server_set_auth(GstRTSPServer*, GstRTSPAuth*)</c>. transfer-none — the server takes its own ref; the caller still unrefs its auth handle on dispose.</summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_server_set_auth", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void RtspServerSetAuth(IntPtr server, IntPtr auth);

    /// <summary>GTlsAuthenticationMode (GIO): NONE = no client cert requested — RizoCast's RTSPS posture (TLS ≠ auth, ADR-0037).</summary>
    internal const int GTlsAuthenticationNone = 0;

    // -------- RTSPS anonymous access (ADR-0037) --------
    // Attaching ANY GstRTSPAuth (even purely as a TLS-cert carrier) turns ON gst-rtsp-server's
    // media-factory permission checks; an unauthenticated client without a token/role is then
    // rejected with RTSP 401. To preserve anonymous-over-TLS (TLS ≠ auth) we install a default
    // token carrying the "anonymous" role on the auth and grant that role access+construct on
    // the factory.

    /// <summary>
    /// <c>GstRTSPToken * gst_rtsp_token_new(const gchar* firstfield, ...)</c> — varargs
    /// (field, GType, value, ..., NULL). Declared fixed-arity for our single (role) field: on the
    /// Microsoft x64 ABI integer/pointer varargs share the RCX/RDX/R8/R9→stack layout with named
    /// args, so this matches the native call. Transfer-full; release via <see cref="MiniObjectUnref"/>
    /// (<c>gst_rtsp_token_unref</c> is a macro for it).
    /// </summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_token_new", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr RtspTokenNew(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string firstField,
        UIntPtr gType,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value,
        IntPtr terminator);

    /// <summary><c>void gst_rtsp_auth_set_default_token(GstRTSPAuth*, GstRTSPToken*)</c>. The token applied to clients that don't authenticate. transfer-none — refs the token internally; caller unrefs its own ref.</summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_auth_set_default_token", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void RtspAuthSetDefaultToken(IntPtr auth, IntPtr token);

    /// <summary><c>gchar * gst_rtsp_auth_make_basic(const gchar* user, const gchar* pass)</c>.
    /// Builds the base64("user:pass") credential string consumed by <see cref="RtspAuthAddBasic"/>.
    /// Transfer-full <c>gchar*</c> → caller MUST release with <see cref="GFree"/>. Returned as a raw
    /// <see cref="IntPtr"/> (not an auto-marshalled string) precisely so the original pointer survives
    /// for g_free; marshalling to a managed string would copy the bytes and lose the pointer to free.</summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_auth_make_basic", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr RtspAuthMakeBasic(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string user,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pass);

    /// <summary><c>void gst_rtsp_auth_add_basic(GstRTSPAuth*, const gchar* basic, GstRTSPToken*)</c>.
    /// Maps the base64 credential (<paramref name="basic"/>, the raw IntPtr from <see cref="RtspAuthMakeBasic"/>)
    /// to <paramref name="token"/>. transfer-none on token — auth refs it internally; the caller still
    /// unrefs its own token ref via <see cref="MiniObjectUnref"/>.</summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_auth_add_basic", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void RtspAuthAddBasic(IntPtr auth, IntPtr basic, IntPtr token);

    /// <summary><c>GstRTSPPermissions * gst_rtsp_permissions_new(void)</c>. Transfer-full; release via <see cref="MiniObjectUnref"/> (<c>gst_rtsp_permissions_unref</c> is a macro for it).</summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_permissions_new", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr RtspPermissionsNew();

    /// <summary><c>void gst_rtsp_permissions_add_permission_for_role(GstRTSPPermissions*, const gchar* role, const gchar* permission, gboolean allowed)</c>. Non-varargs sibling of <c>add_role</c> — adds one role→permission grant.</summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_permissions_add_permission_for_role", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void RtspPermissionsAddPermissionForRole(IntPtr permissions,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string role, [MarshalAs(UnmanagedType.LPUTF8Str)] string permission, int allowed);

    /// <summary><c>void gst_rtsp_media_factory_set_permissions(GstRTSPMediaFactory*, GstRTSPPermissions*)</c>. transfer-none — refs the permissions internally; caller unrefs its own ref.</summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_media_factory_set_permissions", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void RtspMediaFactorySetPermissions(IntPtr factory, IntPtr permissions);

    /// <summary><c>void gst_mini_object_unref(GstMiniObject*)</c>. GstRTSPToken / GstRTSPPermissions are GstMiniObjects; their <c>*_unref</c> are macros for this (so the bare symbols are not exported).</summary>
    [DllImport(GstLib, EntryPoint = "gst_mini_object_unref", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void MiniObjectUnref(IntPtr miniObject);

    /// <summary>GLib fundamental GType for <c>gchararray</c> (string): ABI-stable <c>(16 &lt;&lt; 2) = 64</c>. Passed to <see cref="RtspTokenNew"/> for the role string field.</summary>
    internal static readonly UIntPtr GTypeString = (UIntPtr)64;

    /// <summary>gst-rtsp-server token field for the media-factory role (<c>GST_RTSP_TOKEN_MEDIA_FACTORY_ROLE</c>).</summary>
    internal const string TokenMediaFactoryRole = "media.factory.role";
    /// <summary>Factory access permission (<c>GST_RTSP_PERM_MEDIA_FACTORY_ACCESS</c>) — gates DESCRIBE.</summary>
    internal const string PermMediaFactoryAccess = "media.factory.access";
    /// <summary>Factory construct permission (<c>GST_RTSP_PERM_MEDIA_FACTORY_CONSTRUCT</c>) — gates media build at SETUP.</summary>
    internal const string PermMediaFactoryConstruct = "media.factory.construct";
    /// <summary>The role RizoCast grants unauthenticated TLS clients (anonymous-over-TLS, ADR-0037).</summary>
    internal const string AnonymousRole = "anonymous";

    /// <summary>Role string carried by the basic-auth token + granted on every factory when
    /// credentials.mode=basic (ADR-0071). Distinct from <see cref="AnonymousRole"/> so the
    /// anonymous default-token path and the basic-credential path never alias.</summary>
    internal const string BasicAuthRole = "rizocast-user";

    /// <summary>
    /// <c>void gst_rtsp_client_close(GstRTSPClient*)</c> — terminate this client's RTSP
    /// session: send the final response, close the TCP socket, fire the <c>closed</c>
    /// signal. Without an explicit close, disposing the server alone leaves clients
    /// stranded — their TCP connection persists, their media is gone, and the operator
    /// sees "video freezes on the last frame, RTSP time bar keeps running" until the
    /// client reconnects manually. We call this for every tracked client during the
    /// factory recycle path.
    /// </summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_client_close", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void RtspClientClose(IntPtr client);

    /// <summary>
    /// <c>void gst_rtsp_mount_points_remove_factory(GstRTSPMountPoints*, const gchar* path)</c>
    /// — unmount the factory previously added via <see cref="RtspMountPointsAddFactory"/>.
    /// Releases the reference mount-points held on the factory; the underlying factory
    /// GObject is freed if no other refs remain. Used by the config-change hot-reload path
    /// when the operator changes the mount point string (old path needs to be reclaimed)
    /// or when the new config is non-runnable (factory removed, server stays in idle).
    /// </summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_mount_points_remove_factory", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    internal static extern void RtspMountPointsRemoveFactory(IntPtr mounts, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    // -------- GLib main loop / sources (glib-2.0-0) --------

    /// <summary>
    /// <c>gboolean g_source_remove(guint tag)</c> — removes the GSource with the given id
    /// from the default GMainContext. Returns TRUE if a source matching <paramref name="tag"/>
    /// was found and removed. Used to detach the gst-rtsp-server's GSource (returned by
    /// <see cref="RtspServerAttach"/>) before disposing the server during hot-reload of
    /// the RTSP port or address.
    /// </summary>
    [DllImport(GLibLib, EntryPoint = "g_source_remove", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int GSourceRemove(uint tag);

    // -------- GObject (gobject-2.0-0) --------

    /// <summary>
    /// <c>void g_object_unref(gpointer)</c> — release one reference. Pass
    /// <see cref="IntPtr.Zero"/> is undefined behaviour; callers must guard.
    /// </summary>
    [DllImport(GObjectLib, EntryPoint = "g_object_unref", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void GObjectUnref(IntPtr obj);

    /// <summary>
    /// <c>gulong g_signal_connect_data(gpointer instance, const gchar* detailed_signal,
    /// GCallback handler, gpointer data, GClosureNotify destroy_data, GConnectFlags flags)</c>.
    /// Returns the handler id (0 on failure). Used to wire <c>client-connected</c> on the
    /// server and <c>closed</c> on each client. <paramref name="data"/> is the marshalled
    /// <see cref="GCHandle"/> of the managed callback state; <paramref name="destroyData"/>
    /// runs when the signal connection is severed (typically when the GObject is unref'd
    /// to zero) and is responsible for freeing the GCHandle.
    /// </summary>
    [DllImport(GObjectLib, EntryPoint = "g_signal_connect_data", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    internal static extern ulong GSignalConnectData(
        IntPtr instance,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string detailedSignal,
        IntPtr handler,
        IntPtr data,
        IntPtr destroyData,
        int flags);

    /// <summary>Managed delegate matching the <c>client-connected</c> signal: <c>void(GstRTSPServer*, GstRTSPClient*, gpointer)</c>.</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void ClientConnectedHandler(IntPtr server, IntPtr client, IntPtr userData);

    /// <summary>Managed delegate matching the <c>closed</c> signal on <c>GstRTSPClient</c>: <c>void(GstRTSPClient*, gpointer)</c>.</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void ClientClosedHandler(IntPtr client, IntPtr userData);

    /// <summary>
    /// Managed delegate matching the <c>play-request</c> signal on <c>GstRTSPClient</c>:
    /// <c>void(GstRTSPClient*, GstRTSPContext*, gpointer)</c>. Fires when a client sends a
    /// PLAY request; used to resolve which device the client is viewing (best-effort native
    /// hook for per-device viewer count, ADR-0065).
    /// </summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void PlayRequestHandler(IntPtr client, IntPtr context, IntPtr userData);

    /// <summary>Managed delegate matching <c>GClosureNotify</c>: <c>void(gpointer data, GClosure*)</c>. Called when a signal connection is destroyed.</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void GClosureNotify(IntPtr data, IntPtr closure);

    /// <summary>
    /// Managed delegate matching the factory's <c>media-configure</c> signal:
    /// <c>void(GstRTSPMediaFactory*, GstRTSPMedia*, gpointer)</c>. Fires once each time
    /// gst-rtsp-server constructs a fresh GstRTSPMedia from the factory — that's our
    /// hook point for installing a bus watch on the consumer pipeline.
    /// </summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void MediaConfigureHandler(IntPtr factory, IntPtr media, IntPtr userData);

    /// <summary>
    /// Managed delegate matching the <c>GstRTSPMedia</c> <c>unprepared</c> signal:
    /// <c>void(GstRTSPMedia*, gpointer)</c>. Fires when gst-rtsp-server tears a media's
    /// pipeline down to NULL (last client of a shared mount disconnected). Phase 10 D1
    /// (<see href="../../../../../docs/adr/0044-multi-mount-rtsp-virtual-devices.md">ADR-0044</see>
    /// §5): our hook point for releasing the device's per-source <c>"compose"</c> refcount
    /// handles + unregistering the composition appsrcs from their fan-outs, so a device with
    /// no clients holds no hardware (the last release starts the source's 15 s grace, ADR-0011).
    /// </summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void MediaUnpreparedHandler(IntPtr media, IntPtr userData);

    /// <summary>
    /// Managed delegate matching the <c>GstRTSPMedia</c> <c>target-state</c> signal:
    /// <c>void(GstRTSPMedia*, gint state, gpointer)</c>. Fires when the media's TARGET pipeline
    /// state changes — crucially BEFORE the actual <c>gst_element_set_state</c> on the media
    /// pipeline. W10.9 I3 (2026-06-11): the pre-NULL hook used to quiesce the processing-bridge
    /// pumps (unblock any <c>block=true</c> appsrc push) so the NULL transition can never deadlock
    /// on a pinned streaming thread. <c>state</c> is the raw <c>GstState</c> (NULL = 1).
    /// </summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void MediaTargetStateHandler(IntPtr media, int state, IntPtr userData);

    /// <summary>
    /// Managed delegate matching <c>GstBusFunc</c>:
    /// <c>gboolean (*)(GstBus*, GstMessage*, gpointer)</c>. Return TRUE (non-zero) to keep
    /// the watch attached, FALSE to remove. We keep the watch alive for the media's
    /// lifetime so we accept and log every error/warning until gst-rtsp-server unrefs
    /// the bus.
    /// </summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int BusFunc(IntPtr bus, IntPtr message, IntPtr userData);

    // -------- GStreamer core (gstreamer-1.0-0) — bus access for the factory media --------

    /// <summary>
    /// <c>GstElement * gst_rtsp_media_get_element(GstRTSPMedia*)</c>. Returns the top-level
    /// bin of the media's pipeline (the gst_parse_launch'd one). Transfer-full: caller
    /// must <see cref="GObjectUnref"/>.
    /// </summary>
    [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_media_get_element", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr RtspMediaGetElement(IntPtr media);

    /// <summary>
    /// <c>GstBus * gst_element_get_bus(GstElement*)</c>. Returns transfer-full reference;
    /// caller unrefs. For top-level pipelines this returns the pipeline's owned bus. For
    /// child elements it returns the parent pipeline's bus.
    /// </summary>
    [DllImport(GstLib, EntryPoint = "gst_element_get_bus", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr ElementGetBus(IntPtr element);

    /// <summary>
    /// <c>guint gst_bus_add_watch(GstBus*, GstBusFunc, gpointer)</c>. Registers a watch on
    /// the bus that dispatches messages to <paramref name="func"/> on the default GMainContext.
    /// Returns the source id (non-zero on success). The watch is removed when
    /// <paramref name="func"/> returns FALSE or when <see cref="GSourceRemove"/> is called.
    /// </summary>
    [DllImport(GstLib, EntryPoint = "gst_bus_add_watch", CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint BusAddWatch(IntPtr bus, IntPtr func, IntPtr userData);

    /// <summary>
    /// <c>GstMessageType gst_message_get_type(GstMessage*)</c>. Returns the message type
    /// (bitmask). We only test against ERROR (1 &lt;&lt; 2) and WARNING (1 &lt;&lt; 3) — see
    /// <see cref="GstMessageType"/>.
    /// </summary>
    [DllImport(GstLib, EntryPoint = "gst_message_get_type", CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint MessageGetType(IntPtr message);

    /// <summary>
    /// <c>void gst_message_parse_error(GstMessage*, GError**, gchar** debug)</c>. Extracts
    /// the GError and the debug string. The GError must be freed via <c>g_error_free</c>
    /// and the debug string via <c>g_free</c> — we do both inline in the handler.
    /// </summary>
    [DllImport(GstLib, EntryPoint = "gst_message_parse_error", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void MessageParseError(IntPtr message, out IntPtr error, out IntPtr debug);

    /// <summary>Companion to <see cref="MessageParseError"/> for WARNING-typed messages.</summary>
    [DllImport(GstLib, EntryPoint = "gst_message_parse_warning", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void MessageParseWarning(IntPtr message, out IntPtr error, out IntPtr debug);

    /// <summary>Frees a string allocated by GLib (<c>g_free</c>); used for the debug string from <see cref="MessageParseError"/> / <see cref="MessageParseWarning"/>.</summary>
    [DllImport(GLibLib, EntryPoint = "g_free", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void GFree(IntPtr ptr);

    /// <summary><c>void g_error_free(GError*)</c> — releases the GError returned by parse-error/parse-warning.</summary>
    [DllImport(GLibLib, EntryPoint = "g_error_free", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void GErrorFree(IntPtr error);

    /// <summary>
    /// Subset of <c>GstMessageType</c> (gstreamer/gst/gstmessage.h). The full bitmask has
    /// many entries; we only care about the two that surface pipeline failures.
    /// </summary>
    internal static class GstMessageType
    {
        public const uint Error = 1u << 2;
        public const uint Warning = 1u << 3;
    }

    /// <summary>
    /// Layout of <c>GError</c> (gerror.h). Used by <see cref="Marshal.PtrToStructure"/> to
    /// extract the <c>message</c> field after <see cref="MessageParseError"/> writes a
    /// <c>GError*</c>. Only <see cref="Message"/> is needed for our diagnostic — domain
    /// and code are skipped because the message text is already domain-prefixed.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct GError
    {
        public uint Domain;
        public int Code;
        public IntPtr Message;
    }
}
