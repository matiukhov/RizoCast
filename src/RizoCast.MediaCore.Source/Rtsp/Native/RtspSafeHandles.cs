using System;
using Microsoft.Win32.SafeHandles;

namespace RizoCast.MediaCore.Source.Rtsp.Native;

/// <summary>
/// SafeHandle around <c>GstRTSPServer*</c> (transfer-full from <see cref="GstRtspServerInterop.RtspServerNew"/>);
/// <see cref="ReleaseHandle"/> calls <c>g_object_unref</c>. Disposed in the host's stop path AFTER the GLib main
/// loop quits — the final <c>unref</c> runs the signal connections' <c>destroy_data</c> callbacks, releasing the
/// managed <see cref="System.Runtime.InteropServices.GCHandle"/> for the <c>client-connected</c> closure.
/// </summary>
internal sealed class RtspServerSafeHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public RtspServerSafeHandle() : base(ownsHandle: true)
    {
    }

    /// <summary>Construct the underlying server and take ownership of its initial reference.</summary>
    public static RtspServerSafeHandle Create()
    {
        var ptr = GstRtspServerInterop.RtspServerNew();
        if (ptr == IntPtr.Zero)
        {
            throw new InvalidOperationException("gst_rtsp_server_new returned NULL.");
        }
        var safe = new RtspServerSafeHandle();
        safe.SetHandle(ptr);
        return safe;
    }

    /// <summary>Raw pointer for interop. Callers must keep this SafeHandle alive across the native call (finalization race).</summary>
    public IntPtr Raw => handle;

    protected override bool ReleaseHandle()
    {
        if (handle != IntPtr.Zero)
        {
            GstRtspServerInterop.GObjectUnref(handle);
        }
        return true;
    }
}

/// <summary>SafeHandle wrapper around <c>GstRTSPMountPoints*</c>. Transfer-full from <see cref="GstRtspServerInterop.RtspServerGetMountPoints"/>.</summary>
internal sealed class RtspMountPointsSafeHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public RtspMountPointsSafeHandle() : base(ownsHandle: true)
    {
    }

    public static RtspMountPointsSafeHandle FromServer(RtspServerSafeHandle server)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (server.IsInvalid) throw new ObjectDisposedException(nameof(server));
        var ptr = GstRtspServerInterop.RtspServerGetMountPoints(server.Raw);
        if (ptr == IntPtr.Zero)
        {
            throw new InvalidOperationException("gst_rtsp_server_get_mount_points returned NULL.");
        }
        var safe = new RtspMountPointsSafeHandle();
        safe.SetHandle(ptr);
        return safe;
    }

    public IntPtr Raw => handle;

    protected override bool ReleaseHandle()
    {
        if (handle != IntPtr.Zero)
        {
            GstRtspServerInterop.GObjectUnref(handle);
        }
        return true;
    }
}

/// <summary>
/// SafeHandle around <c>GstRTSPMediaFactory*</c>. <see cref="Create"/> takes the transfer-full ref;
/// <see cref="ReleaseToMountPoints"/> hands it to mount-points (which take ownership), neutering this handle
/// so <see cref="ReleaseHandle"/> becomes a no-op.
/// </summary>
internal sealed class RtspMediaFactorySafeHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    private bool _transferred;

    public RtspMediaFactorySafeHandle() : base(ownsHandle: true)
    {
    }

    public static RtspMediaFactorySafeHandle Create()
    {
        var ptr = GstRtspServerInterop.RtspMediaFactoryNew();
        if (ptr == IntPtr.Zero)
        {
            throw new InvalidOperationException("gst_rtsp_media_factory_new returned NULL.");
        }
        var safe = new RtspMediaFactorySafeHandle();
        safe.SetHandle(ptr);
        return safe;
    }

    public IntPtr Raw => handle;

    public void SetLaunch(string launch)
    {
        ArgumentException.ThrowIfNullOrEmpty(launch);
        if (IsInvalid) throw new ObjectDisposedException(nameof(RtspMediaFactorySafeHandle));
        GstRtspServerInterop.RtspMediaFactorySetLaunch(handle, launch);
    }

    public void SetShared(bool shared)
    {
        if (IsInvalid) throw new ObjectDisposedException(nameof(RtspMediaFactorySafeHandle));
        GstRtspServerInterop.RtspMediaFactorySetShared(handle, shared ? GstRtspServerInterop.GTrue : GstRtspServerInterop.GFalse);
    }

    /// <summary>
    /// Pin the factory's suspend mode. Device factories pass <see cref="GstRtspServerInterop.GstRtspSuspendMode.None"/>
    /// so the live <c>appsrc</c>-fed composition is not torn down between DESCRIBE and PLAY (Phase 10 D1, ADR-0044) —
    /// the default reset/pause suspend breaks appsrc streaming with "Internal data stream error".
    /// </summary>
    public void SetSuspendMode(GstRtspServerInterop.GstRtspSuspendMode mode)
    {
        if (IsInvalid) throw new ObjectDisposedException(nameof(RtspMediaFactorySafeHandle));
        GstRtspServerInterop.RtspMediaFactorySetSuspendMode(handle, (int)mode);
    }

    /// <summary>
    /// Pin the lower-layer transports the factory advertises + accepts. Called with
    /// <see cref="GstRtspServerInterop.GstRtspLowerTrans.Tcp"/> so RTP/RTCP always tunnels over the RTSP TCP
    /// connection (interleaved); rationale in the interop method's XML-doc.
    /// </summary>
    public void SetProtocols(GstRtspServerInterop.GstRtspLowerTrans protocols)
    {
        if (IsInvalid) throw new ObjectDisposedException(nameof(RtspMediaFactorySafeHandle));
        GstRtspServerInterop.RtspMediaFactorySetProtocols(handle, (uint)protocols);
    }

    /// <summary>
    /// Hand the factory to mount points (transfer-full). Afterwards this handle no longer owns the ref
    /// (<see cref="ReleaseHandle"/> no-op) and callers must not touch <see cref="Raw"/>.
    /// </summary>
    public void ReleaseToMountPoints(RtspMountPointsSafeHandle mounts, string mountPath)
    {
        ArgumentNullException.ThrowIfNull(mounts);
        ArgumentException.ThrowIfNullOrEmpty(mountPath);
        if (IsInvalid) throw new ObjectDisposedException(nameof(RtspMediaFactorySafeHandle));
        GstRtspServerInterop.RtspMountPointsAddFactory(mounts.Raw, mountPath, handle);
        _transferred = true;
    }

    protected override bool ReleaseHandle()
    {
        if (!_transferred && handle != IntPtr.Zero)
        {
            GstRtspServerInterop.GObjectUnref(handle);
        }
        return true;
    }
}

