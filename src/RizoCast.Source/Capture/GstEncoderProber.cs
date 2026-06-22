using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace RizoCast.Source.Capture;

/// <summary>
/// <see cref="IEncoderProber"/> backed by short-lived GStreamer pipelines: each encoder runs
/// <c>testsrc ! encoder ! fakesink</c> to <c>Paused</c>, marked <c>Available</c> if the state
/// change succeeds within the watchdog. RTP payloaders skip the pipeline probe — stateless
/// adapters that succeed iff the plugin loads, so <c>gst_element_factory_find</c> suffices.
///
/// <para>
/// Probes run <b>serially</b> (and across processes via <see cref="SubprocessCodecProber"/>):
/// first-instance NVENC/MF/D3D11 creation acquires per-process driver contexts (CUDA, NVENC,
/// D3D11) that aren't re-entrant from concurrent <c>gst_element_factory_make()</c>. Per-probe
/// pipelines are isolated and brought to <c>NULL</c> before the next starts, so a failing probe
/// can't leak into a later run.
/// </para>
///
/// <para>
/// In-process probing only catches <b>managed</b> exceptions; native crashes (<c>c0000005</c> /
/// heap corruption during plugin registration) aren't catchable. Per ADR-0048 the production
/// prober is <see cref="SubprocessCodecProber"/>, which runs hardware-risky elements
/// out-of-process and delegates the single-element probe to <see cref="ProbeSingle"/> in the
/// sacrificial child. <see cref="RefreshPresenceAsync"/> stays in-process — pure
/// <c>factory_find</c>, no crash surface.
/// </para>
/// </summary>
internal sealed class GstEncoderProber : IEncoderProber
{
    /// <summary>Per-probe watchdog. 5 s matches the failure-mode budget.</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    // ProbeTimeout in nanoseconds for Bus.Poll (uint64); derived to stay in lockstep.
    private static readonly ulong ProbeTimeoutNs = (ulong)ProbeTimeout.Ticks * 100UL;

    private static readonly EventId ProbeRunEvent = new(4200, "Probe-run");
    private static readonly EventId ProbeFailedEvent = new(4201, "Probe-failed");

    private readonly ILogger<GstEncoderProber> _logger;

    public GstEncoderProber(ILogger<GstEncoderProber> logger)
    {
        _logger = logger;
    }

    public async Task<IReadOnlyList<ProbeResult>> ProbeAllAsync(CancellationToken cancellationToken)
    {
        GstRuntime.EnsureInitialized(_logger);

        var elements = CodecProbeInventory.Elements;
        var results = new ProbeResult?[elements.Count];

        // Serial probing: first-instance NVENC/MF/D3D11 creation acquires per-process driver
        // contexts not re-entrant from concurrent gst_element_factory_make() — parallel probing
        // access-violates on marginal driver state. This in-process path is only safe for
        // software-only batches; production routes hardware-risky elements through
        // SubprocessCodecProber → ProbeSingle in a sacrificial child (ADR-0048).
        await Task.Run(() =>
        {
            for (var index = 0; index < elements.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (element, _) = elements[index];
                // ProbeSingle owns the per-element try/catch → probe_exception mapping, so this
                // loop and the subprocess child share one failure contract (no escaping exception).
                results[index] = ProbeSingle(element, cancellationToken);
            }
        }, cancellationToken).ConfigureAwait(false);

        // Order preserved via positional index; nulls only on cancellation — skip defensively.
        var list = new List<ProbeResult>(results.Length);
        foreach (var r in results)
        {
            if (r is not null)
            {
                list.Add(r);
            }
        }
        return list;
    }

