using System;
using System.Threading;
using Gst;
using Gst.App;
using Microsoft.Extensions.Logging;
using GstPipeline = Gst.Pipeline;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// In-process, <b>zero-copy</b> raw multi-reader fan-out
/// (<see href="../../../docs/adr/0043-inprocess-raw-fanout-composition.md">ADR-0043</see> §Decision 1).
/// Terminates ONE producer's raw chain (off the <c>video_tee</c>/<c>audio_tee</c>) in a single
/// <see cref="AppSink"/> and broadcasts every pulled <see cref="Gst.Buffer"/> to N registered consumer
/// <see cref="AppSrc"/>s — the per-device composition pipelines.
///
/// <para>
/// <b>Why a managed fan-out and not a gst <c>inter</c> pair.</b> A gst
/// <c>intervideosink</c>/<c>intervideosrc</c> pair is 1-writer-1-reader (a late-join
/// <c>SetState(PLAYING)</c> on a shared inter deadlocks forever, ADR-0031), so multi-reader through
/// inter is impossible. This sits beside the untouched 1-1 <c>{preview,rtsp}</c> inter pairs.
/// </para>
///
/// <para>
/// <b>Zero-FRAME-copy broadcast (ADR-0043 §Consequences).</b> <see cref="NewSample"/> pulls ONE
/// sample; EVERY consumer receives its OWN shallow <c>gst_buffer_copy</c> clone (none gets the original
/// — each clone carries a per-device rebased PTS, ADR-0060, and the pulled appsink buffer is not
/// writable). The clone shares the refcounted <c>GstMemory</c>, so no frame bytes are copied. One
/// wrapper per push is REQUIRED: <c>gst_app_src_push_buffer</c> is transfer-full, so pushing one
/// wrapper into N appsrcs transfers N ownerships while only one exists → <c>REFCOUNT &gt; 0</c> assert
/// → use-after-free → segfault. No in-place mutation of the pulled buffer (ADR-0035/0036); consumer-side
/// compositors rely on the rebased PTS to align cells in the device timeline.
/// </para>
///
/// <para>
/// <b>The producer must never stall on the fan-out.</b> The appsink is <c>Drop=true, MaxBuffers=1,
/// Sync=false</c>: when no consumer keeps up the appsink drops the latest buffer rather than
/// back-pressuring the producer's tee. Built at producer-open for EVERY source — even one no device
/// composes — as a harmless unread, dropping sink (ADR-0031).
/// </para>
///
/// <para>
/// <b>Failure cascade (ADR-0043 §Decision 4).</b> When the producer's hardware faults (raw chain
/// EOSes/errors) — via the appsink's own <see cref="AppSink.Eos"/> or an explicit
/// <see cref="SignalFault"/> — the fan-out pushes EOS to every consumer appsrc so each dependent device
/// pipeline faults, kicking its RTSP clients (ADR-0044). Sources/devices outside the dependency set are
/// untouched. After a fault <see cref="NewSample"/> is a no-op.
/// </para>
/// </summary>
internal sealed class RawFanout : IDisposable
{
    private readonly ILogger _logger;
    private readonly string _sourceId;

    /// <summary>Queue in front of the appsink — the element the producer links its tee branch into (mirrors the per-kind inter queues).</summary>
    private readonly Element _queue;

    /// <summary>The single raw-chain terminator. <c>Drop=true,MaxBuffers=1,Sync=false</c> so the producer never stalls on the fan-out.</summary>
    private readonly AppSink _appSink;

    /// <summary>One registered consumer: the device-composition <see cref="AppSrc"/> plus the optional
    /// per-device <see cref="DeviceRebaseState"/> (ADR-0060) applied before push. Null rebase = push
    /// verbatim (kept optional so a non-device consumer could register raw).</summary>
    private readonly record struct Consumer(AppSrc AppSrc, DeviceRebaseState? Rebase);

