using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace RizoCast.Source.Capture;

/// <summary>
/// Builds a fresh <see cref="ProbeResult"/> for every supported encoder + RTP payloader. The
/// GStreamer-backed implementation probes each via <c>testsrc ! enc ! fakesink</c> brought to
/// <c>PAUSED</c>.
/// </summary>
internal interface IEncoderProber
{
    /// <summary>
    /// Probes every known encoder and RTP payloader once — one <see cref="ProbeResult"/> per
    /// element in the canonical set (<see cref="CodecMapBuilder"/>). Missing plugins surface as
    /// <c>Available = false</c> / <c>UnavailableReason = "plugin_missing"</c> rather than being
    /// omitted, so the UI shows a complete picture.
    /// </summary>
    Task<IReadOnlyList<ProbeResult>> ProbeAllAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Fast-path verification for <see cref="DetectionMode.StartupFast"/>: just
    /// <c>gst_element_factory_find</c> per element, no probe pipelines. Reuses the
    /// <paramref name="cachedResults"/> <c>Available</c>/<c>UnavailableReason</c>; only refreshes
    /// the <c>plugin_missing</c> bit.
    /// </summary>
    Task<IReadOnlyList<ProbeResult>> RefreshPresenceAsync(
        IReadOnlyList<ProbeResult> cachedResults,
        CancellationToken cancellationToken);
}
