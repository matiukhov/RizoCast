using System;
using System.Globalization;
using System.Threading;
using Gst;
using Microsoft.Extensions.Logging;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// Routes the per-track <c>level</c> element bus messages of ONE device composition pipeline into
/// <see cref="DeviceLevelsSnapshotStore"/>
/// (<see href="../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057</see> (d)).
/// Attached by BOTH device-pipeline hosts: <see cref="DeviceMediaBinding"/> (RTSP media — levels work
/// during plain RTSP playback) and <see cref="DevicePreviewHost"/> (the standalone preview pipeline).
///
/// <para>
/// <b>Why sync-message emission, not a watch or a poll worker.</b> A <c>GstBus</c> supports exactly
/// ONE consuming reader, and the RTSP media bus already carries <c>RtspServerHost</c>'s native
/// error/warning watch — a second watch or a <c>timed_pop</c> poller would steal messages from it.
/// Sync-message emission is non-consuming (it fires inside <c>gst_bus_post</c> on the posting thread
/// before the message is queued), so any number of taps coexist. The handler is kept allocation-light:
/// name-prefix filter first, text parse only for matching messages.
/// </para>
///
/// <para>
/// <b>Text-form parsing.</b> The <c>level</c> element stores per-channel readings as the deprecated
/// GLib <c>GValueArray</c>, which gstreamer-sharp cannot unbox reliably (the cast yields null and the
/// message is silently dropped). The canonical structure text form
/// (<c>peak=(GValueArray)&lt; -0.17, -0.05 &gt;</c>) is parsed instead, tolerating an optional
/// <c>(typename)</c> prefix and both <c>&lt;…&gt;</c> and legacy <c>{…}</c> (GST_TYPE_LIST) brackets.
/// </para>
///
/// <para>
/// <b>Ownership — the tap does NOT dispose the bus.</b> glib-sharp's object cache returns the SAME
/// managed wrapper for repeated lookups of one native bus, so two taps on one pipeline
/// (<see cref="DevicePreviewHost"/> runs a publishing tap via its binding plus its own error-only tap)
/// share ONE wrapper — an owning <c>Dispose</c> here would free it under the other tap (assertion +
/// heap corruption at teardown). The tap only unsubscribes + rebalances sync emission; the wrapper
/// drains through the finalizer path (ADR-0028). The owner must still dispose the tap BEFORE the
/// pipeline reaches NULL so the handler never runs against torn-down state.
/// </para>
/// </summary>
internal sealed class DeviceLevelTap : IDisposable
{
    private static readonly EventId LevelsParseFailureEvent = new(5205, "Device-levels-parse-fail");

    private readonly Bus _bus;
    private readonly string _deviceName;
    private readonly DeviceLevelsSnapshotStore _store;
    private readonly ILogger _logger;
    private readonly Action<string>? _onError;
    private readonly bool _publishLevels;
    private int _parseFailEmitted;
    private int _disposed;

    /// <param name="bus">The pipeline bus (shared cached wrapper — NOT owned; see the class doc §Ownership).</param>
    /// <param name="deviceName">Store key — the virtual device whose tracks this pipeline carries.</param>
    /// <param name="store">Shared snapshot store the levels endpoint reads.</param>
    /// <param name="logger">Borrowed host logger.</param>
    /// <param name="onError">Optional ERROR-message callback (message text). Used by
    /// <see cref="DevicePreviewHost"/> — its standalone pipeline has no other bus consumer — to fault
    /// the MJPEG stream. The RTSP media passes null (RtspServerHost's watch already logs errors).</param>
    /// <param name="publishLevels">False = error-only tap (skip level parsing/publishing). Used by
    /// <see cref="DevicePreviewHost"/> when its <see cref="DeviceMediaBinding"/> already attached a
    /// publishing tap to the same bus — avoids parsing every level message twice.</param>
    public DeviceLevelTap(Bus bus, string deviceName, DeviceLevelsSnapshotStore store, ILogger logger, Action<string>? onError = null, bool publishLevels = true)
    {
        _bus = bus ?? throw new ArgumentNullException(nameof(bus));
        _deviceName = deviceName ?? throw new ArgumentNullException(nameof(deviceName));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _onError = onError;
        _publishLevels = publishLevels;

        // Non-consuming observation path — see class doc. Must be balanced by the Disable in Dispose
        // (GStreamer refcounts emission enablement).
        _bus.EnableSyncMessageEmission();
        _bus.SyncMessage += OnSyncMessage;
    }

