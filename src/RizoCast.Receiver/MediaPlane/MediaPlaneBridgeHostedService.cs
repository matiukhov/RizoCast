using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Receiver;
using RizoCast.MediaCore.Receiver.Branching;
using RizoCast.MediaCore.Receiver.Ingest;
using RizoCast.Receiver.Runtime;

namespace RizoCast.Receiver.MediaPlane;

/// <summary>
/// Bridges <see cref="IRtspIngestPipeline"/> events to <see cref="ReceiverRuntimeState"/>
/// so the runtime-status snapshot stays current without the W2.4 orchestrator owning this glue.
///
/// <para>
/// <b>Scope.</b> Subscribes to <see cref="IRtspIngestPipeline.MediaFactsResolved"/> and
/// <see cref="IRtspIngestPipeline.Faulted"/> (plus the branch-manager fault). Media facts
/// mirror in via <see cref="ReceiverRuntimeState.PublishMediaFacts"/>. A <b>mid-runtime</b>
/// fault (Source dies while Running — the orchestrator owns only operator-initiated
/// transitions, so it's uninvolved) is the bridge's job: record the breadcrumb
/// (<see cref="ReceiverRuntimeState.PublishFault"/>), drive Running → Failed
/// (<see cref="ReceiverRuntimeState.MarkFailed"/>) so the WS-driven WebClient reacts
/// (ADR-0047 follow-up), and auto-disconnect the dead RTSP session.
/// </para>
///
/// <para>
/// <b>Why a hosted service.</b> Predictable start/stop boundary tied to host lifetime, with
/// subscribe/unsubscribe in one place — vs. a constructor subscription that would bind to
/// whichever consumer activates first.
/// </para>
/// </summary>
internal sealed class MediaPlaneBridgeHostedService : IHostedService
{
    private static readonly EventId BridgeSubscribedEvent = new(7400, "Bridge-subscribed");
    private static readonly EventId BridgeFactsPublishedEvent = new(7401, "Bridge-facts-published");
    private static readonly EventId BridgeFaultPublishedEvent = new(7402, "Bridge-fault-published");

    private readonly IRtspIngestPipeline _ingest;
    private readonly IBranchManager _branches;
    private readonly ReceiverRuntimeState _runtimeState;
    private readonly ILogger<MediaPlaneBridgeHostedService> _logger;

    public MediaPlaneBridgeHostedService(
        IRtspIngestPipeline ingest,
        IBranchManager branches,
        ReceiverRuntimeState runtimeState,
        ILogger<MediaPlaneBridgeHostedService> logger)
    {
        _ingest = ingest;
        _branches = branches;
        _runtimeState = runtimeState;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ingest.MediaFactsResolved += OnMediaFactsResolved;
        _ingest.Faulted += OnIngestFaulted;
        _branches.Faulted += OnBranchFaulted;
        _logger.Log(LogLevel.Information, BridgeSubscribedEvent,
            exception: null,
            state: 0,
            formatter: (_, _) => "media-plane-bridge subscribed to ingest + branch events");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _ingest.MediaFactsResolved -= OnMediaFactsResolved;
        _ingest.Faulted -= OnIngestFaulted;
        _branches.Faulted -= OnBranchFaulted;
        return Task.CompletedTask;
    }

    private void OnMediaFactsResolved(object? sender, MediaFactsSnapshot facts)
    {
        _runtimeState.PublishMediaFacts(facts);
        _logger.Log(LogLevel.Information, BridgeFactsPublishedEvent,
            exception: null,
            state: (facts.Video?.EncodingName ?? "<none>", facts.Audio.Length),
            formatter: (s, _) => $"media-plane-bridge · facts published · video={s.Item1} audioPads={s.Item2}");
    }