    /// <summary>
    /// Consumer registry as a COPY-ON-WRITE array. A fresh array is published (under
    /// <see cref="_consumersLock"/>) only at register/unregister; <see cref="NewSample"/> (the per-frame
    /// hot path) reads it with one lock-free volatile load, so a full-rate broadcast allocates nothing
    /// and never blocks a concurrent register. The published array is immutable, so iterating during a
    /// push can't observe a torn write. The lock is NEVER held across a <see cref="AppSrc.PushBuffer"/>
    /// (a slow consumer must not block registration).
    /// </summary>
    private volatile Consumer[] _consumers = System.Array.Empty<Consumer>();
    private readonly object _consumersLock = new();

    /// <summary>
    /// Teardown flag (0 = running, 1 = stopping). Checked at the top of <see cref="NewSample"/> AND
    /// again just before the push loop (two-check): set by <see cref="OnPipelineClosing"/> via
    /// <see cref="ProducerEntry.SourceCleanups"/> BEFORE the producer NULLs, so the appsink streaming
    /// thread stops pushing into consumers that may be tearing down.
    /// </summary>
    private int _stopped;

    /// <summary>
    /// Fault latch (0 = healthy, 1 = faulted). Set by <see cref="SignalFault"/> or the appsink's own
    /// EOS; once set, <see cref="NewSample"/> is a no-op and the EOS cascade has already been pushed
    /// to every consumer (ADR-0043 §Decision 4).
    /// </summary>
    private int _faulted;

    /// <param name="sourceId">The pool source id this fan-out terminates — names the appsink uniquely.</param>
    /// <param name="logger">Borrowed host logger.</param>
    /// <exception cref="InvalidOperationException">A required GStreamer element could not be created (bundle whitelist gap).</exception>
    public RawFanout(string sourceId, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceId);
        ArgumentNullException.ThrowIfNull(logger);
        _sourceId = sourceId;
        _logger = logger;
        OnPipelineClosing = HandlePipelineClosing;

        // Leaky queue decouples the producer's tee cadence from the appsink pull; with the dropping
        // appsink it guarantees the producer never blocks on the fan-out. Named per source so two
        // producers' fan-out branches never collide in the pipeline element registry.
        _queue = ElementFactory.Make("queue", $"compose_queue_{sourceId}")
            ?? throw new InvalidOperationException("Failed to create 'queue' for compose fan-out branch.");
        _queue.Prop("leaky", 2); // downstream-leaky — drop oldest rather than block the tee
        _queue.Prop("max-size-buffers", (uint)1);
        _queue.Prop("max-size-bytes", (uint)0);
        _queue.Prop("max-size-time", 0UL);

        _appSink = new AppSink($"compose_appsink_{sourceId}")
        {
            EmitSignals = true,
            // Live raw consumer; the producer paces the stream, so the appsink must not re-clock.
            Sync = false,
            // Single-buffer: with no/slow consumers the appsink keeps only the latest frame.
            MaxBuffers = 1u,
        };
        // drop=true via Prop, NOT the AppSink.Drop CLR property (the fork marks it [Obsolete]). With
        // max-buffers=1 this discards the older frame when consumers don't keep up, so the producer's
        // tee never back-pressures.
        _appSink.Prop("drop", true);
        // async=false so the appsink does not gate the producer's PAUSED→PLAYING preroll (matches the
        // producer's inter-sink/level-fakesink async=false intent).
        _appSink.Prop("async", false);

