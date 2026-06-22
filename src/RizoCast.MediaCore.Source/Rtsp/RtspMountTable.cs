using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Pipeline;
using RizoCast.MediaCore.Source.Rtsp.Native;

namespace RizoCast.MediaCore.Source.Rtsp;

/// <summary>
/// Managed model of the RTSP server's mounted-factory table — multi-mount, one factory PER virtual device at
/// <c>/devices/&lt;name&gt;</c> (<see href="../../../docs/adr/0044-multi-mount-rtsp-virtual-devices.md">ADR-0044</see> §1).
/// Owns the managed side of each mount: the factory reference (until transferred into mount-points), the
/// per-mount signal delegates, and the per-media <see cref="DeviceMediaBinding"/>s.
///
/// <para>
/// <b>Why the delegates live here.</b> gst-rtsp-server invokes the callbacks from native code; without a managed
/// reference the GC could finalise a delegate while the native factory still holds its function pointer (ADR-0028
/// finalizer-collects-a-live-delegate bug class). Each <see cref="MountEntry"/> roots its delegates until its
/// factory is removed from mount-points.
/// </para>
/// </summary>
internal sealed class RtspMountTable
{
    /// <summary>Mount path → entry. Concurrent because lookups run on gst-rtsp-server callback threads while
    /// mutations run on the GLib loop thread (ADR-0044 §1).</summary>
    private readonly ConcurrentDictionary<string, MountEntry> _byPath = new(StringComparer.Ordinal);

    /// <summary>Snapshot of all current entries (for teardown iteration / recycle diffing).</summary>
    public IReadOnlyCollection<MountEntry> Entries => (IReadOnlyCollection<MountEntry>)_byPath.Values;

    /// <summary>The device mount path <c>/&lt;prefix&gt;/&lt;name&gt;/&lt;suffix&gt;</c> (ADR-0044 §1; default prefix
    /// <c>devices</c>). Delegates to <see cref="VirtualDevice.MountPath"/> so the Source mount and the
    /// <c>GET /api/devices</c> DTO stay in lockstep.</summary>
    public static string MountPathFor(VirtualDevice device) => device.MountPath();

    /// <summary>True if a factory is already mounted at <paramref name="mountPath"/> (duplicate-name → <c>device_mount_conflict</c>).</summary>
    public bool Contains(string mountPath) => _byPath.ContainsKey(mountPath);

    /// <summary>Add a freshly-mounted entry. Caller has already created+added the factory to mount-points.</summary>
    public void Add(MountEntry entry) => _byPath[entry.MountPath] = entry;

    /// <summary>Look up the entry that owns a given factory pointer (media-configure/unprepared callbacks carry the factory*).</summary>
    public MountEntry? FindByFactory(IntPtr factoryPtr)
    {
        foreach (var e in _byPath.Values)
        {
            if (e.FactoryPtr == factoryPtr)
            {
                return e;
            }
        }
        return null;
    }

    /// <summary>Look up the entry that owns a given media pointer (unprepared carries the media*, not the factory*).</summary>
    public MountEntry? FindByMedia(IntPtr mediaPtr)
    {
        foreach (var e in _byPath.Values)
        {
            if (e.HasMedia(mediaPtr))
            {
                return e;
            }
        }
        return null;
    }

    /// <summary>Remove + return the entry at <paramref name="mountPath"/> (per-device recycle / teardown). Null if absent.</summary>
    public MountEntry? Remove(string mountPath)
    {
        _byPath.TryRemove(mountPath, out var entry);
        return entry;
    }

    /// <summary>Drop every entry (full teardown) — returns the removed entries so the caller unmounts each factory.</summary>
    public IReadOnlyList<MountEntry> Clear()
    {
        var all = new List<MountEntry>(_byPath.Values);
        _byPath.Clear();
        return all;
    }
}

