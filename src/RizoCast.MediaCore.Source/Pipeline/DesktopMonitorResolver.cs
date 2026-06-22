using System;
using System.Collections.Generic;
using System.Globalization;
using Gst;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Source;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// Resolves the NATIVE resolution of a desktop monitor for <see cref="SourceType.Desktop"/> capture
/// (ADR-0040). Desktop is captured at the monitor's native width/height — the operator configures only
/// the frame rate — so the producer's <c>video_caps</c> and the RTSP consumer caps both pin that native
/// resolution. Both resolve here keyed by the same <c>monitor-index</c>, so the "one effective format"
/// invariant holds: identical index ⇒ identical WxH, <b>provided the monitor configuration is stable
/// across the two resolve calls</b> (both within one <c>runtime/start</c>). A display hot-plug between
/// the producer build and the RTSP factory mount surfaces as a fail-fast <c>not-negotiated</c> at the
/// inter-channel, never silent corruption.
///
/// <para>
/// The native resolution comes from the <c>Source/Monitor</c> device the d3d11 screen-capture device
/// provider publishes — the same provider backing <c>d3d11screencapturesrc</c>, so the resolved size
/// matches what the element emits. The ordinary capture catalog (<c>GstDeviceEnumerator</c>) filters
/// <c>Video/Source</c> and does NOT surface these monitors — desktop addressing stays index-based.
/// </para>
/// </summary>
internal static class DesktopMonitorResolver
{
    /// <summary>
    /// Build the effective <see cref="VideoFormat"/> for a desktop capture: the monitor's native
    /// width/height (resolved from the <c>Source/Monitor</c> device caps) + the operator-chosen frame
    /// rate + BGRA (the d3d11screencapturesrc native output, normalised downstream by videoconvert).
    /// </summary>
    /// <param name="desktop">Desktop addressing (monitor index + frame rate).</param>
    /// <param name="logger">Diagnostics sink.</param>
    /// <returns>Native-resolution <see cref="VideoFormat"/> for caps building.</returns>
    /// <exception cref="InvalidOperationException">Monitor index out of range / no monitor enumerable — the desktop_capture_unavailable fail-fast surface.</exception>
    public static VideoFormat ResolveNativeFormat(DesktopCaptureConfig desktop, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(desktop);
        ArgumentNullException.ThrowIfNull(logger);

        var (width, height) = ResolveNativeResolution(desktop.MonitorIndex, logger);
        return new VideoFormat
        {
            Width = width,
            Height = height,
            // Whole-fps operator knob → rational num/den. den=1 since the operator picks an integer fps;
            // videorate in the desktop bin enforces it against the monitor's variable native refresh.
            FrameRate = string.Create(CultureInfo.InvariantCulture, $"{desktop.FrameRate}/1"),
            // d3d11screencapturesrc emits BGRA; videoconvert normalises to whatever the encoder wants.
            PixelFormat = "BGRA",
            BitDepth = VideoBitDepth.Eight,
        };
    }

    /// <summary>
    /// Enumerate <c>Source/Monitor</c> devices and return the native pixel width/height of the monitor at
    /// <paramref name="monitorIndex"/>. <c>-1</c> selects the primary monitor (the first enumerated output,
    /// matching d3d11screencapturesrc's <c>-1 = primary</c> default). Throws when no monitor matches —
    /// the fail-fast surface for an out-of-range index or a screen-capture-incapable host.
    /// </summary>
    public static (int Width, int Height) ResolveNativeResolution(int monitorIndex, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);

