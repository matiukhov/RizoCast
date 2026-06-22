using System;
using RizoCast.Contracts.Source;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// Read-only window onto the host's in-memory <see cref="SourceConfig"/>. Symmetric to
/// <see cref="ICaptureCatalogReader"/> — the media plane needs the config shape (source addressing/formats,
/// the <c>videoSources</c>/<c>audioSources</c> pools, per-device codec settings; ADR-0057) to assemble the
/// pipeline, pulled through this abstraction to keep the arrow Source → MediaCore.Source one-way.
///
/// <para>
/// <b>Snapshot semantics.</b> Each read returns the latest persisted value; the host captures a snapshot at
/// <c>OpenAsync</c> and reuses it for the pipeline's lifetime. Mid-flight config changes are gated upstream by
/// the runtime state machine (runtime-states.md §config write lock) and never reach a running pipeline.
/// </para>
/// </summary>
public interface ICaptureConfigReader
{
    /// <summary>Current persisted <see cref="SourceConfig"/>. Never <c>null</c> — the config store seeds a first-run default.</summary>
    SourceConfig Current { get; }

    /// <summary>
    /// Forwarded from upstream <c>ISourceConfigStore.ConfigChanged</c>, letting media-plane components rebuild
    /// config-derived native resources (e.g. RtspServerHost recycles its port + media factory when RTSP/encoder/
    /// capture settings change). Handlers run on the writer's thread and must marshal off it before blocking
    /// (queue GStreamer ops onto the GLib main loop).
    /// </summary>
    event EventHandler<SourceConfig>? ConfigChanged;
}
