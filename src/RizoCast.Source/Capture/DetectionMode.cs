namespace RizoCast.Source.Capture;

/// <summary>
/// Reason a hardware-detection run was triggered. Drives the work the service does and the
/// <c>mode</c> string surfaced on <c>GET /api/capture/hardware-detection/status</c>. See
/// <see href="../../../docs/hardware-detection.md#detection-modes">hardware-detection.md §Detection modes</see>.
/// </summary>
internal enum DetectionMode
{
    /// <summary>Cold boot. Service picks fast-vs-full from the snapshot's <c>generatedAt</c>: missing/malformed/&gt;7&#160;days &#8594; <see cref="StartupFull"/>, else verify-only <see cref="StartupFast"/>. Label: <c>"startup-fast"</c>/<c>"startup-full"</c>.</summary>
    AutoBootstrap,

    /// <summary>Fast verify pass (<c>gst_element_factory_find</c> only, no probe pipeline); caller knows the snapshot is current. Label: <c>"startup-fast"</c>.</summary>
    StartupFast,

    /// <summary>Full device enumeration + encoder probe; rewrites the snapshot on success. Label: <c>"startup-full"</c>.</summary>
    StartupFull,

    /// <summary>Operator refresh (<c>POST /api/capture/reprobe</c>); same work as <see cref="StartupFull"/>, distinct label so the UI tells user-initiated runs from boot runs.</summary>
    Reprobe,

    /// <summary>Operator rebuild (<c>POST /api/capture/hardware-detection/rebuild</c>): discards the snapshot then runs full. Own mode so the discard step is explicit in the audit log.</summary>
    Rebuild,
}
