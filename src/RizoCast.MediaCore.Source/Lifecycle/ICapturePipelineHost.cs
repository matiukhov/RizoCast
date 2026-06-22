using System.Threading;
using System.Threading.Tasks;
using RizoCast.MediaCore.Source.Pipeline;

namespace RizoCast.MediaCore.Source.Lifecycle;

/// <summary>
/// Abstraction the <see cref="ICaptureLifecycle"/> implementation calls on refcount transitions across the
/// 0 ↔ N boundary, decoupling the refcount/grace state machine from GStreamer pipeline assembly.
///
/// <para>
/// <b>Per-source producers (<see href="../../../docs/adr/0042-multi-source-capture-pool.md">ADR-0042</see>).</b>
/// The host owns ONE producer per pool source (keyed by <c>sourceId</c>): a video-kind source builds only the
/// video chain, a mic-kind source only the audio chain (the ADR-0023 audio-gated-by-first-video valve is moot
/// per-source; A/V alignment now happens at the device compositor). Every method addressing a producer takes
/// the <c>sourceId</c>.
/// </para>
///
/// <para>
/// <b>Contract.</b> <see cref="OpenProducerAsync"/> blocks the acquire until the source's hardware is ready
/// (or fails fast); <see cref="CloseProducerAsync"/> blocks the grace-expired close until teardown;
/// <see cref="CloseAsync"/> tears down ALL producers. All methods run inside the lifecycle's gate, so the
/// implementation must not call back into <see cref="ICaptureLifecycle"/>.
/// </para>
/// </summary>
internal interface ICapturePipelineHost
{
    /// <summary>
    /// Opens the producer for <paramref name="sourceId"/> on the per-source 0 → 1 transition (video-kind builds
    /// the video chain, mic-kind the audio chain; ADR-0042). Unresolved id throws loudly (<c>view_source_unresolved</c>).
    /// </summary>
    Task OpenProducerAsync(string sourceId, CancellationToken cancellationToken);

    /// <summary>Closes the producer pipeline for <paramref name="sourceId"/>. Called when that source's 15-second grace timer expires with no active consumers.</summary>
    Task CloseProducerAsync(string sourceId);

    /// <summary>Closes EVERY open producer pipeline (config-change full recycle). Per-source recycle is W10.4.</summary>
    Task CloseAsync();

    /// <summary>
    /// Notify the host of the (<paramref name="sourceId"/>, <paramref name="consumerKind"/>) 0 → 1 transition.
    /// Refcount-only since W10.9 I3 (ADR-0057 (d)) — no kind builds a per-source consumer pipeline now (<c>"rtsp"</c>
    /// media via gst-rtsp-server device factories; <c>"compose"</c> via RawFanout registration in
    /// <c>DeviceMediaBinding</c>). The host still verifies the producer is up (fail loud over a starved appsrc)
    /// and logs; unknown kinds are warned + ignored.
    /// </summary>
    Task OpenBranch(string sourceId, string consumerKind, CancellationToken cancellationToken);

    /// <summary>Symmetric 1 → 0 notification for <see cref="OpenBranch"/>. Refcount-only logging since W10.9 I3.</summary>
    Task CloseBranch(string sourceId, string consumerKind);

    /// <summary>
    /// Inter-element channel name for <paramref name="sourceId"/>'s <c>intervideosink</c> dedicated to
    /// <paramref name="consumerKind"/>. Per ADR-0031 each kind gets its OWN inter branch off the producer's
    /// video tee, avoiding the multi-reader race that deadlocked <c>intervideosrc.SetState(Playing)</c>; per
    /// ADR-0042 the channel is also namespaced by the per-source GUID so pool sources never collide.
    ///
    /// <para>
    /// Stable for the producer's lifetime. Currently consumer-less (single-mount builder + preview branch both
    /// died in the Phase 10 rework), but the per-kind inter surface stays per ADR-0031: an unread sink costs only
    /// a latest-buffer drop, and a future wire consumer (Phase 11 virtual camera) re-attaches without a rebuild.
    /// </para>
    /// </summary>
    string VideoChannelFor(string sourceId, string consumerKind);

    /// <summary>Counterpart to <see cref="VideoChannelFor"/> for <paramref name="sourceId"/>'s per-kind <c>interaudiosink</c>.</summary>
    string AudioChannelFor(string sourceId, string consumerKind);

    /// <summary>
    /// The in-process zero-copy raw fan-out (<see cref="RawFanout"/>,
    /// <see href="../../../docs/adr/0043-inprocess-raw-fanout-composition.md">ADR-0043</see>) of
    /// <paramref name="sourceId"/>'s open VIDEO producer, or <c>null</c> if none is open. Device composition
    /// registers cell appsrcs through it. Side-typed because ids are unique only within a pool — the same id may
    /// name a video source AND a mic (ADR-0057 (a)), so a side-agnostic lookup could hand a video fanout to an
    /// audio caller (caps mismatch).
    /// </summary>
    RawFanout? GetVideoFanout(string sourceId);

    /// <summary>
    /// Audio-pool counterpart of <see cref="GetVideoFanout"/>: the <see cref="RawFanout"/> of
    /// <paramref name="sourceId"/>'s open mic producer, or <c>null</c>. Mic/track appsrcs MUST use this, never
    /// the video lookup — ids collide across pools (ADR-0057 (a)).
    /// </summary>
    RawFanout? GetAudioFanout(string sourceId);
}

/// <summary>No-op implementation (no GStreamer work) — a DI placeholder before the real
/// <c>CapturePipelineHost</c> and a test double.</summary>
internal sealed class NoopPipelineHost : ICapturePipelineHost
{
    public Task OpenProducerAsync(string sourceId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task CloseProducerAsync(string sourceId) => Task.CompletedTask;
    public Task CloseAsync() => Task.CompletedTask;
    public Task OpenBranch(string sourceId, string consumerKind, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task CloseBranch(string sourceId, string consumerKind) => Task.CompletedTask;

    // Inter-element channels are unused in the no-op host (and have no consumer in the device
    // model — kept on the contract per ADR-0031 kind set). Empty strings keep the contract
    // non-null without inventing a producer.
    public string VideoChannelFor(string sourceId, string consumerKind) => string.Empty;
    public string AudioChannelFor(string sourceId, string consumerKind) => string.Empty;

    // No producers in the no-op host, so there is never a fan-out (either side) to hand W10.3 composition pipelines.
    public RawFanout? GetVideoFanout(string sourceId) => null;
    public RawFanout? GetAudioFanout(string sourceId) => null;
}
