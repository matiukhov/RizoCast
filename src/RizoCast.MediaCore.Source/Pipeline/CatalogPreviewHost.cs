using System;
using System.Runtime.InteropServices;
using System.Threading;
using Gst;
using Gst.App;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Preview;
using GstPipeline = Gst.Pipeline;
using Task = System.Threading.Tasks.Task;
using ValueTask = System.Threading.Tasks.ValueTask;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// One open CATALOG-device preview connection's pipeline (ADR-0069): a STANDALONE
/// <c>&lt;capture element&gt; → videoconvert → capsfilter(native) → videoscale → capsfilter(preview) →
/// videoconvert → jpegenc → appsink</c> graph for a hardware video device that is NOT (yet) a pool
/// source. Unlike <see cref="DevicePreviewHost"/> it bypasses the refcount/<see cref="RawFanout"/>
/// machinery entirely — it opens the hardware DIRECTLY through <see cref="CaptureSourceFactory.CreateVideo"/>
/// (the same element + caps the real producer would build) and closes it on dispose (no 15 s grace,
/// nothing is shared).
///
/// <para>
/// <b>Scope — local capture only.</b> The Hardware tab catalog lists <see cref="VideoSourceKind.LocalCapture"/>
/// hardware; desktop (monitor picker) and ipcamera (free-form URL) are not catalog entries, so the
/// ephemeral source is always local-capture and <see cref="CaptureSourceFactory.CreateVideo"/> yields a
/// plain source element (not a bin). For a device that is ALREADY a pool source being captured, opening it
/// here a second time fails with a device-busy error surfaced to the preview dialog — by convention the
/// add-picker hides already-pooled hardware, so Hardware-preview targets not-yet-added devices and Sources
/// preview (shared fan-out) covers configured ones.
/// </para>
///
/// <para>
/// <b>GLib MainLoop (ADR-0028).</b> This pipeline's managed wrappers rely on the process MainLoop for
/// finalizer drain — Source.Host always has one via <c>RtspServerHost</c>'s loop thread.
/// </para>
/// </summary>
public sealed class CatalogPreviewHost : IAsyncDisposable
{
    private static readonly EventId PreviewStartEvent = new(5730, "Catalog-preview-start");
    private static readonly EventId PreviewStopEvent = new(5731, "Catalog-preview-stop");
    private static readonly EventId PreviewFaultEvent = new(5732, "Catalog-preview-fault");

    /// <summary>Preview canvas the device's native frame is scaled into — fixed and small to keep the diagnostic cheap (matches the per-source preview canvas, ADR-0069).</summary>
    private const int PreviewWidth = 640;
    private const int PreviewHeight = 360;

    private readonly VideoPoolSource _source;
    private readonly CaptureSourceFactory _factory;
    private readonly string _label;
    private readonly ILogger _logger;

    private GstPipeline? _pipeline;
    private Bus? _bus;
    private AppSink? _appSink;
    /// <summary>GC root for the appsink's NewSample handler — the native signal holds a pointer into it for the pipeline's lifetime (ADR-0028 bug class).</summary>
    private NewSampleHandler? _newSampleHandler;
    private SyncMessageHandler? _syncHandler;
    private int _disposed;