    /// <summary>
    /// Fires on the posting streaming thread for EVERY bus message. Filters down to the device's
    /// <c>dev_level_t&lt;k&gt;</c> level messages (plus errors when <see cref="_onError"/> is wired);
    /// everything else returns immediately. Exceptions are swallowed — a tap bug must never kill a
    /// GStreamer streaming thread.
    /// </summary>
    private void OnSyncMessage(object o, SyncMessageArgs args)
    {
        try
        {
            var msg = args.Message;
            if (msg is null)
            {
                return;
            }

            if (_onError is not null && msg.Type == MessageType.Error)
            {
                msg.ParseError(out var err, out var debug);
                _onError($"{err?.Message ?? "<no-message>"} · debug={debug ?? "<no-debug>"}");
                return;
            }

            if (!_publishLevels || msg.Type != MessageType.Element)
            {
                return;
            }
            // Cheap name filter BEFORE touching the structure: only our launch-declared per-track
            // level elements matter (the prefix is a builder constant, so launch/tap can't drift).
            var srcName = msg.Src?.Name;
            if (srcName is null || !srcName.StartsWith(DeviceLaunchBuilder.LevelNamePrefix, StringComparison.Ordinal))
            {
                return;
            }
            if (!int.TryParse(srcName.AsSpan(DeviceLaunchBuilder.LevelNamePrefix.Length),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out var trackIndex))
            {
                return;
            }

            var structure = msg.Structure;
            if (structure is null || !structure.HasName("level"))
            {
                return;
            }
            var text = structure.ToString();
            if (text is null)
            {
                return;
            }
            var peak = ParseDoubleList(text, "peak");
            var rms = ParseDoubleList(text, "rms");
            if (peak is null || rms is null)
            {
                // One-shot warn so a GStreamer serialisation-format drift is loud but doesn't spam.
                if (Interlocked.CompareExchange(ref _parseFailEmitted, 1, 0) == 0)
                {
                    _logger.Log(LogLevel.Warning, LevelsParseFailureEvent,
                        exception: null,
                        state: (_deviceName, peakNull: peak is null, rmsNull: rms is null),
                        formatter: (s, _) => $"device-levels-parse-fail · device={s.Item1} peak-null={s.peakNull} rms-null={s.rmsNull} — level structure text markers not found");
                }
                return;
            }

            _store.Set(_deviceName, trackIndex, peak, rms);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "device-level-tap sync-message handler threw · device={Device}", _deviceName);
        }
    }

    /// <summary>
    /// Parse one <c>fieldName=[(typename)]&lt;v0, v1, …&gt;</c> tuple from a structure's canonical text
    /// form. Returns <c>null</c> if the field is absent or the shape doesn't match (caller drops the
    /// message). <c>nan</c>/<c>inf</c> tokens map to NaN / -∞ sentinels for the silence floor.
    /// </summary>
    private static double[]? ParseDoubleList(string structureText, string fieldName)
    {
        // 1. Locate the "fieldName=" key. Plain '=' (no trailing bracket) because what follows can
        //    be "(typename)<", "<", or "{".
        var keyMarker = fieldName + "=";
        var keyAt = structureText.IndexOf(keyMarker, StringComparison.Ordinal);
        if (keyAt < 0)
        {
            return null;
        }
        var cursor = keyAt + keyMarker.Length;

        // 2. Skip an optional "(typename)" annotation (currently "(GValueArray)").
        if (cursor < structureText.Length && structureText[cursor] == '(')
        {
            var closeParen = structureText.IndexOf(')', cursor + 1);
            if (closeParen < 0)
            {
                return null;
            }
            cursor = closeParen + 1;
        }

        // 3. Bracket family: < … > = GValueArray (current); { … } = legacy GST_TYPE_LIST.
        if (cursor >= structureText.Length)
        {
            return null;
        }
        char closeBracket;
        switch (structureText[cursor])
        {
            case '<': closeBracket = '>'; break;
            case '{': closeBracket = '}'; break;
            default: return null;
        }
        cursor++;

        var end = structureText.IndexOf(closeBracket, cursor);
        if (end < 0)
        {
            return null;
        }

        var inner = structureText.AsSpan(cursor, end - cursor);
        var capacity = 1;
        foreach (var ch in inner) { if (ch == ',') capacity++; }
        var values = new double[capacity];

        var count = 0;
        var tokenAt = 0;
        while (tokenAt <= inner.Length)
        {
            var comma = tokenAt < inner.Length ? inner[tokenAt..].IndexOf(',') : -1;
            var sliceEnd = comma < 0 ? inner.Length : tokenAt + comma;
            var token = inner[tokenAt..sliceEnd].Trim();
            if (token.Length > 0)
            {
                if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                {
                    // GStreamer occasionally emits "inf"/"-inf"/"nan" for the silence floor.
                    v = token.SequenceEqual("nan".AsSpan()) ? double.NaN : double.NegativeInfinity;
                }
                values[count++] = v;
            }
            if (comma < 0) break;
            tokenAt = sliceEnd + 1;
        }

        if (count == 0) return null;
        if (count == values.Length) return values;
        var trimmed = new double[count];
        System.Array.Copy(values, trimmed, count);
        return trimmed;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try
        {
            _bus.SyncMessage -= OnSyncMessage;
            _bus.DisableSyncMessageEmission();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "device-level-tap unsubscribe threw · device={Device}", _deviceName);
        }
        // Deliberately NO _bus.Dispose(): the wrapper is shared via the glib-sharp object cache
        // (see class doc §Ownership) — disposing it here frees it under any sibling tap.
    }
}