    private void OnIngestFaulted(object? sender, IngestFault fault)
    {
        // Suppress fault when no longer Running. The orchestrator sets Stopping at the start
        // of its Stop sequence (before stop-branches → teardown-rtsp); when _ingest.StopAsync
        // walks the pipeline down, the bus posts EOS → fault classification — expected
        // teardown, not a real fault. Race: outer state=Stopping but inner IngestState still
        // Running (inner only transitions later in the orchestrator walk). Checking the outer
        // state here avoids spurious rtsp_unexpected_eos at teardown.
        var currentState = _runtimeState.Current.State;
        if (currentState != ReceiverRuntimeStateValue.Running)
        {
            _logger.LogInformation(
                "media-plane-bridge · ingest fault suppressed · runtime state={State} · code={Code} · {Message}",
                currentState, fault.Code, fault.Message);
            return;
        }

        // Ingest faults (bus worker after PLAYING, or StartAsync's pre-PLAYING failure path)
        // both attribute to DeriveMediaFacts — the step active when ingest is the failing layer.
        _runtimeState.PublishFault(fault.Code, fault.Message, ReceiverPipelineStep.DeriveMediaFacts);

        // Drive Running → Failed. PublishFault only records the breadcrumb + clears stale
        // media facts; it deliberately leaves State alone. On a mid-runtime fault the
        // orchestrator is uninvolved, so without this State sticks at Running forever — and
        // since the WebClient is driven entirely off runtime.state over the status WS
        // (RuntimeControls.tsx), the UI would keep showing "playing" with no error (the
        // "UI hangs in Play" bug). MarkFailed is a no-op if already Failed, so the root-cause
        // breadcrumb sticks; the WS push flips Stop→Start + shows the lastError banner.
        _runtimeState.MarkFailed(fault.Code, fault.Message, ReceiverPipelineStep.DeriveMediaFacts);

        _logger.Log(LogLevel.Warning, BridgeFaultPublishedEvent,
            exception: null,
            state: (fault.Code, fault.Message),
            formatter: (s, _) => $"media-plane-bridge · fault published · code={s.Item1} · {s.Item2}");

        TriggerAutoDisconnect(fault, "ingest");
    }

    private void OnBranchFaulted(object? sender, IngestFault fault)
    {
        // Same teardown-suppression guard as OnIngestFaulted. The keyframe-confirmation
        // timeout is the only branch-fault source today (armed at video pad attach, cancelled
        // at parser.src gate pass or graceful stop), so this branch is mostly defensive.
        var currentState = _runtimeState.Current.State;
        if (currentState != ReceiverRuntimeStateValue.Running)
        {
            _logger.LogInformation(
                "media-plane-bridge · branch fault suppressed · runtime state={State} · code={Code} · {Message}",
                currentState, fault.Code, fault.Message);
            return;
        }

        // Branch faults are post-PLAYING (pipeline already settled at Running), so attribute
        // to VerifyBranches — the step owning "branches produced their first output" (timeout
        // fires when cmafmux_video never confirms a first keyframe, ADR-0033 §Consequences-
        // Timeout). The orchestrator's VerifyBranches is a quick sanity check; real
        // verification happens asynchronously here.
        _runtimeState.PublishFault(fault.Code, fault.Message, ReceiverPipelineStep.VerifyBranches);

        // Flip Running → Failed, same reason as OnIngestFaulted (see there). No-op if already Failed.
        _runtimeState.MarkFailed(fault.Code, fault.Message, ReceiverPipelineStep.VerifyBranches);

        _logger.Log(LogLevel.Warning, BridgeFaultPublishedEvent,
            exception: null,
            state: (fault.Code, fault.Message),
            formatter: (s, _) => $"media-plane-bridge · branch fault published · code={s.Item1} · {s.Item2}");

        TriggerAutoDisconnect(fault, "branch");
    }

    /// <summary>
    /// Auto-disconnect on any media-plane fault: fire-and-forget
    /// <see cref="IRtspIngestPipeline.StopAsync"/> to close the RTSP connection and drain
    /// branch EOS without waiting for the operator. Runtime state stays <c>Failed</c>
    /// (LastError preserved); only the GStreamer pipeline is torn down. Idempotent — a
    /// concurrent operator <c>/api/runtime/stop</c> also calls <c>_ingest.StopAsync</c> and
    /// the second is a no-op (<see cref="IRtspIngestPipeline.StopAsync"/> idempotency contract).
    /// </summary>
    private void TriggerAutoDisconnect(IngestFault fault, string source)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _ingest.StopAsync(CancellationToken.None).ConfigureAwait(false);
                _logger.LogInformation(
                    "media-plane-bridge · auto-disconnect after {Source} fault · code={Code} · RTSP teardown completed",
                    source, fault.Code);
            }
            catch (Exception ex)
            {
                // Swallow but record — must not crash the bridge or shadow the original
                // fault. Operator's manual /stop is the fallback.
                _logger.LogWarning(ex,
                    "media-plane-bridge · auto-disconnect after {Source} fault threw · code={Code} · operator should call /api/runtime/stop manually",
                    source, fault.Code);
            }
        });
    }
}
