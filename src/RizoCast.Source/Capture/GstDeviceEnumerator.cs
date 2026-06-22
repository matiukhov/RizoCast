using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Source;

namespace RizoCast.Source.Capture;

/// <summary>
/// <see cref="IDeviceEnumerator"/> backed by <c>Gst.DeviceMonitor</c>. Runs inside a
/// <see cref="Task.Run(Action)"/> so the native bus walk (start → <c>get_Devices</c> → stop)
/// doesn't block the caller's async context. Lists devices with their structured
/// <c>discoveryFields</c> only — never calls <c>gst_device_create_element</c>, which would
/// open hardware and break the "no open on passive calls" invariant.
///
/// <para>
/// Driver classification (<see cref="VideoDeviceKind"/>, <see cref="AudioDeviceKind"/>)
/// derives from <c>device.api</c> since <c>GstDevice.DeviceClass</c> reports only the
/// hierarchical category (<c>"Video/Source"</c>), not the provider. Exception: the directshow
/// video provider doesn't publish <c>device.api</c>, so any Video/Source lacking it is
/// classified <see cref="VideoDeviceKind.DirectShow"/> (legacy ksvideosrc/winks excluded from
/// the bundle). Audio devices without <c>device.api</c> are dropped — the audio API set is
/// closed to wasapi2/asio/decklink and unknown providers must not leak in (CLAUDE.md forbids
/// guessing the driver from device names).
/// </para>
/// </summary>
internal sealed class GstDeviceEnumerator : IDeviceEnumerator
{
    // Event IDs follow the 4xxx range owned by hardware detection (see HardwareDetectionService).
    private static readonly EventId EnumStartedEvent = new(4100, "Enumerate-start");
    private static readonly EventId EnumFinishedEvent = new(4101, "Enumerate-finished");
    private static readonly EventId DeviceSkippedEvent = new(4102, "Device-skipped");
    // 4103: device-provider factories the registry exposes. Diagnostic — empty list is the
    // smoking gun for "plugin not loaded" (e.g. gstdirectshow.dll missing from runtime).
    private static readonly EventId ProvidersListedEvent = new(4103, "Providers-listed");
    // 4104: same-display-name duplicate dropped from the synthesised directshow bucket.
    private static readonly EventId DuplicateDroppedEvent = new(4104, "Duplicate-dropped");
    // 4105: per-kind device counts after classification. Pinpoints provider "returns zero"
    // cases (plugin loaded but enumeration empty) without reading the catalog JSON.
    private static readonly EventId CountsByKindEvent = new(4105, "Counts-by-kind");
    // 4106/4107: live desktop-monitor enumeration (ADR-0040, GET /api/capture/monitors);
    // off the live endpoint, not the persisted hardware-map detection pass.
    private static readonly EventId MonitorsEnumStartedEvent = new(4106, "Monitors-enumerate-start");
    private static readonly EventId MonitorsEnumFinishedEvent = new(4107, "Monitors-enumerate-finished");

    private readonly ILogger<GstDeviceEnumerator> _logger;

    public GstDeviceEnumerator(ILogger<GstDeviceEnumerator> logger)
    {
        _logger = logger;
    }