    /// <summary>
    /// Probe one element by name, mapping any escaping managed exception to
    /// <c>probe_exception:&lt;Type&gt;</c> instead of throwing. Shared seam between the in-process
    /// loop (<see cref="ProbeAllAsync"/>) and the out-of-process child
    /// (<see cref="CodecProbeChild"/>) per ADR-0048: both resolve the
    /// <see cref="ProbeCategory"/> from <see cref="CodecProbeInventory.Elements"/> and dispatch
    /// to <see cref="ProbeRtpPay"/> / <see cref="ProbeEncoder"/>.
    /// </summary>
    /// <param name="element">GStreamer element name; one of <see cref="CodecProbeInventory.Elements"/>.</param>
    /// <param name="cancellationToken">Cancellation for the probe wait; honoured before state-change.</param>
    /// <returns>
    /// A <see cref="ProbeResult"/>. Unknown elements return <c>Available=false</c> /
    /// <c>UnavailableReason="unknown_element"</c> instead of throwing — the child boundary must
    /// never throw on a stray argument (ADR-0048).
    /// </returns>
    internal ProbeResult ProbeSingle(string element, CancellationToken cancellationToken)
    {
        // Resolve the category from the inventory (single source of truth). A miss → report
        // unavailable instead of throwing, so the child still emits a clean line and exits 0.
        ProbeCategory? category = null;
        foreach (var (name, cat) in CodecProbeInventory.Elements)
        {
            if (string.Equals(name, element, StringComparison.Ordinal))
            {
                category = cat;
                break;
            }
        }

        if (category is null)
        {
            return new ProbeResult(element, ProbeCategory.VideoH264, Available: false,
                UnavailableReason: "unknown_element", Profile: null);
        }

        var resolvedCategory = category.Value;
        try
        {
            return IsRtp(resolvedCategory)
                ? ProbeRtpPay(element, resolvedCategory)
                : ProbeEncoder(element, resolvedCategory, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Record any escaping managed exception as a probe failure — one broken encoder must
            // not poison the detection run. Native crashes aren't catchable here; that's why
            // hardware-risky elements run out-of-process (ADR-0048).
            _logger.Log(LogLevel.Warning, ProbeFailedEvent,
                Props(("element", element), ("error", ex.Message)),
                exception: ex,
                (s, _) => $"Probe of '{s[0].Value}' threw: {s[1].Value}");
            return new ProbeResult(element, resolvedCategory, Available: false,
                UnavailableReason: $"probe_exception:{ex.GetType().Name}", Profile: null);
        }
    }

    public Task<IReadOnlyList<ProbeResult>> RefreshPresenceAsync(
        IReadOnlyList<ProbeResult> cachedResults,
        CancellationToken cancellationToken)
    {
        // Fast path for DetectionMode.StartupFast: trust the cached Available/Profile/reason
        // (snapshot is fresh per the autoboot age rule) and only refresh the plugin-missing bit.
        // Shaves seconds off restarts where encoders are unchanged.
        return Task.Run<IReadOnlyList<ProbeResult>>(() =>
        {
            GstRuntime.EnsureInitialized(_logger);

            var refreshed = new List<ProbeResult>(cachedResults.Count);
            foreach (var cached in cachedResults)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var factory = Gst.ElementFactory.Find(cached.Element);
                if (factory is null)
                {
                    // Element disappeared between runs — force unavailable regardless of cache.
                    // Classify the same way as a full probe: a vendor element whose plugin is still
                    // loaded but no longer registers is hardware_unsupported, not plugin_missing.
                    refreshed.Add(new ProbeResult(
                        cached.Element,
                        cached.Category,
                        Available: false,
                        UnavailableReason: ClassifyMissingFactory(cached.Element),
                        Profile: null));
                }
                else
                {
                    // Plugin still loads → keep the previous result. Do NOT flip a failed probe
                    // back to available — runnability can't be inferred from registry presence.
                    refreshed.Add(cached);
                }
            }
            return refreshed;
        }, cancellationToken);
    }