/// <summary>
/// One mounted virtual-device factory (ADR-0044 §1). Carries the native factory pointer (kept only to match
/// callbacks back to this entry; ownership is in mount-points), the GC-rooted per-mount signal + bus-watch
/// delegates, and the per-media <see cref="DeviceMediaBinding"/>s (normally one media, but a recycle can briefly overlap two).
/// </summary>
internal sealed class MountEntry
{
    /// <param name="mountPath">The <c>/devices/&lt;name&gt;</c> path this factory is mounted at.</param>
    /// <param name="device">The device this mount serves (recycle diffing + media binding construction).</param>
    /// <param name="factoryPtr">Raw <c>GstRTSPMediaFactory*</c> — used ONLY to match media-configure/unprepared callbacks back to this entry (ownership is in mount-points).</param>
    /// <param name="mediaConfigureDelegate">GC-rooted <c>media-configure</c> handler (charter §GC-root delegates per mount).</param>
    /// <param name="mediaUnpreparedDelegate">GC-rooted <c>unprepared</c> handler (rooted at first media-configure; null until then).</param>
    public MountEntry(
        string mountPath,
        VirtualDevice device,
        IntPtr factoryPtr,
        GstRtspServerInterop.MediaConfigureHandler mediaConfigureDelegate)
    {
        MountPath = mountPath;
        Device = device;
        FactoryPtr = factoryPtr;
        MediaConfigureDelegate = mediaConfigureDelegate;
    }

    /// <summary>The <c>/devices/&lt;name&gt;</c> mount path (table key).</summary>
    public string MountPath { get; }

    /// <summary>The device this mount composites (recycle compares by name + content).</summary>
    public VirtualDevice Device { get; }

    /// <summary>Raw factory pointer for callback→entry matching. NOT an owning reference (mount-points owns it).</summary>
    public IntPtr FactoryPtr { get; }

    /// <summary>GC root for the factory's <c>media-configure</c> signal delegate (charter §GC-root delegates per mount).</summary>
    public GstRtspServerInterop.MediaConfigureHandler MediaConfigureDelegate { get; }

    /// <summary>GC root for each media's <c>unprepared</c> + <c>prepared</c> signal delegates (same shape; one of each per constructed media). Rooted until the entry is dropped.</summary>
    public List<GstRtspServerInterop.MediaUnpreparedHandler> UnpreparedDelegates { get; } = new();

    /// <summary>GC root for each media's <c>target-state</c> signal delegate (pre-NULL bridge quiesce, W10.9 I3). Rooted until the entry is dropped.</summary>
    public List<GstRtspServerInterop.MediaTargetStateHandler> TargetStateDelegates { get; } = new();

    /// <summary>GC roots for each media's bus-watch delegate (same finalizer-race rationale as ADR-0028; one per constructed media).</summary>
    public List<GstRtspServerInterop.BusFunc> BusWatchDelegates { get; } = new();

    /// <summary>Per-constructed-media managed wiring (appsrc registration + source acquires). Keyed by media pointer so unprepared can match the right binding.</summary>
    private readonly ConcurrentDictionary<IntPtr, DeviceMediaBinding> _bindingsByMedia = new();

    /// <summary>Record the binding for a freshly-configured media so unprepared can release it.</summary>
    public void AddBinding(IntPtr mediaPtr, DeviceMediaBinding binding) => _bindingsByMedia[mediaPtr] = binding;

    /// <summary>Remove + return the binding for a media (unprepared / teardown). Null if absent (double-fire tolerated).</summary>
    public DeviceMediaBinding? RemoveBinding(IntPtr mediaPtr)
    {
        _bindingsByMedia.TryRemove(mediaPtr, out var binding);
        return binding;
    }

    /// <summary>Non-removing binding lookup (the media <c>prepared</c> hook attaches the level tap to a binding that must stay registered). Null if absent.</summary>
    public DeviceMediaBinding? TryGetBinding(IntPtr mediaPtr)
    {
        _bindingsByMedia.TryGetValue(mediaPtr, out var binding);
        return binding;
    }

    /// <summary>True if this entry owns a binding for <paramref name="mediaPtr"/> (callback→entry matching by media).</summary>
    public bool HasMedia(IntPtr mediaPtr) => _bindingsByMedia.ContainsKey(mediaPtr);

    /// <summary>All current bindings (full teardown of the entry releases each).</summary>
    public IReadOnlyCollection<DeviceMediaBinding> Bindings => (IReadOnlyCollection<DeviceMediaBinding>)_bindingsByMedia.Values;

    /// <summary>Drop all binding references (teardown). Caller releases them first.</summary>
    public void ClearBindings() => _bindingsByMedia.Clear();
}