    internal CatalogPreviewHost(VideoPoolSource ephemeralSource, CaptureSourceFactory factory, string label, ILogger logger)
    {
        _source = ephemeralSource ?? throw new ArgumentNullException(nameof(ephemeralSource));
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _label = label ?? throw new ArgumentNullException(nameof(label));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Single-JPEG-frame latch the appsink writes into and the MJPEG endpoint awaits on (shared-TCS pulse; <see cref="PreviewFrameStore.Clear"/> doubles as the fault/teardown "stream ended" signal).</summary>
    public PreviewFrameStore Frames { get; } = new();

    /// <summary>
    /// Build, link, and start the standalone preview pipeline. On any failure the partial state is torn
    /// down before the throw propagates, so a device-open failure (busy / unavailable) never leaks the
    /// half-built graph (and surfaces to the dialog as a 503 with the GStreamer message).
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Same element + native caps the real producer would build for this device (CaptureSourceFactory
            // applies the device-targeting property). Local-capture only (see class doc) → a plain element.
            var capture = _factory.CreateVideo(_source);

            _pipeline = new GstPipeline("catalog-preview");

            var convert1 = Make("videoconvert", "cat_cv1");
            var nativeCaps = Make("capsfilter", "cat_native_caps");
            nativeCaps.Prop("caps", capture.CapsFilter); // capsfilter takes the GObject ref (CaptureSource doc).
            var scale = Make("videoscale", "cat_scale");
            var previewCaps = Make("capsfilter", "cat_prev_caps");
            // Width/height ONLY (no format) — videoscale resizes, the trailing videoconvert handles the
            // pixel-format jpegenc needs. pixel-aspect-ratio=1/1 squares non-square source pixels.
            previewCaps.Prop("caps", Caps.FromString($"video/x-raw,width={PreviewWidth},height={PreviewHeight},pixel-aspect-ratio=1/1"));
            var convert2 = Make("videoconvert", "cat_cv2");
            var jpeg = Make("jpegenc", "cat_jpeg");
            jpeg.Prop("quality", 70);
            // Typed constructor — `(AppSink)ElementFactory.Make("appsink", …)` returns a plain Gst.Element
            // wrapper and the cast throws InvalidCastException (the App GType→managed map is only applied by
            // the typed ctor). Mirrors RawFanout's appsink construction.
            _appSink = new AppSink("cat_preview_sink")
            {
                Sync = false,
                MaxBuffers = 1u,
            };
            _appSink.Prop("drop", true); // drop oldest with max-buffers=1 (AppSink.Drop is [Obsolete] in the fork).
            _appSink.Prop("async", false);

            _pipeline.Add(capture.Element, convert1, nativeCaps, scale, previewCaps, convert2, jpeg, _appSink);

            // element → videoconvert → native caps → videoscale → preview caps → videoconvert → jpegenc → appsink.
            // Mirrors the producer's src→convert→capsfilter head (CapturePipelineHost), then scales + encodes.
            if (!capture.Element.Link(convert1)
                || !convert1.Link(nativeCaps)
                || !nativeCaps.Link(scale)
                || !scale.Link(previewCaps)
                || !previewCaps.Link(convert2)
                || !convert2.Link(jpeg)
                || !jpeg.Link(_appSink))
            {
                throw new InvalidOperationException($"catalog-preview link failed (device '{_source.DeviceId}').");
            }

            _appSink.EmitSignals = true;
            _newSampleHandler = OnNewSample;
            _appSink.NewSample += _newSampleHandler;

            // Standalone pipeline → the bus has no other consumer; a plain sync-message error tap faults the
            // stream (Clear() wakes the endpoint). Sync emission is non-consuming (same rationale as DeviceLevelTap).
            _bus = _pipeline.Bus;
            _bus.EnableSyncMessageEmission();
            _syncHandler = OnSyncMessage;
            _bus.SyncMessage += _syncHandler;

            _logger.Log(LogLevel.Information, PreviewStartEvent, exception: null,
                state: (_label, _source.DeviceId),
                formatter: (s, _) => $"catalog-preview-start · {s.Item1} · deviceId={s.Item2}");

            var setRet = _pipeline.SetState(State.Playing);
            if (setRet == StateChangeReturn.Failure)
            {
                throw new InvalidOperationException($"catalog-preview pipeline state→Playing failed (device '{_source.DeviceId}').");
            }
            // No GetState wait: the device-open result surfaces either as the first JPEG (success) or a bus
            // ERROR (Fault → Frames.Clear) — the endpoint loop reacts to whichever comes first.
            _ = cancellationToken; // honoured by the caller's CTS around the streaming loop; nothing to await here.
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>appsink <c>new-sample</c>: copy the JPEG payload out of the buffer and latch it. Identical discipline to <see cref="DevicePreviewHost"/> — byte[] is the only per-frame allocation, wrappers disposed deterministically.</summary>
    private void OnNewSample(object? o, NewSampleArgs args)
    {
        try
        {
            using var sample = _appSink?.PullSample();
            if (sample is null)
            {
                args.RetVal = FlowReturn.Eos;
                return;
            }
            using var buffer = sample.Buffer;
            if (buffer is null)
            {
                args.RetVal = FlowReturn.Ok;
                return;
            }
            if (!buffer.Map(out var mapInfo, MapFlags.Read))
            {
                args.RetVal = FlowReturn.Error;
                return;
            }
            try
            {
                var size = (int)mapInfo.Size;
                if (size > 0 && mapInfo.DataPtr != IntPtr.Zero)
                {
                    var bytes = new byte[size];
                    Marshal.Copy(mapInfo.DataPtr, bytes, 0, size);
                    Frames.Set(bytes);
                }
            }
            finally
            {
                buffer.Unmap(mapInfo);
            }
            args.RetVal = FlowReturn.Ok;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "catalog-preview NewSample handler threw — dropping frame · {Label}", _label);
            args.RetVal = FlowReturn.Error;
        }
    }

    /// <summary>Sync-message tap: on a bus ERROR, end the stream so the endpoint closes and the dialog shows the failure. Everything else is ignored.</summary>
    private void OnSyncMessage(object o, SyncMessageArgs args)
    {
        try
        {
            var msg = args.Message;
            if (msg is null || msg.Type != MessageType.Error)
            {
                return;
            }
            msg.ParseError(out var err, out var debug);
            _logger.Log(LogLevel.Error, PreviewFaultEvent, exception: null,
                state: (_label, err?.Message ?? "<no-message>", debug ?? "<no-debug>"),
                formatter: (s, _) => $"catalog-preview-fault · {s.Item1} · {s.Item2} · debug={s.Item3}");
            Frames.Clear();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "catalog-preview sync-message handler threw · {Label}", _label);
        }
    }