/// <summary>
/// SafeHandle around GIO's <c>GTlsCertificate*</c> (transfer-full); <see cref="ReleaseHandle"/> calls
/// <c>g_object_unref</c>. Built once per <see cref="RtspServerHost"/> bind (boot-only, ADR-0037), lives for the
/// server's lifetime. Uses <see cref="Adopt"/> (not a Create factory) because the cert is created in
/// <see cref="RtspServerHost"/> where the <c>GError**</c> is read + freed — this wrapper only owns the release.
/// </summary>
internal sealed class GTlsCertificateSafeHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public GTlsCertificateSafeHandle() : base(ownsHandle: true)
    {
    }

    /// <summary>Take ownership of an already-created transfer-full <c>GTlsCertificate*</c>. Throws on a NULL pointer (the caller must surface the GError instead).</summary>
    public static GTlsCertificateSafeHandle Adopt(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero)
        {
            throw new InvalidOperationException("tls_cert_load_failed: GTlsCertificate pointer was NULL (cannot adopt).");
        }
        var safe = new GTlsCertificateSafeHandle();
        safe.SetHandle(ptr);
        return safe;
    }

    public IntPtr Raw => handle;

    protected override bool ReleaseHandle()
    {
        if (handle != IntPtr.Zero)
        {
            GstRtspServerInterop.GObjectUnref(handle);
        }
        return true;
    }
}

/// <summary>
/// SafeHandle around <c>GstRTSPAuth*</c> (transfer-full); <see cref="ReleaseHandle"/> calls <c>g_object_unref</c>.
/// The single per-server auth object: it carries the TLS cert (auth-mode NONE — anonymous-over-TLS, TLS ≠ auth,
/// ADR-0037) AND/OR the basic-auth credential (ADR-0071), in any combination of the {none, TLS, basic, basic+TLS}
/// matrix. Since <c>gst_rtsp_server_set_auth</c> is transfer-none (server takes its own ref), this handle keeps its
/// initial ref and must be disposed AFTER the server (server → auth → cert teardown order).
/// </summary>
internal sealed class RtspAuthSafeHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public RtspAuthSafeHandle() : base(ownsHandle: true)
    {
    }

    /// <summary>Construct the underlying auth object and take ownership of its initial reference.</summary>
    public static RtspAuthSafeHandle Create()
    {
        var ptr = GstRtspServerInterop.RtspAuthNew();
        if (ptr == IntPtr.Zero)
        {
            throw new InvalidOperationException("gst_rtsp_auth_new returned NULL.");
        }
        var safe = new RtspAuthSafeHandle();
        safe.SetHandle(ptr);
        return safe;
    }

    public IntPtr Raw => handle;

    protected override bool ReleaseHandle()
    {
        if (handle != IntPtr.Zero)
        {
            GstRtspServerInterop.GObjectUnref(handle);
        }
        return true;
    }
}
