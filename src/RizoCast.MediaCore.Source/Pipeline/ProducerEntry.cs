using System;
using System.Collections.Generic;
using GstPipeline = Gst.Pipeline;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// All GStreamer + managed state owned by ONE per-source producer pipeline
/// (<see href="../../../docs/adr/0042-multi-source-capture-pool.md">ADR-0042</see>). The host keeps a
/// <c>Dictionary&lt;sourceId, ProducerEntry&gt;</c> so each pool source has an independent producer.
///
/// <para>
/// <b>Single-kind by construction.</b> A pool source is EITHER video (<see cref="VideoPoolSource"/>) or
/// audio (<see cref="AudioPoolSource"/> — ADR-0057 (a)), so its producer builds EITHER chain. The
/// ADR-0023 audio-gated-by-first-video valve is NOT built — it only coupled audio+video inside a single
/// producer, which no longer exists per-source.
/// </para>
///
/// <para>
/// <b>Channel namespacing.</b> A fresh per-source 8-hex GUID prefix (via
/// <see cref="CapturePipelineHost.HostIdFor"/>) namespaces this producer's inter channels
/// (<c>cam_&lt;hostId&gt;_video|audio_&lt;kind&gt;</c>) so they never collide across sources on the
/// process-global inter registry (ADR-0031 + ADR-0042). Keyed by the composite producer key, so the
/// launch string and the live producer agree on the channel name.
/// </para>
///
/// <para>
/// <b>Raw producers (ADR-0057 (c)/(d)).</b> The entry carries NO processing bridges and NO level tap:
/// blur / voice-anon / burst-mix and the per-track level meters are applied per-device at the
/// composition output. A producer entry is just pipeline + fan-out.
/// </para>
///
/// <para>
/// <b>Teardown ordering (HIGH RISK).</b> <see cref="CapturePipelineHost.CloseProducerAsync"/> tears an
/// entry down in safe order: (a) fire <see cref="SourceCleanups"/> (stops out-of-band pushers while the
/// pipeline is still PLAYING), (b) <see cref="Pipeline"/> → NULL + dispose, (c) dispose
/// <see cref="Fanout"/>.
/// </para>
/// </summary>
internal sealed class ProducerEntry
{
    /// <summary>The pool source id this producer was opened for. The host's producer map is keyed by
    /// the composite <c>"v:"/"a:" + SourceId</c> (ids are unique only within their own pool, ADR-0057
    /// (a)); this field keeps the plain id for logging and fan-out labelling.</summary>
    public required string SourceId { get; init; }

    /// <summary>The producer GStreamer pipeline. Owned by this entry; set to NULL + disposed on teardown.</summary>
    public required GstPipeline Pipeline { get; init; }

    /// <summary>
    /// In-process zero-copy raw multi-reader fan-out (ADR-0043) for this producer's raw chain. Built at
    /// producer-open off the <c>video_tee</c>/<c>audio_tee</c> for EVERY producer; device composition
    /// pipelines register their appsrcs on it via
    /// <see cref="CapturePipelineHost.GetVideoFanout"/>/<see cref="CapturePipelineHost.GetAudioFanout"/>.
    /// Its <see cref="RawFanout.OnPipelineClosing"/> is in <see cref="SourceCleanups"/> (fires before
    /// NULL); disposed AFTER the pipeline is NULL.
    /// </summary>
    public RawFanout? Fanout { get; set; }

    /// <summary>Cleanup callbacks contributed by the source factory + fan-out (test-audio pump stop, fan-out stop flag). Fired BEFORE <see cref="Pipeline"/> → NULL (teardown-ordering invariant).</summary>
    public List<Action> SourceCleanups { get; } = new();
}