    /// <summary>Teardown: sever the appsink pump + error tap (before NULL, ADR-0028), then drive NULL → dispose. Idempotent via CAS. Releases the hardware immediately (nothing is shared, so no grace).</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
        {
            return;
        }
        await Task.Yield(); // keep the async contract symmetric with DevicePreviewHost; teardown itself is synchronous.

        if (_appSink is not null && _newSampleHandler is not null)
        {
            try { _appSink.NewSample -= _newSampleHandler; } catch { /* signal already severed */ }
        }
        _newSampleHandler = null;
        _appSink = null;

        if (_bus is not null && _syncHandler is not null)
        {
            try { _bus.SyncMessage -= _syncHandler; _bus.DisableSyncMessageEmission(); }
            catch (Exception ex) { _logger.LogWarning(ex, "catalog-preview bus unsubscribe threw · {Label}", _label); }
        }
        _syncHandler = null;
        // No _bus.Dispose(): the wrapper is shared via the glib-sharp object cache (DeviceLevelTap §Ownership).
        _bus = null;

        if (_pipeline is not null)
        {
            try { _pipeline.SetState(State.Null); }
            catch (Exception ex) { _logger.LogError(ex, "catalog-preview SetState(Null) threw · {Label}", _label); }
            _pipeline.Dispose();
            _pipeline = null;
        }

        Frames.Clear();
        _logger.Log(LogLevel.Information, PreviewStopEvent, exception: null,
            state: _label, formatter: (n, _) => $"catalog-preview-stop · {n} (hardware released)");
    }

    private static Element Make(string factoryName, string elementName)
        => ElementFactory.Make(factoryName, elementName)
            ?? throw new InvalidOperationException($"Failed to create '{factoryName}'. Ensure the matching GStreamer plugin is loaded (check publish-source.ps1 whitelist).");
}

/// <summary>
/// DI factory for <see cref="CatalogPreviewHost"/>, bundling the internal <see cref="CaptureSourceFactory"/>
/// so the API layer can build catalog-device preview hosts without referencing internal media-plane types
/// (mirrors <see cref="DevicePreviewFactory"/>).
/// </summary>
public sealed class CatalogPreviewFactory
{
    private readonly CaptureSourceFactory _factory;
    private readonly ILogger _logger;

    internal CatalogPreviewFactory(CaptureSourceFactory factory, ILoggerFactory loggerFactory)
    {
        _factory = factory;
        _logger = loggerFactory.CreateLogger<CatalogPreviewHost>();
    }

    /// <summary>Create a NOT-yet-started catalog preview host for one connection. <paramref name="ephemeralSource"/> is a synthesised <see cref="VideoSourceKind.LocalCapture"/> source (deviceId + chosen format); <paramref name="label"/> is for logs.</summary>
    public CatalogPreviewHost Create(VideoPoolSource ephemeralSource, string label)
        => new(ephemeralSource, _factory, label, _logger);
}