    public Task<(CaptureCatalogVideo Video, CaptureCatalogAudio Audio)> EnumerateAsync(CancellationToken cancellationToken)
    {
        // Off-thread: the native start/stop walk briefly holds the GLib main loop, and
        // blocking an ASP.NET request thread would starve the host. The task owns the
        // monitor lifecycle — no fields leak past it.
        return Task.Run(() =>
        {
            GstRuntime.EnsureInitialized(_logger);
            cancellationToken.ThrowIfCancellationRequested();

            _logger.Log(LogLevel.Information, EnumStartedEvent,
                Array.Empty<KeyValuePair<string, object?>>(), exception: null,
                (_, _) => "Device enumeration starting");

            // Log the active device-provider factory set BEFORE opening the monitor, so
            // "device X missing" diagnostics can tell a provider that failed to load
            // (DLL/dependency/signature) from one that found no devices. The list comes from
            // the registry (gst_init() walking GST_PLUGIN_PATH); an empty/short list points at
            // the bundled runtime layout, not hardware.
            LogActiveDeviceProviders();

            var monitor = new Gst.DeviceMonitor();
            try
            {
                // Raw-only caps (Video/Source+video/x-raw, Audio/Source+audio/x-raw) keep
                // encoded-only providers (e.g. decklink HDMI in compressed mode) out of the
                // catalog; the source side always negotiates uncompressed video and PCM audio.
                using var videoCaps = Gst.Caps.FromString("video/x-raw");
                using var audioCaps = Gst.Caps.FromString("audio/x-raw");
                monitor.AddFilter("Video/Source", videoCaps);
                monitor.AddFilter("Audio/Source", audioCaps);

                if (!monitor.Start())
                {
                    // Monitor start failure = GStreamer can't reach any device provider
                    // (no mediafoundation/wasapi2 plugin loaded). Typed failure so the
                    // orchestrator maps it to `hardware_detection_failed`, not empty catalog.
                    throw new HardwareDetectionFailedException("GstDeviceMonitor failed to start.");
                }

                Gst.Device[]? rawDevices;
                try
                {
                    rawDevices = monitor.Devices;
                }
                finally
                {
                    monitor.Stop();
                }

                cancellationToken.ThrowIfCancellationRequested();

                var video = new List<VideoDevice>();
                var audio = new List<AudioDevice>();

                if (rawDevices is not null)
                {
                    // Bucket by media class first so the deterministic-ID indexer is scoped
                    // per (kind, channel) pair — otherwise indices drift across video/audio churn.
                    var videoBucket = new List<(Gst.Device Dev, string Api, IReadOnlyDictionary<string, string> Fields)>();
                    var audioBucket = new List<(Gst.Device Dev, string Api, IReadOnlyDictionary<string, string> Fields)>();
                    foreach (var dev in rawDevices)
                    {
                        if (dev is null)
                        {
                            continue;
                        }

                        var fields = ExtractDiscoveryFields(dev);
                        var cls = dev.DeviceClass ?? string.Empty;
                        // Providers aren't consistent about DeviceClass ordering: modern plugins
                        // emit `Video/Source`/`Audio/Source`, some Windows providers reverse it
                        // (`Source/Video`), decklink appends `/Hardware`. So the kind check is
                        // loose (any "Video"/"Audio" token) and `/Sink` is excluded separately —
                        // that's the real discriminant. A bare Contains("Audio") matched both
                        // mics and render endpoints (Audio/Sink), leaking wasapi2 speakers into
                        // the capture bucket; the loopback guard below only catches the second
                        // `wasapi2.device.loopback=TRUE` emission, not the primary Audio/Sink.
                        var isSink = cls.Contains("/Sink", StringComparison.OrdinalIgnoreCase);
                        var isVideo = !isSink && cls.Contains("Video", StringComparison.OrdinalIgnoreCase);
                        var isAudio = !isSink && cls.Contains("Audio", StringComparison.OrdinalIgnoreCase);

                        // `device.api` is the canonical provider key. wasapi2/mediafoundation/
                        // asio set it; dshow, decklink, and (excluded) ksvideosrc do NOT, so we
                        // synthesise an api string off other signals to avoid losing the device:
                        //   1. decklink hard-codes class `Video/Source/Hardware` or
                        //      `Audio/Source/Hardware`. No other bundled provider uses `/Hardware`,
                        //      so it's the reliable decklink discriminator. Checked BEFORE the
                        //      directshow fallback, else decklink-native SDI capture gets bucketed
                        //      as generic DShow and the catalog loses the kind.
                        //   2. After the decklink check, any Video/Source without api → `directshow`
                        //      (dshowvideosrc, which publishes no api). ksvideosrc/winks would land
                        //      here too but is excluded from the bundle.
                        // Audio/Source without device.api and without `/Hardware` is skipped: the
                        // audio API set is closed to wasapi2/asio/decklink and unknown providers
                        // (legacy wasapi/directsoundsrc) must not leak in.
                        if (!fields.TryGetValue("device.api", out var api) || string.IsNullOrEmpty(api))
                        {
                            if (cls.Contains("/Hardware", StringComparison.OrdinalIgnoreCase))
                            {
                                api = "decklink";
                            }
                            else if (isVideo)
                            {
                                api = "directshow";
                            }
                            else
                            {
                                _logger.Log(LogLevel.Debug, DeviceSkippedEvent,
                                    Props(("displayName", dev.DisplayName ?? string.Empty), ("reason", "missing-device-api")),
                                    exception: null,
                                    (s, _) => $"Skipping device '{s[0].Value}': no device.api property");
                                continue;
                            }
                        }

                        // wasapi2 exposes every render endpoint twice: as Audio/Sink and as
                        // Audio/Source tagged `wasapi2.device.loopback=TRUE` for loopback
                        // recording. The class filter can't suppress the loopback variant (it
                        // IS an Audio/Source), so read the boolean off Properties. GetBoolean
                        // returns false when absent/non-bool, mapping real capture endpoints
                        // ("no field") to the keep path without an extra HasField probe.
                        // Render endpoints never leak into the mic list (ADR-0017).
                        if (isAudio && string.Equals(api, "wasapi2", StringComparison.Ordinal))
                        {
                            var rawProps = dev.Properties;
                            if (rawProps is not null
                                && rawProps.GetBoolean("wasapi2.device.loopback", out var isLoopback)
                                && isLoopback)
                            {
                                _logger.Log(LogLevel.Debug, DeviceSkippedEvent,
                                    Props(("displayName", dev.DisplayName ?? string.Empty), ("reason", "wasapi2-loopback")),
                                    exception: null,
                                    (s, _) => $"Skipping wasapi2 loopback (render-as-source) device '{s[0].Value}'");
                                continue;
                            }
                        }

                        if (isVideo)
                        {
                            videoBucket.Add((dev, api, fields));
                        }
                        else if (isAudio)
                        {
                            audioBucket.Add((dev, api, fields));
                        }
                        // Hybrid devices (e.g. decklink video + audio) arrive as two separate
                        // Gst.Device instances — no manual splitting needed.
                    }

                    // Dedup the synthesised directshow bucket by display name: dshowvideosrc
                    // publishes no discriminating property, and GstDeviceMonitor sometimes
                    // surfaces a paired "empty properties" copy of a device. The device.api
                    // filter that dropped those for other providers doesn't apply in the
                    // directshow fallback, so dedup here — keep the entry whose Caps carry
                    // video/x-raw, drop the empty-caps copy. Before sort so the surviving
                    // index sequence stays gap-free.
                    videoBucket = DedupDirectShowFallback(videoBucket);

                    // Emit both buckets sorted alphabetically by displayName (invariant culture, so mixed
                    // Latin/Cyrillic interleaves as operators expect) — this sort sets the OPERATOR-FACING
                    // order. The per-kind index it assigns is now only the FALLBACK id segment for drivers
                    // without a stable string handle (ds/dlb); mf/wasapi2/asio derive the id from their
                    // hardware handle instead (ADR-0070, see VideoIdHandle/AudioIdHandle). No "Default"-first pinning: matching
                    // the literal "Default" is locale-dependent and conflates a real "Default Mic"
                    // with the synthetic system-default endpoint, so plain alphabetical is honest.
                    foreach (var mapped in EmitSortedPerKind(videoBucket, TryMapVideoDevice))
                    {
                        video.Add(mapped);
                    }
                    foreach (var mapped in EmitSortedPerKind(audioBucket, TryMapAudioDevice))
                    {
                        audio.Add(mapped);
                    }

                    // Diagnostic count by kind — pinpoints provider empty-returns (plugin
                    // loaded per event 4103 but enumerates zero, shown as `directShow=0`).
                    // Counted from the buckets BEFORE map failures so unknown-api skips show too.
                    LogCountsByKind("video", videoBucket);
                    LogCountsByKind("audio", audioBucket);
                }

                _logger.Log(LogLevel.Information, EnumFinishedEvent,
                    Props(("videoCount", video.Count), ("audioCount", audio.Count)),
                    exception: null,
                    (s, _) => $"Device enumeration finished · video={s[0].Value} · audio={s[1].Value}");

                return (
                    new CaptureCatalogVideo { Devices = video },
                    new CaptureCatalogAudio { Devices = audio });
            }
            finally
            {
                // Detach the native ref now; skipping leaks the monitor handle until GC and
                // keeps the device-provider observers alive.
                monitor.Dispose();
            }
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<CaptureCatalogMonitors> EnumerateMonitorsAsync(CancellationToken cancellationToken)
    {
        // Off-thread, same reason as EnumerateAsync (native Start/Stop briefly holds the GLib loop).
        return Task.Run(() =>
        {
            GstRuntime.EnsureInitialized(_logger);
            cancellationToken.ThrowIfCancellationRequested();

            _logger.Log(LogLevel.Information, MonitorsEnumStartedEvent,
                Array.Empty<KeyValuePair<string, object?>>(), exception: null,
                (_, _) => "Desktop monitor enumeration starting");

            var monitor = new Gst.DeviceMonitor();
            try
            {
                // d3d11screencapturedeviceprovider publishes displays as `Source/Monitor`
                // devices with video/x-raw caps (ADR-0040); same raw-caps discipline as
                // EnumerateAsync.
                using var monitorCaps = Gst.Caps.FromString("video/x-raw");
                monitor.AddFilter("Source/Monitor", monitorCaps);

                var monitors = new List<DesktopMonitor>();

                // Monitor-start failure is non-fatal for this LIVE endpoint: the caller returns
                // an empty list (not 500), so a box without the d3d11 provider shows "no monitors".
                if (monitor.Start())
                {
                    Gst.Device[]? rawDevices;
                    try
                    {
                        rawDevices = monitor.Devices;
                    }
                    finally
                    {
                        monitor.Stop();
                    }

                    cancellationToken.ThrowIfCancellationRequested();

                    if (rawDevices is not null)
                    {
                        // Index = enumeration position = d3d11screencapturesrc monitor-index
                        // (ADR-0040); the provider's order is stable, so this is what
                        // capture.video.desktop.monitorIndex stores.
                        var index = 0;
                        foreach (var dev in rawDevices)
                        {
                            if (dev is null)
                            {
                                continue;
                            }
                            monitors.Add(MapMonitor(dev, index));
                            index++;
                        }
                    }
                }

                _logger.Log(LogLevel.Information, MonitorsEnumFinishedEvent,
                    Props(("monitorCount", monitors.Count)),
                    exception: null,
                    (s, _) => $"Desktop monitor enumeration finished · monitors={s[0].Value}");

                return new CaptureCatalogMonitors { Devices = monitors };
            }
            finally
            {
                // Detach the native monitor ref now (else device-provider observers stay alive).
                monitor.Dispose();
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Map one <c>Source/Monitor</c> device to a <see cref="DesktopMonitor"/> (ADR-0040). Native
    /// pixel size comes from device caps (fixed int width/height); spatial/identity fields
    /// (<c>device.primary</c>, <c>display.coordinates.left/top</c>, <c>device.adapter.description</c>)
    /// are read with typed <c>Gst.Structure</c> accessors since they're not strings and thus not
    /// captured by <see cref="ExtractDiscoveryFields"/>.
    /// </summary>
    private static DesktopMonitor MapMonitor(Gst.Device device, int index)
    {
        var (width, height) = ReadMonitorCapsSize(device);

        var props = device.Properties;

        // GetInt/GetBoolean leave the out param 0/false when absent, mapping the missing-field
        // case to the safe default (0 coordinate, non-primary) without a HasField probe.
        var x = 0;
        var y = 0;
        var primary = false;
        var adapter = string.Empty;
        if (props is not null)
        {
            props.GetInt("display.coordinates.left", out x);
            props.GetInt("display.coordinates.top", out y);
            props.GetBoolean("device.primary", out primary);
            adapter = props.GetString("device.adapter.description") ?? string.Empty;
        }

        // DisplayName fallback: GstDevice name → `device.name` (\\.\DISPLAYn) → synthetic
        // "Monitor N" so the picker always has a label.
        var displayName = device.DisplayName;
        if (string.IsNullOrEmpty(displayName))
        {
            displayName = props?.GetString("device.name");
        }
        if (string.IsNullOrEmpty(displayName))
        {
            displayName = $"Monitor {index}";
        }

        return new DesktopMonitor
        {
            Index = index,
            DisplayName = displayName,
            Width = width,
            Height = height,
            X = x,
            Y = y,
            Primary = primary,
            AdapterDescription = adapter,
        };
    }

    /// <summary>
    /// Read native (width, height) from the first fixated <c>video/x-raw</c> structure of a
    /// monitor's caps. Returns (0, 0) if none carries fixed dimensions; never calls
    /// <c>gst_device_create_element</c>, so no display surface is opened.
    /// </summary>
    private static (int Width, int Height) ReadMonitorCapsSize(Gst.Device device)
    {
        using var caps = device.Caps;
        if (caps is null || caps.Size == 0)
        {
            return (0, 0);
        }
        for (uint i = 0; i < caps.Size; i++)
        {
            var s = caps[i];
            if (s is null)
            {
                continue;
            }
            // Want only the structure where width/height fixate to a single int.
            if (s.GetInt("width", out var width) && width > 0
                && s.GetInt("height", out var height) && height > 0)
            {
                return (width, height);
            }
        }
        return (0, 0);
    }

    /// <summary>
    /// Sort the bucket alphabetically by displayName (invariant, case-insensitive — interleaves
    /// mixed Latin/Cyrillic as operators expect, unlike Ordinal), then assign a per-kind running
    /// index. Returns devices in the same A→Z order.
    /// </summary>
    /// <remarks>
    /// The index is the operator-facing order AND the FALLBACK id segment for drivers without a stable
    /// string handle (directshow/decklink); mf/wasapi2/asio derive their id from the hardware handle
    /// (ADR-0070). Per-kind so <c>ds:video:0</c> and <c>dlb:video:0</c> can coexist.
    /// </remarks>
    private static IEnumerable<TDevice> EmitSortedPerKind<TDevice>(
        IReadOnlyList<(Gst.Device Dev, string Api, IReadOnlyDictionary<string, string> Fields)> bucket,
        Func<Gst.Device, string, IReadOnlyDictionary<string, string>, int, TDevice?> mapper)
        where TDevice : class
    {
        // Per-kind counter keyed on the api string (classification happens later via the
        // mapper, so the enum kind isn't available here; the api string is the stable bucket key).
        var perKindIndex = new Dictionary<string, int>(StringComparer.Ordinal);

        // Invariant case-insensitive sort interleaves Cyrillic with Latin (catalog requirement);
        // ordinal tiebreaker keeps casing/collation ties deterministic across runs.
        var sorted = bucket
            .OrderBy(b => b.Dev.DisplayName ?? string.Empty, StringComparer.InvariantCultureIgnoreCase)
            .ThenBy(b => b.Dev.DisplayName ?? string.Empty, StringComparer.Ordinal);

        foreach (var (dev, api, fields) in sorted)
        {
            perKindIndex.TryGetValue(api, out var idx);
            perKindIndex[api] = idx + 1;
            var mapped = mapper(dev, api, fields, idx);
            if (mapped is not null)
            {
                yield return mapped;
            }
        }
    }

    /// <summary>
    /// Emit one Information event per channel with per-api-bucket device counts, so a
    /// <c>directshow=0</c> next to a loaded <c>dshowdeviceprovider</c> (event 4103) shows the
    /// plugin enumerated nothing without diffing catalog JSONs.
    /// </summary>
    private void LogCountsByKind(
        string channel,
        IReadOnlyList<(Gst.Device Dev, string Api, IReadOnlyDictionary<string, string> Fields)> bucket)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in bucket)
        {
            counts.TryGetValue(entry.Api, out var c);
            counts[entry.Api] = c + 1;
        }
        // Stable ordering for log readability: alphabetical by api name.
        var rendered = string.Join(",",
            counts
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => $"{kv.Key}={kv.Value}"));
        _logger.Log(LogLevel.Information, CountsByKindEvent,
            Props(("channel", channel), ("total", bucket.Count), ("counts", rendered)),
            exception: null,
            (s, _) => $"Device counts ({s[0].Value}, total={s[1].Value}): {s[2].Value}");
    }

    /// <summary>
    /// Log every device-provider factory the registry knows. Makes upstream failures obvious
    /// (no decklinkdeviceprovider → gstdecklink.dll missing) from one line, no external
    /// <c>gst-device-monitor-1.0</c> session needed.
    /// </summary>
    /// <remarks><see cref="Gst.Rank.None"/> (0) as minimum includes every factory regardless of priority — diagnostic, not selection.</remarks>
    private void LogActiveDeviceProviders()
    {
        try
        {
            var factories = Gst.DeviceProviderFactory.ListGetDeviceProviders(Gst.Rank.None);
            // Materialise to names immediately so we don't hold the GList (its objects own
            // native refs) across the log call.
            var names = factories is null
                ? Array.Empty<string>()
                : factories
                    .Where(f => f is not null)
                    .Select(f => f.Name ?? string.Empty)
                    .Where(n => !string.IsNullOrEmpty(n))
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .ToArray();

            _logger.Log(LogLevel.Information, ProvidersListedEvent,
                Props(("count", names.Length), ("providers", string.Join(",", names))),
                exception: null,
                (s, _) => $"Device providers registered ({s[0].Value}): {s[1].Value}");
        }
        catch (Exception ex)
        {
            // Diagnostic-only: a failure here must not stop primary enumeration; logged at Warning.
            _logger.Log(LogLevel.Warning, ProvidersListedEvent,
                Props(("error", ex.Message)),
                exception: ex,
                (s, _) => $"Failed to list device providers (diagnostic only): {s[0].Value}");
        }
    }

    /// <summary>
    /// In the synthesised <c>directshow</c> bucket, drop entries that duplicate another's
    /// display name and have empty caps — GstDeviceMonitor occasionally surfaces a paired
    /// "empty properties" copy. Other apis (mediafoundation/wasapi2/decklink) are untouched
    /// (genuine identity fields, no collisions). Original order is preserved for the downstream sort.
    /// </summary>
    private List<(Gst.Device Dev, string Api, IReadOnlyDictionary<string, string> Fields)> DedupDirectShowFallback(
        List<(Gst.Device Dev, string Api, IReadOnlyDictionary<string, string> Fields)> bucket)
    {
        // Group by display name only for the synthetic "directshow" api; others untouched.
        // Ordinal comparison so case-only differences stay distinct (likely different devices).
        var dshowGroups = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < bucket.Count; i++)
        {
            var entry = bucket[i];
            if (!string.Equals(entry.Api, "directshow", StringComparison.Ordinal))
            {
                continue;
            }
            var name = entry.Dev.DisplayName ?? string.Empty;
            if (!dshowGroups.TryGetValue(name, out var indices))
            {
                indices = new List<int>(2);
                dshowGroups[name] = indices;
            }
            indices.Add(i);
        }

        var drop = new HashSet<int>();
        foreach (var (name, indices) in dshowGroups)
        {
            if (indices.Count <= 1)
            {
                continue;
            }

            // Survivor = largest Caps.Size (most formats published); ties → first wins.
            // Caps.Size is a cheap query on materialised GstCaps; no element/hardware open.
            var bestIdx = indices[0];
            var bestSize = CapsSize(bucket[bestIdx].Dev);
            for (var k = 1; k < indices.Count; k++)
            {
                var idx = indices[k];
                var size = CapsSize(bucket[idx].Dev);
                if (size > bestSize)
                {
                    bestSize = size;
                    bestIdx = idx;
                }
            }

            foreach (var idx in indices)
            {
                if (idx == bestIdx)
                {
                    continue;
                }
                drop.Add(idx);
                _logger.Log(LogLevel.Debug, DuplicateDroppedEvent,
                    Props(("displayName", name), ("survivingCapsSize", bestSize), ("droppedCapsSize", CapsSize(bucket[idx].Dev))),
                    exception: null,
                    (s, _) => $"Dropped directshow duplicate '{s[0].Value}' (survivor caps={s[1].Value}, dropped caps={s[2].Value})");
            }
        }

        if (drop.Count == 0)
        {
            return bucket;
        }

        var kept = new List<(Gst.Device, string, IReadOnlyDictionary<string, string>)>(bucket.Count - drop.Count);
        for (var i = 0; i < bucket.Count; i++)
        {
            if (drop.Contains(i))
            {
                continue;
            }
            kept.Add(bucket[i]);
        }
        return kept;
    }

    /// <summary>
    /// Cheap caps-structure count for <see cref="DedupDirectShowFallback"/>. Returns 0 for
    /// null/empty caps (the duplicate-emission copies). Never calls
    /// <c>gst_device_create_element</c>, so no hardware is opened.
    /// </summary>
    private static uint CapsSize(Gst.Device device)
    {
        using var caps = device.Caps;
        return caps?.Size ?? 0u;
    }

    /// <summary>
    /// Snapshot every string-valued field on the device's <c>Properties</c>. Non-string fields
    /// are dropped (not load-bearing; keeping them would force a polymorphic DTO).
    /// <c>device.api</c> is always a string and preserved — the caller classifies on it.
    /// </summary>
    private static IReadOnlyDictionary<string, string> ExtractDiscoveryFields(Gst.Device device)
    {
        var props = device.Properties;
        if (props is null)
        {
            return new Dictionary<string, string>(0);
        }

        var n = props.NFields();
        var result = new Dictionary<string, string>(capacity: n, StringComparer.Ordinal);
        for (uint i = 0; i < n; i++)
        {
            var fieldName = props.NthFieldName(i);
            if (string.IsNullOrEmpty(fieldName))
            {
                continue;
            }
            // GetString returns null for non-string fields → "copy string fields only".
            var value = props.GetString(fieldName);
            if (!string.IsNullOrEmpty(value))
            {
                result[fieldName] = value;
            }
        }
        return result;
    }

    private VideoDevice? TryMapVideoDevice(
        Gst.Device device,
        string api,
        IReadOnlyDictionary<string, string> fields,
        int index)
    {
        var (kind, prefix) = ClassifyVideoApi(api);
        if (kind is null || prefix is null)
        {
            _logger.Log(LogLevel.Warning, DeviceSkippedEvent,
                Props(("displayName", device.DisplayName ?? string.Empty), ("api", api), ("reason", "unknown-video-api")),
                exception: null,
                (s, _) => $"Skipping video device '{s[0].Value}': unknown device.api '{s[1].Value}'");
            return null;
        }

        // ID = the device's STABLE hardware handle, NOT a positional index (ADR-0070): for
        // mediafoundation the unique `device.path` (USB/COM activate path), so the same physical
        // device keeps the same id across detection runs regardless of what other devices come/go.
        // directshow/decklink have no stable string handle → fall back to the per-kind slot index
        // (their native numeric addressing; documented limitation).
        var id = $"{prefix}:video:{VideoIdHandle(api, fields, index)}";

        return new VideoDevice
        {
            Id = id,
            Kind = kind.Value,
            DisplayName = device.DisplayName ?? string.Empty,
            DiscoveryFields = fields,
            Formats = ExtractVideoFormats(device),
        };
    }

    private AudioDevice? TryMapAudioDevice(
        Gst.Device device,
        string api,
        IReadOnlyDictionary<string, string> fields,
        int index)
    {
        var (kind, prefix) = ClassifyAudioApi(api);
        if (kind is null || prefix is null)
        {
            _logger.Log(LogLevel.Warning, DeviceSkippedEvent,
                Props(("displayName", device.DisplayName ?? string.Empty), ("api", api), ("reason", "unknown-audio-api")),
                exception: null,
                (s, _) => $"Skipping audio device '{s[0].Value}': unknown device.api '{s[1].Value}'");
            return null;
        }

        // `audio:in` infix marks an input device; the trailing segment is the STABLE hardware handle
        // (ADR-0070), NOT a positional index: the concrete WASAPI endpoint id for wasapi2, the ASIO
        // device.id for asio. decklink audio has no stable string handle → per-kind slot index.
        var id = $"{prefix}:audio:in:{AudioIdHandle(api, fields, index)}";

        return new AudioDevice
        {
            Id = id,
            Kind = kind.Value,
            DisplayName = device.DisplayName ?? string.Empty,
            DiscoveryFields = fields,
            Formats = ExtractAudioFormats(device),
        };
    }

    private static (VideoDeviceKind? Kind, string? IdPrefix) ClassifyVideoApi(string api) => api switch
    {
        // `device.api` strings come straight from the GStreamer device providers.
        "mediafoundation" => (VideoDeviceKind.MediaFoundation, "mf"),
        "directshow" => (VideoDeviceKind.DirectShow, "ds"),
        "decklink" => (VideoDeviceKind.Decklink, "dlb"),
        _ => (null, null),
    };

    private static (AudioDeviceKind? Kind, string? IdPrefix) ClassifyAudioApi(string api) => api switch
    {
        // Legacy `wasapi` is intentionally excluded; only `wasapi2` is pinned.
        "wasapi2" => (AudioDeviceKind.Wasapi2, "wasapi2"),
        "asio" => (AudioDeviceKind.Asio, "asio"),
        "decklink" => (AudioDeviceKind.Decklink, "dlb"),
        _ => (null, null),
    };

    /// <summary>
    /// The trailing id segment for a VIDEO device (ADR-0070): the device's STABLE hardware handle,
    /// used verbatim as the capture element's targeting property by <c>CaptureSourceFactory.ResolveVideoElement</c>
    /// (so a source binds 100% to its hardware, independent of detection order). mediafoundation →
    /// the unique <c>device.path</c>; directshow/decklink have no stable string handle, so they keep
    /// the per-kind slot index (their native numeric addressing — see ADR-0070 §known limitation).
    /// </summary>
    private static string VideoIdHandle(string api, IReadOnlyDictionary<string, string> fields, int index) => api switch
    {
        "mediafoundation" => NonEmptyField(fields, "device.path") ?? index.ToString(CultureInfo.InvariantCulture),
        _ => index.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// Audio counterpart of <see cref="VideoIdHandle"/> (ADR-0070). wasapi2 → the CONCRETE endpoint id
    /// (<c>device.actual-id</c> behind the system-default sentinel, else <c>device.id</c>) so the source
    /// pins a specific endpoint rather than a position; asio → <c>device.id</c>; decklink → slot index.
    /// The concrete endpoint is frozen at add time — a source binds to a device, not to "whatever is
    /// default now" (ADR-0070 §wasapi2 default).
    /// </summary>
    private static string AudioIdHandle(string api, IReadOnlyDictionary<string, string> fields, int index) => api switch
    {
        "wasapi2" => NonEmptyField(fields, "device.actual-id") ?? NonEmptyField(fields, "device.id") ?? index.ToString(CultureInfo.InvariantCulture),
        "asio" => NonEmptyField(fields, "device.id") ?? index.ToString(CultureInfo.InvariantCulture),
        _ => index.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>Return the discovery field value if present and non-empty, else null (caller falls back to the slot index).</summary>
    private static string? NonEmptyField(IReadOnlyDictionary<string, string> fields, string key)
        => fields.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v) ? v : null;

    /// <summary>
    /// Translate caps structures with fully fixated fields (single int width/height, fixed
    /// framerate, scalar format) into <see cref="VideoFormat"/> entries. Ranges/lists are
    /// dropped — the catalog only renders discrete modes, and list-typed video caps (rare on
    /// Windows) would need explosion logic we have no use case for.
    /// </summary>
    private static IReadOnlyList<VideoFormat> ExtractVideoFormats(Gst.Device device)
    {
        using var caps = device.Caps;
        if (caps is null || caps.Size == 0)
        {
            return Array.Empty<VideoFormat>();
        }

        // Dedupe key combines every field — structures sometimes repeat the same effective
        // mode under different pixel-format aliases.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<VideoFormat>();
        for (uint i = 0; i < caps.Size; i++)
        {
            var s = caps[i];
            if (s is null)
            {
                continue;
            }

            var pixelFormat = s.GetString("format");
            if (string.IsNullOrEmpty(pixelFormat))
            {
                continue;
            }

            if (!s.GetInt("width", out var width) || width <= 0)
            {
                continue;
            }
            if (!s.GetInt("height", out var height) || height <= 0)
            {
                continue;
            }
            if (!s.GetFraction("framerate", out var num, out var den) || num <= 0 || den <= 0)
            {
                continue;
            }

            // `bitDepth` is informational — caps don't carry it on `video/x-raw` (the format
            // string encodes depth: NV12→8, P010→10). Derived from the format suffix so the UI
            // groups HDR/SDR modes; the runtime never negotiates on it.
            var bitDepth = DeriveBitDepth(pixelFormat);

            var key = $"{pixelFormat}|{width}x{height}|{num}/{den}|{(int)bitDepth}";
            if (!seen.Add(key))
            {
                continue;
            }

            list.Add(new VideoFormat
            {
                Width = width,
                Height = height,
                FrameRate = $"{num}/{den}",
                PixelFormat = pixelFormat,
                BitDepth = bitDepth,
            });
        }
        // Sort largest → smallest so the UI's "first format" auto-seed picks the top mode:
        // area DESC, then framerate DESC (60fps before 30fps), then pixel-format ordinal ASC
        // for run-to-run determinism across format aliases (NV12 vs YUY2). Area as long avoids
        // overflow at extreme resolutions.
        list.Sort(CompareVideoFormatsDescending);
        return list;
    }

    /// <summary>
    /// Comparer for <see cref="ExtractVideoFormats"/>: negative when <paramref name="a"/> sorts
    /// before <paramref name="b"/> (larger/faster first). Framerate is the self-emitted
    /// <c>num/den</c>, so it always parses.
    /// </summary>
    private static int CompareVideoFormatsDescending(VideoFormat a, VideoFormat b)
    {
        var areaA = (long)a.Width * a.Height;
        var areaB = (long)b.Width * b.Height;
        if (areaA != areaB)
        {
            return areaB.CompareTo(areaA); // larger area first
        }

        var fpsA = ParseFrameRateOrDefault(a.FrameRate);
        var fpsB = ParseFrameRateOrDefault(b.FrameRate);
        if (fpsA != fpsB)
        {
            return fpsB.CompareTo(fpsA); // higher framerate first within same resolution
        }

        // Pixel-format ordinal ASC: determinism only; operator picks the format in the UI.
        return string.CompareOrdinal(a.PixelFormat, b.PixelFormat);
    }

    /// <summary>
    /// Parse <c>"num/den"</c> framerate into a double for comparison. Returns 0.0 on parse
    /// failure — defensive only, since ExtractVideoFormats already validates positive num/den.
    /// </summary>
    private static double ParseFrameRateOrDefault(string frameRate)
    {
        var slash = frameRate.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash == frameRate.Length - 1)
        {
            return 0.0;
        }
        if (!int.TryParse(frameRate.AsSpan(0, slash), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var num)
            || !int.TryParse(frameRate.AsSpan(slash + 1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var den)
            || den == 0)
        {
            return 0.0;
        }
        return (double)num / den;
    }

    /// <summary>
    /// Heuristic format-name → bit-depth. Unrecognized formats default to 8 (the SDR/
    /// consumer-camera norm). Extend the table when a provider surfaces a new format string.
    /// </summary>
    private static VideoBitDepth DeriveBitDepth(string pixelFormat) => pixelFormat switch
    {
        // GStreamer 10-bit-packed formats; explicit list because "any name with 10" would lie
        // on legacy aliases.
        "P010_10LE" or "P010_10BE" or "I420_10LE" or "I420_10BE"
            or "Y410" or "Y210" or "v210"
            or "NV12_10LE40" or "NV12_10LE32" => VideoBitDepth.Ten,
        "I420_12LE" or "I420_12BE" or "Y412_LE" or "Y412_BE" => VideoBitDepth.Twelve,
        _ => VideoBitDepth.Eight,
    };

    /// <summary>
    /// Standard PCM sample rates used when a device exposes <c>rate</c> as a <c>GstIntRange</c> —
    /// the practical 44.1k/48k families + harmonics, instead of every integer 8000..192000.
    /// Providers needing an exact odd rate publish it as a scalar/list. Order is not load-bearing.
    /// </summary>
    private static readonly int[] StandardSampleRates = [44100, 48000, 88200, 96000, 176400, 192000];

    /// <summary>Lower bound for channel-count expansion of <c>GstIntRange</c> on the
    /// <c>channels</c> field. 1 (mono) is the smallest meaningful capture configuration.</summary>
    private const int MinChannelExpansion = 1;

    /// <summary>Upper bound for <c>channels</c> <c>GstIntRange</c> expansion. 64 matches the
    /// largest <see cref="AudioLayout"/> value (<see cref="AudioLayout.EightByEight"/> = 8×8);
    /// beyond that can't be routed through the matrix mixer.</summary>
    private const int MaxChannelExpansion = 64;

    /// <summary>Hard cap on entries per caps structure after cross-product expansion. Guards
    /// against wide list-of-list caps (4 formats × 6 rates × 64 channels = 1536 rows) swamping
    /// the UI.</summary>
    private const int MaxAudioExpansionsPerStructure = 96;

    /// <summary>
    /// Audio companion to <see cref="ExtractVideoFormats"/>: one entry per distinct
    /// (rate, channels, format) triple. Each field may be scalar, <c>GstValueList</c>
    /// (<c>{S16LE,S32LE}</c>), or numeric <c>GstIntRange</c> — DeckLink publishes
    /// <c>format={S16LE,S32LE}, channels={2,8,16}</c>, which scalar-only logic dropped wholesale
    /// (empty formats → auto-seed null → preview 500). Cross-product bounded by
    /// <see cref="MaxAudioExpansionsPerStructure"/>.
    /// </summary>
    private static IReadOnlyList<AudioFormat> ExtractAudioFormats(Gst.Device device)
    {
        using var caps = device.Caps;
        if (caps is null || caps.Size == 0)
        {
            return Array.Empty<AudioFormat>();
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<AudioFormat>();
        for (uint i = 0; i < caps.Size; i++)
        {
            var s = caps[i];
            if (s is null)
            {
                continue;
            }

            var formats = ReadSampleFormatField(s);
            if (formats.Count == 0)
            {
                continue;
            }
            var rates = ReadIntField(s, "rate", StandardSampleRates, minBound: 1, maxBound: int.MaxValue);
            if (rates.Count == 0)
            {
                continue;
            }
            var channels = ReadIntField(s, "channels", rangeWhitelist: null, minBound: MinChannelExpansion, maxBound: MaxChannelExpansion);
            if (channels.Count == 0)
            {
                continue;
            }

            var producedFromStructure = 0;
            foreach (var fmt in formats)
            {
                foreach (var rate in rates)
                {
                    foreach (var ch in channels)
                    {
                        if (producedFromStructure >= MaxAudioExpansionsPerStructure)
                        {
                            // Hard cap hit — skip the rest of this structure; 96 entries already
                            // overflow the UI without added value.
                            goto nextStructure;
                        }
                        var key = $"{rate}|{ch}|{(int)fmt}";
                        if (!seen.Add(key))
                        {
                            continue;
                        }
                        list.Add(new AudioFormat
                        {
                            SampleRate = rate,
                            ChannelCount = ch,
                            SampleFormat = fmt,
                        });
                        producedFromStructure++;
                    }
                }
            }
            nextStructure: ;
        }
        // Sort (sampleRate DESC, channels DESC, sampleFormat quality DESC) so "first format =
        // top mode": 48 kHz stereo above 44.1 kHz mono, highest-fidelity format first
        // (F32LE→S32LE→S24LE→S16LE). Quality DESC = enum value descending (S16Le=0 … F32Le=3).
        list.Sort(CompareAudioFormatsDescending);
        return list;
    }

    /// <summary>
    /// Read the <c>format</c> caps field as a list of <see cref="SampleFormat"/>. Handles scalar
    /// string and <c>GstValueList</c> of strings (DeckLink); silently filters unmodeled tokens
    /// (<see cref="TryParseSampleFormat"/> closed set). Empty if missing, unsupported GType, or
    /// all tokens excluded (big-endian/unsigned).
    /// </summary>
    private static IReadOnlyList<SampleFormat> ReadSampleFormatField(Gst.Structure structure)
    {
        // Field absent → empty set.
        if (!structure.HasField("format"))
        {
            return Array.Empty<SampleFormat>();
        }

        var fieldType = structure.GetFieldType("format");
        var result = new List<SampleFormat>(4);

        // Scalar string: common case, first to avoid GValue indirection.
        if (fieldType.Equals(GLib.GType.String))
        {
            var token = structure.GetString("format");
            if (!string.IsNullOrEmpty(token) && TryParseSampleFormat(token, out var fmt))
            {
                result.Add(fmt);
            }
            return result;
        }

        // GstValueList — the boxed type for `{a,b,c}` caps syntax; `format` lists are
        // homogeneous string-typed by construction.
        if (fieldType.Equals(Gst.ValueList.GType))
        {
            // HasField above guarantees a populated GValue; an empty one would yield GetSize 0
            // and skip the loop.
            var raw = structure.GetValue("format");
            var size = Gst.ValueList.GetSize(raw);
            for (uint i = 0; i < size; i++)
            {
                var element = Gst.ValueList.GetValue(raw, i);
                if (element.Val is string token && TryParseSampleFormat(token, out var fmt))
                {
                    result.Add(fmt);
                }
            }
            return result;
        }

        // Other GTypes silently ignored — `format` is enumerated; non-String/ValueList
        // publishers violate the gst-plugins contract.
        return result;
    }

    /// <summary>
    /// Read an integer caps field as a discrete value set. Shapes: scalar → single element;
    /// <c>GstValueList</c> → all; <c>GstIntRange</c> → intersect with
    /// <paramref name="rangeWhitelist"/> if non-null, else enumerate
    /// <c>[max(min,minBound), min(max,maxBound)]</c>. Empty if missing/unsupported GType.
    /// <paramref name="minBound"/>/<paramref name="maxBound"/> also clamp scalar/list values
    /// (e.g. drop <c>channels=128</c> when the cap is 64).
    /// </summary>
    private static IReadOnlyList<int> ReadIntField(
        Gst.Structure structure,
        string fieldName,
        IReadOnlyList<int>? rangeWhitelist,
        int minBound,
        int maxBound)
    {
        if (!structure.HasField(fieldName))
        {
            return Array.Empty<int>();
        }

        var fieldType = structure.GetFieldType(fieldName);
        var result = new List<int>(8);

        if (fieldType.Equals(GLib.GType.Int))
        {
            if (structure.GetInt(fieldName, out var v) && v >= minBound && v <= maxBound)
            {
                result.Add(v);
            }
            return result;
        }

        if (fieldType.Equals(Gst.ValueList.GType))
        {
            var raw = structure.GetValue(fieldName);
            var size = Gst.ValueList.GetSize(raw);
            for (uint i = 0; i < size; i++)
            {
                var element = Gst.ValueList.GetValue(raw, i);
                // Defensive cast against a mixed-type list (never observed, cheap to guard).
                if (element.Val is int v && v >= minBound && v <= maxBound)
                {
                    result.Add(v);
                }
            }
            return result;
        }

        if (fieldType.Equals(Gst.IntRange.GType))
        {
            var raw = structure.GetValue(fieldName);
            var range = new Gst.IntRange(raw);
            var lo = Math.Max(range.Min, minBound);
            var hi = Math.Min(range.Max, maxBound);
            if (lo > hi)
            {
                return result;
            }
            if (rangeWhitelist is not null)
            {
                // Whitelist standard rates within [lo, hi] — avoids enumerating thousands of
                // integers for `rate=[8000,192000]`.
                foreach (var candidate in rangeWhitelist)
                {
                    if (candidate >= lo && candidate <= hi)
                    {
                        result.Add(candidate);
                    }
                }
            }
            else
            {
                // No whitelist (`channels`): enumerate the bounded range. Channel counts are
                // dense, so a whitelist would lie about valid configs like 3 or 5 channels.
                for (var v = lo; v <= hi; v++)
                {
                    result.Add(v);
                }
            }
            return result;
        }

        // Other GTypes silently ignored — rate/channels are integer-typed by contract.
        return result;
    }

    private static int CompareAudioFormatsDescending(AudioFormat a, AudioFormat b)
    {
        if (a.SampleRate != b.SampleRate)
        {
            return b.SampleRate.CompareTo(a.SampleRate);
        }
        if (a.ChannelCount != b.ChannelCount)
        {
            return b.ChannelCount.CompareTo(a.ChannelCount);
        }
        // Quality DESC: higher enum value = higher fidelity (S16Le=0 … F32Le=3), so b→a puts the
        // best profile at formats[0], which the auto-seeder/UI select by default.
        return ((int)b.SampleFormat).CompareTo((int)a.SampleFormat);
    }

    /// <summary>
    /// Map a GStreamer raw-audio format token (<c>"S16LE"</c>, <c>"F32LE"</c>, …) to the closed
    /// <see cref="SampleFormat"/> enum. Unmodeled tokens are skipped — the contracts ban
    /// big-endian/unsigned formats, so listing them would misrepresent what the runtime accepts.
    /// </summary>
    private static bool TryParseSampleFormat(string token, out SampleFormat format)
    {
        switch (token)
        {
            case "S16LE": format = SampleFormat.S16Le; return true;
            case "S24LE": format = SampleFormat.S24Le; return true;
            case "S32LE": format = SampleFormat.S32Le; return true;
            case "F32LE": format = SampleFormat.F32Le; return true;
            default: format = default; return false;
        }
    }

    private static KeyValuePair<string, object?>[] Props(params (string Key, object? Value)[] entries)
    {
        var result = new KeyValuePair<string, object?>[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            result[i] = new KeyValuePair<string, object?>(entries[i].Key, entries[i].Value);
        }
        return result;
    }
}