        // Short-lived monitor with the Source/Monitor + video/x-raw filter — the d3d11 device provider
        // publishes each display output under this class. Own-lifecycle (Start → read Devices → Stop →
        // Dispose) mirrors GstDeviceEnumerator; GStreamer is already initialised (the host is running).
        var monitor = new DeviceMonitor();
        try
        {
            using var caps = Caps.FromString("video/x-raw");
            monitor.AddFilter("Source/Monitor", caps);

            if (!monitor.Start())
            {
                throw new InvalidOperationException(
                    "Desktop capture: GstDeviceMonitor failed to start for Source/Monitor enumeration — d3d11 screen-capture device provider unavailable (gstd3d11.dll missing?). [desktop_capture_unavailable]");
            }

            Device[]? devices;
            try
            {
                devices = monitor.Devices;
            }
            finally
            {
                monitor.Stop();
            }

            // POSITIONAL index: one slot per non-null device (null = caps unreadable). MUST match the
            // picker's EnumerateMonitorsAsync, which assigns its index the same way — otherwise an
            // unreadable-caps device shifts the indices and the picked monitor ≠ the captured one. The
            // slot position is also the d3d11screencapturesrc monitor-index (DXGI output order).
            var resolutions = new List<(int Width, int Height)?>();
            if (devices is not null)
            {
                foreach (var dev in devices)
                {
                    if (dev is null)
                    {
                        continue;
                    }
                    resolutions.Add(TryReadResolution(dev, out var w, out var h) ? (w, h) : null);
                }
            }

            if (resolutions.Count == 0)
            {
                throw new InvalidOperationException(
                    "Desktop capture: no Source/Monitor devices enumerable — cannot resolve native resolution. [desktop_capture_unavailable]");
            }

            // -1 = primary → first enumerated output (DXGI output 0). A concrete index selects that output;
            // out-of-range or an unreadable-caps slot is a fail-fast (operator owns the value, ADR-0010).
            var effectiveIndex = monitorIndex < 0 ? 0 : monitorIndex;
            if (effectiveIndex >= resolutions.Count || resolutions[effectiveIndex] is not { } resolved)
            {
                throw new InvalidOperationException(
                    $"Desktop capture: monitor-index {monitorIndex} not resolvable — {resolutions.Count} monitor(s) enumerable (slot empty or out of range). [desktop_capture_unavailable]");
            }

            var (width, height) = resolved;
            logger.Log(LogLevel.Information, new EventId(5103, "DesktopMonitorResolved"),
                Props(("monitorIndex", monitorIndex), ("width", width), ("height", height), ("monitorCount", resolutions.Count)),
                exception: null,
                (s, _) => $"Desktop monitor resolved · index={s[0].Value} · native={s[1].Value}x{s[2].Value} (of {s[3].Value})");
            return (width, height);
        }
        finally
        {
            // Detach the native ref so the device-provider observers don't outlive this call (mirrors
            // GstDeviceEnumerator — skipping leaks the monitor handle until the next GC).
            monitor.Dispose();
        }
    }

    /// <summary>Read the first fixed width/height from a device's caps structures. Returns false when no
    /// structure carries an integer width+height (e.g. a range-only or malformed caps).</summary>
    private static bool TryReadResolution(Device dev, out int width, out int height)
    {
        width = 0;
        height = 0;
        using var caps = dev.Caps;
        if (caps is null)
        {
            return false;
        }
        var n = caps.Size;
        for (uint i = 0; i < n; i++)
        {
            var structure = caps.GetStructure(i);
            if (structure is null)
            {
                continue;
            }
            // GetInt returns false when the field is absent or not a fixed int (a [min,max] range
            // fails here) — exactly the "skip non-fixed caps" behaviour we want.
            if (structure.GetInt("width", out var w) && structure.GetInt("height", out var h) && w > 0 && h > 0)
            {
                width = w;
                height = h;
                return true;
            }
        }
        return false;
    }

    /// <summary>Structured-logging state builder (key/value pairs) matching the host logging idiom.</summary>
    private static IReadOnlyList<KeyValuePair<string, object?>> Props(params (string Key, object? Value)[] pairs)
    {
        var list = new List<KeyValuePair<string, object?>>(pairs.Length);
        foreach (var (key, value) in pairs)
        {
            list.Add(new KeyValuePair<string, object?>(key, value));
        }
        return list;
    }
}
