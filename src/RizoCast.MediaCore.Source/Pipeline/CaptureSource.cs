using System;
using Gst;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// Result bundle returned by <see cref="CaptureSourceFactory"/>: the chosen GStreamer source element
/// (configured with device-targeting properties — never opened) and the caps the assembler should pin
/// downstream via a <c>capsfilter</c>.
///
/// <para>
/// <b>Caps ownership.</b> The factory hands a fresh <see cref="Gst.Caps"/>; the caller MUST add it to a
/// <c>capsfilter</c> (which then takes the GObject ref). Returning the caps separately rather than
/// baking them onto the source keeps the assembler free to insert <c>videoconvert</c>/<c>videorate</c>
/// upstream of the filter when the device's native format differs from the configured one.
/// </para>
///
/// <para>
/// <b>OnPipelineClosing.</b> Optional cleanup hook for sources owning out-of-band resources that must be
/// released BEFORE the pipeline NULLs — currently the test-audio source's wall-clock push timer. The
/// host invokes it synchronously before <c>pipeline.SetState(Null)</c> so the timer's push loop exits
/// while the appsrc is still in PLAYING and can accept the final FlowReturn. Null for sources with no
/// extra resource to free.
/// </para>
///
/// <para>
/// <b>OnPipelineReady.</b> Optional "pipeline reached PLAYING" hook, invoked AFTER
/// <c>pipeline.SetState(Playing)</c> succeeds AND the first-buffer probe confirms the producer is
/// emitting. Used by the test-audio pump to defer its first push until base_time + clock are valid —
/// otherwise <c>appsrc.DoTimestamp=true</c> stamps pre-PLAYING buffers with an absolute clock time
/// (base_time unset), which downstream reads as <c>PTS &gt; segment.start</c> and drops silently. Null
/// when there's no pre-PLAYING coordination need.
/// </para>
/// </summary>
internal sealed record CaptureSource(
    Element Element,
    Caps CapsFilter,
    Action? OnPipelineClosing = null,
    Action? OnPipelineReady = null);