        _appSink.NewSample += (_, args) => { args.RetVal = NewSample(); };
        // The appsink's own EOS = the producer's raw chain ended (hardware fault, ADR-0042 §4) →
        // cascade EOS to every consumer (ADR-0043 §Decision 4).
        _appSink.Eos += (_, _) => SignalFault();
    }

    /// <summary>
    /// Element the producer links its <c>video_tee</c>/<c>audio_tee</c> request pad into (the queue's
    /// static <c>sink</c> pad). Mirrors how the producer links its per-kind inter queues via
    /// <see cref="!:CapturePipelineHost.LinkTeeToBranch"/>.
    /// </summary>
    public Element Head => _queue;

    /// <summary>
    /// Raw caps currently negotiated on the appsink's sink pad — the exact format of the buffers this
    /// fan-out broadcasts. A consumer <see cref="AppSrc"/> MUST advertise these same caps, else its
    /// downstream cannot negotiate (e.g. a mic appsrc feeding <c>deinterleave</c> errors
    /// <c>not-negotiated</c> at preroll without them). Null before the producer reaches PLAYING / first
    /// caps event; device wiring runs after the producer opens, so by then caps are set. The returned
    /// <see cref="Gst.Caps"/> is owned by the caller (must be disposed).
    /// </summary>
    public Caps? NegotiatedCaps
    {
        get
        {
            using var pad = _appSink.GetStaticPad("sink");
            return pad?.CurrentCaps;
        }
    }

    /// <summary>
    /// Cleanup hook registered into the producer's <see cref="ProducerEntry.SourceCleanups"/> — sets
    /// the teardown flag so the appsink streaming thread stops pushing into consumers before the
    /// producer pipeline goes to NULL (mirrors the bridge pattern, ADR-0035/0036/0056 §Decision 3).
    /// </summary>
    public Action OnPipelineClosing { get; }

    /// <summary>
    /// Add the fan-out's <c>queue → appsink</c> branch to <paramref name="pipeline"/> and link it.
    /// The caller then links the producer's tee request pad → <see cref="Head"/>. Must run once,
    /// before the producer reaches PLAYING.
    /// </summary>
    public void AddTo(GstPipeline pipeline)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        pipeline.Add(_queue, _appSink);
        if (!_queue.Link(_appSink))
        {
            throw new InvalidOperationException("RawFanout branch link (queue → appsink) failed.");
        }
    }

    /// <summary>
    /// Register a per-device composition <see cref="AppSrc"/> as a consumer of this source's raw frames,
    /// with the optional per-device <see cref="DeviceRebaseState"/> (ADR-0060) that rebases its buffers'
    /// PTS/DTS before push. Idempotent. If the fan-out has already faulted, the new consumer is
    /// immediately EOS'd so it observes the same cascade rather than hanging.
    /// </summary>
    public void RegisterConsumer(AppSrc appsrc, DeviceRebaseState? rebase = null)
    {
        ArgumentNullException.ThrowIfNull(appsrc);
        // Fault-check MUST be inside _consumersLock: SignalFault snapshots the consumer list under the
        // same lock, so checking _faulted here makes register-vs-fault mutually exclusive. Checking it
        // outside the lock is a TOCTOU race — SignalFault could snapshot (without this appsrc) between
        // an out-of-lock check and the Add, leaving a consumer that never receives frames NOR EOS.
        lock (_consumersLock)
        {
            if (Volatile.Read(ref _faulted) != 0)
            {
                // Already cascaded — a late joiner must see EOS, not block. Best-effort (teardown races).
                try { appsrc.EndOfStream(); } catch { /* consumer may already be tearing down */ }
                return;
            }
            if (IndexOfConsumer(_consumers, appsrc) < 0)
            {
                // Copy-on-write append: publish a fresh array so the lock-free reader in NewSample
                // never sees a partially-built list.
                var next = new Consumer[_consumers.Length + 1];
                System.Array.Copy(_consumers, next, _consumers.Length);
                next[^1] = new Consumer(appsrc, rebase);
                _consumers = next;
            }
        }
    }

    /// <summary>Index of the consumer whose <see cref="Consumer.AppSrc"/> is <paramref name="appsrc"/>, or -1.</summary>
    private static int IndexOfConsumer(Consumer[] consumers, AppSrc appsrc)
    {
        for (var i = 0; i < consumers.Length; i++)
        {
            if (ReferenceEquals(consumers[i].AppSrc, appsrc))
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>Unregister a previously-registered consumer (its device pipeline is recycling/closing). No-op if absent.</summary>
    public void UnregisterConsumer(AppSrc appsrc)
    {
        ArgumentNullException.ThrowIfNull(appsrc);
        lock (_consumersLock)
        {
            var idx = IndexOfConsumer(_consumers, appsrc);
            if (idx < 0)
            {
                return;
            }
            if (_consumers.Length == 1)
            {
                _consumers = System.Array.Empty<Consumer>();
                return;
            }
            // Copy-on-write remove: publish a fresh array minus the entry at idx.
            var next = new Consumer[_consumers.Length - 1];
            System.Array.Copy(_consumers, 0, next, 0, idx);
            System.Array.Copy(_consumers, idx + 1, next, idx, _consumers.Length - idx - 1);
            _consumers = next;
        }
    }

    /// <summary>
    /// Pull one raw frame and push a per-consumer rebased shallow clone (zero-frame-copy preserved,
    /// ADR-0060) to every registered consumer. Returns the <see cref="FlowReturn"/> for the appsink's
    /// <c>new-sample</c> signal. Tolerates teardown + per-consumer Flushing/Eos and never lets an
    /// exception escape the streaming thread.
    /// </summary>
    private FlowReturn NewSample()
    {
        // Two-check teardown/fault gate (mirrors FaceBlurBridge): top-of-handler short-circuit so the
        // streaming thread stops touching consumers the moment the producer begins tearing down.
        if (Volatile.Read(ref _stopped) != 0 || Volatile.Read(ref _faulted) != 0)
        {
            return FlowReturn.Ok;
        }
        try
        {
            using var sample = _appSink.PullSample();
            if (sample is null)
            {
                // PullSample returns null on EOS — the producer's chain ended; cascade.
                SignalFault();
                return FlowReturn.Eos;
            }
            using var buf = sample.Buffer;
            if (buf is null)
            {
                return FlowReturn.Ok;
            }

            // Second check, right before the push loop (the FaceBlurBridge two-check): the flag may
            // have been set while PullSample blocked.
            if (Volatile.Read(ref _stopped) != 0 || Volatile.Read(ref _faulted) != 0)
            {
                return FlowReturn.Ok;
            }

            // Lock-free copy-on-write read: one volatile load, no per-frame allocation. The published
            // array is immutable (register/unregister swap a fresh array under the lock), so a slow
            // consumer's PushBuffer below never blocks a concurrent register/unregister (charter risk).
            var snapshot = _consumers;
            if (snapshot.Length == 0)
            {
                // No consumers — pull + dispose only (no accumulation, no leak); the dropping
                // appsink keeps the producer flowing. `using` disposes the wrapper on return.
                return FlowReturn.Ok;
            }

            // Broadcast. EVERY consumer gets its OWN CopyRegion clone — NOT the original `buf`: each clone
            // carries a per-DEVICE rebased PTS (ADR-0060), and the original buffer is not writable (held
            // by the sample). CopyRegion(ALL) is SHALLOW — the clone shares the refcounted GstMemory, so
            // no frame bytes are copied (zero-frame-copy, ADR-0043); only the small buffer struct (incl.
            // the rewritten PTS) is cloned. ONE wrapper may be pushed into ONE appsrc only
            // (gst_app_src_push_buffer is transfer-full) — pushing the SAME wrapper into N appsrcs
            // underflows the refcount (segfault), so each consumer gets its own clone.
            for (var i = 0; i < snapshot.Length; i++)
            {
                var consumer = snapshot[i];
                // CopyRegion(FLAGS|TIMESTAMPS|META|MEMORY, 0, -1) == gst_buffer_copy (GST_BUFFER_COPY_ALL).
                var clone = buf.CopyRegion(
                    BufferCopyFlags.Flags | BufferCopyFlags.Timestamps | BufferCopyFlags.Meta | BufferCopyFlags.Memory,
                    0, unchecked((ulong)-1L));
                // Rebase the clone's PTS/DTS to this consumer's device timeline (ADR-0060). Per-consumer
                // because one source can feed several devices, each with its own offset. Apply returns
                // false while the device is still collecting its lanes' first buffers (cold-connect
                // latch-on-latest-lane, ADR-0060) — drop the clone so no lane leads (the device appsrc
                // starts one buffer-period later, once all lanes are present).
                if (consumer.Rebase is not null && !consumer.Rebase.Apply(clone, consumer.AppSrc.Handle))
                {
                    clone.Dispose();
                    continue;
                }
                FlowReturn flow;
                try
                {
                    flow = consumer.AppSrc.PushBuffer(clone);
                }
                finally
                {
                    // Release the clone's wrapper promptly (deterministic, not finalizer-drain).
                    // PushBuffer is transfer-full, so this disposes only the managed wrapper after
                    // native ownership transferred.
                    clone.Dispose();
                }
                // Flushing/Eos are normal while a single consumer's device pipeline tears down — they
                // must NOT abort the broadcast to the other consumers, so they are swallowed per-push.
                if (flow is not (FlowReturn.Ok or FlowReturn.Flushing or FlowReturn.Eos))
                {
                    _logger.LogDebug(
                        "compose-fanout consumer push returned {Flow} · source={Source} — consumer will fault on its own bus",
                        flow, _sourceId);
                }
            }

            return FlowReturn.Ok;
        }
        catch (Exception ex)
        {
            // Return Ok, NOT Error: the fan-out appsink is a side branch off the producer's tee.
            // Returning Error would post ERROR on the PRODUCER's bus and fault the whole producer
            // pipeline — violating "the producer must never fault on the fan-out". A per-frame handler
            // fault is isolated: log and drop the frame. (Contrast the on-path bridges, which DO return
            // Error because a fault there should fault their pipeline.)
            _logger.LogWarning(ex, "compose-fanout sample handler threw · source={Source} — dropping frame", _sourceId);
            return FlowReturn.Ok;
        }
    }

    /// <summary>
    /// Fault the fan-out (ADR-0043 §Decision 4): latch the fault flag and push EOS to every registered
    /// consumer appsrc so each dependent device pipeline observes EOS and faults. Idempotent — the
    /// first caller wins (CAS), subsequent calls (e.g. both appsink EOS and an explicit host signal)
    /// are no-ops. Called from the appsink's EOS handler (streaming thread) and from the host when the
    /// producer's hardware faults.
    /// </summary>
    public void SignalFault()
    {
        // CAS so the cascade runs exactly once even if appsink-EOS and an explicit SignalFault race.
        if (Interlocked.CompareExchange(ref _faulted, 1, 0) != 0)
        {
            return;
        }

        _logger.LogWarning("compose-fanout fault — cascading EOS to consumers · source={Source}", _sourceId);

        // Read under the lock to stay mutually exclusive with RegisterConsumer's in-lock _faulted
        // check: either a late joiner is already in this snapshot, or it sees _faulted and self-EOSes.
        Consumer[] snapshot;
        lock (_consumersLock)
        {
            snapshot = _consumers;
        }
        foreach (var consumer in snapshot)
        {
            // Best-effort: a consumer may already be tearing down (its own EndOfStream/Null races us).
            try { consumer.AppSrc.EndOfStream(); } catch { /* dependent pipeline already closing */ }
        }
    }

    private void HandlePipelineClosing() => Volatile.Write(ref _stopped, 1);

    /// <summary>
    /// Stop flag + drop the managed consumer references. The two pipeline elements (queue + appsink)
    /// are owned by the producer pipeline once <see cref="AddTo"/> ran and are released by its
    /// disposal, so they are NOT disposed here (mirrors <see cref="!:FaceBlurBridge.Dispose"/>).
    /// </summary>
    public void Dispose()
    {
        Volatile.Write(ref _stopped, 1);
        lock (_consumersLock)
        {
            _consumers = System.Array.Empty<Consumer>();
        }
    }
}