    /// <summary>
    /// Probe one encoder by running <c>testsrc ! enc ! fakesink</c> to <c>Paused</c>, polling the
    /// bus for <see cref="Gst.MessageType.Error"/> or <see cref="Gst.MessageType.AsyncDone"/>
    /// (first wins) within <see cref="ProbeTimeout"/>. Always returned to
    /// <see cref="Gst.State.Null"/> before disposal for deterministic native handle release.
    /// </summary>
    private ProbeResult ProbeEncoder(string element, ProbeCategory category, CancellationToken cancellationToken)
    {
        // Find returns null iff the element type isn't registered. That covers BOTH a missing
        // plugin DLL and a vendor encoder the GPU can't do — ClassifyMissingFactory separates them
        // (plugin_missing vs hardware_unsupported). Caller default-pick logic needs either distinct
        // from runtime probe failures.
        using var factory = Gst.ElementFactory.Find(element);
        if (factory is null)
        {
            return new ProbeResult(element, category, Available: false,
                UnavailableReason: ClassifyMissingFactory(element), Profile: null);
        }

        var testSrcName = IsAudio(category) ? "audiotestsrc" : "videotestsrc";
        Gst.Pipeline? pipeline = null;
        try
        {
            pipeline = new Gst.Pipeline($"probe-{element}");
            var src = Gst.ElementFactory.Make(testSrcName, "src");
            var enc = Gst.ElementFactory.Make(element, "enc");
            var sink = Gst.ElementFactory.Make("fakesink", "sink");
            if (src is null || enc is null || sink is null)
            {
                // Factory loaded but instantiation failed — plugin constructor rejected creation
                // (e.g. NVENC present but no compatible GPU).
                return new ProbeResult(element, category, Available: false,
                    UnavailableReason: "factory_create_failed", Profile: null);
            }

            pipeline.Add(src, enc, sink);
            if (!src.Link(enc) || !enc.Link(sink))
            {
                // Link failure: caps negotiation can't be attempted — typical for hardware
                // encoders demanding a specific input format this minimal probe doesn't pre-fix.
                // Recorded as link_failed; the link/negotiation/state distinction isn't load-bearing.
                return new ProbeResult(element, category, Available: false,
                    UnavailableReason: "link_failed", Profile: null);
            }

            cancellationToken.ThrowIfCancellationRequested();

            var setRet = pipeline.SetState(Gst.State.Paused);
            if (setRet == Gst.StateChangeReturn.Failure)
            {
                var msg = TryExtractBusError(pipeline);
                return new ProbeResult(element, category, Available: false,
                    UnavailableReason: msg ?? "state_change_failed", Profile: null);
            }

            // Wait for the async state change: AsyncDone = preroll complete at requested state,
            // Error = failure.
            using var bus = pipeline.Bus;
            using var resultMessage = bus.Poll(Gst.MessageType.Error | Gst.MessageType.AsyncDone, ProbeTimeoutNs);

            if (resultMessage is null)
            {
                // Bus.Poll returns null only on timeout per the GStreamer contract.
                return new ProbeResult(element, category, Available: false,
                    UnavailableReason: "probe_timeout", Profile: null);
            }

            if (resultMessage.Type == Gst.MessageType.Error)
            {
                // GException carries the GError; bindings free it on finalization, no Dispose needed.
                resultMessage.ParseError(out var err, out _);
                var reason = err?.Message;
                return new ProbeResult(element, category, Available: false,
                    UnavailableReason: string.IsNullOrEmpty(reason) ? "state_change_failed" : reason,
                    Profile: null);
            }

            // AsyncDone reached — the encoder negotiated and entered Paused.
            _logger.Log(LogLevel.Debug, ProbeRunEvent,
                Props(("element", element), ("status", "ok")),
                exception: null,
                (s, _) => $"Probe ok · {s[0].Value}");
            return new ProbeResult(element, category, Available: true,
                UnavailableReason: null, Profile: null);
        }
        finally
        {
            if (pipeline is not null)
            {
                // Null-state before Dispose: otherwise the native finalizer can fire while the
                // pipeline still owns running threads → deadlock at exit.
                pipeline.SetState(Gst.State.Null);
                pipeline.Dispose();
            }
        }
    }

    /// <summary>
    /// RTP payloaders are stateless mappers — <c>rtpXXXpay</c> always succeeds at PAUSED once the
    /// plugin loads. No probe pipeline: constructing upstream encoded buffers would re-add the
    /// probe surface already exercised on the encoder side, so a <c>gst_element_factory_find</c>
    /// hit is the relevant signal.
    /// </summary>
    private static ProbeResult ProbeRtpPay(string element, ProbeCategory category)
    {
        using var factory = Gst.ElementFactory.Find(element);
        if (factory is null)
        {
            // RTP payloaders are all software (CodecProbeInventory.OwningHardwarePlugin → null),
            // so ClassifyMissingFactory resolves plugin_missing — but route through it anyway so
            // every null-factory site shares one classification contract.
            return new ProbeResult(element, category, Available: false,
                UnavailableReason: ClassifyMissingFactory(element), Profile: null);
        }
        return new ProbeResult(element, category, Available: true,
            UnavailableReason: null, Profile: null);
    }

    /// <summary>
    /// Drain the bus for an Error message — set-state Failure returns before the bus is drained,
    /// so the actual cause lands a moment later. Returns the first error string, or null if none
    /// surfaced within the flush window.
    /// </summary>
    private static string? TryExtractBusError(Gst.Pipeline pipeline)
    {
        using var bus = pipeline.Bus;
        if (bus is null)
        {
            return null;
        }
        // 1 s drain — long enough for the failing element to post its error, short enough not to
        // drag the probe past its watchdog.
        const ulong drainNs = 1_000_000_000UL;
        using var msg = bus.Poll(Gst.MessageType.Error, drainNs);
        if (msg is null)
        {
            return null;
        }
        // GException carries the GError; bindings free it on finalization, no Dispose needed.
        msg.ParseError(out var err, out _);
        return err?.Message;
    }

    /// <summary>
    /// Classify a null <c>ElementFactory.Find</c> result: distinguish a genuinely missing plugin
    /// DLL (<c>plugin_missing</c>) from a vendor encoder whose plugin loaded but whose element the
    /// GPU's media engine doesn't support (<c>hardware_unsupported</c>). The latter is NOT a
    /// bundling gap — e.g. <c>gstqsv.dll</c> ships and loads, registers <c>qsvh264enc</c>, but never
    /// <c>qsvav1enc</c> on an Intel iGPU lacking an AV1 encode engine. Reporting that as
    /// <c>plugin_missing</c> sends the operator hunting a DLL that is already present; the honest
    /// signal is "hardware doesn't support this codec". Software elements
    /// (<see cref="CodecProbeInventory.OwningHardwarePlugin"/> returns null) always register when
    /// their plugin loads, so a null factory there is unambiguously <c>plugin_missing</c>.
    /// </summary>
    private static string ClassifyMissingFactory(string element)
    {
        var owningPlugin = CodecProbeInventory.OwningHardwarePlugin(element);
        if (owningPlugin is null)
        {
            // Software encoder / RTP payloader: no GPU gating → a null factory is a missing plugin.
            return "plugin_missing";
        }

        // Hardware element absent from the registry. If the vendor plugin IS loaded, the element
        // simply isn't registered for this GPU → hardware-capability gap, not a missing DLL.
        using var loadedPlugin = Gst.Registry.Get().FindPlugin(owningPlugin);
        return loadedPlugin is not null ? "hardware_unsupported" : "plugin_missing";
    }

    private static bool IsAudio(ProbeCategory c) => c is ProbeCategory.AudioOpus or ProbeCategory.AudioAac;

    private static bool IsRtp(ProbeCategory c) =>
        c is ProbeCategory.RtpAv1 or ProbeCategory.RtpH264 or ProbeCategory.RtpOpus or ProbeCategory.RtpAac;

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
