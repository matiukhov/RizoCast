using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Receiver;

namespace RizoCast.Receiver.Runtime;

/// <summary>
/// Thread-safe owner of the Receiver runtime state machine. Mirror of
/// <c>RizoCast.Source.Runtime.SourceRuntimeState</c>: lock-free reads on an immutable
/// <see cref="ReceiverRuntimeStatus"/> snapshot, writes serialized through a
/// <see cref="SemaphoreSlim"/>, <see cref="StateChanged"/> fired inside the lock so
/// subscribers see a consistent sequence. The orchestrator drives transitions via
/// <see cref="TryTransitionTo"/>, breadcrumbs via <see cref="SetStep"/>, and parks at
/// <see cref="ReceiverRuntimeStateValue.Failed"/> via <see cref="MarkFailed"/>;
/// <see cref="Publish"/>/<see cref="SyncFromConfig"/>/<see cref="PublishMediaFacts"/>/<see cref="PublishFault"/>
/// handle orthogonal updates (initial snapshot, config sync, media-plane bridge).
/// </summary>
public sealed class ReceiverRuntimeState : IReceiverRuntimeStateProvider
{
    private static readonly EventId TransitionEvent = new(3201, nameof(TryTransitionTo));
    private static readonly EventId RejectedTransitionEvent = new(3202, nameof(TryTransitionTo) + "-rejected");
    private static readonly EventId StepEvent = new(3203, nameof(SetStep));
    private static readonly EventId FailedEvent = new(3204, nameof(MarkFailed));

    private readonly ILogger<ReceiverRuntimeState> _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private ReceiverRuntimeStatus _current;

    public ReceiverRuntimeState(ILogger<ReceiverRuntimeState> logger)
    {
        _logger = logger;
        _current = BuildInitialSnapshot();
    }

    public ReceiverRuntimeStatus Current => Volatile.Read(ref _current);

    public event EventHandler<ReceiverRuntimeStatus>? StateChanged;

    /// <summary>
    /// Replaces the current snapshot with <paramref name="next"/>. Used for non-state-machine
    /// mutations: startup initial publish, and <see cref="SourceProxy.SourceApiProxyClient"/>
    /// source-link reachability updates. Bypasses <see cref="AllowedTransitions"/>; state
    /// transitions go through <see cref="TryTransitionTo"/> instead.
    /// </summary>
    public ReceiverRuntimeStatus Publish(ReceiverRuntimeStatus next)
    {
        ArgumentNullException.ThrowIfNull(next);

        _writeLock.Wait();
        try
        {
            Volatile.Write(ref _current, next);
            StateChanged?.Invoke(this, next);
            return next;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Re-seeds branch enable flags from the latest <see cref="ReceiverConfig"/> on every
    /// <see cref="IReceiverConfigStore.ConfigChanged"/>, keeping
    /// <see cref="RecordingBranchStatus.Enabled"/>/<see cref="DashBranchStatus.Enabled"/>
    /// aligned with config without a full runtime transition. Branch <c>State</c> is left
    /// as-is; the orchestrator sets running/failed once it owns the branch lifecycle.
    /// </summary>
    public ReceiverRuntimeStatus SyncFromConfig(ReceiverConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _writeLock.Wait();
        try
        {
            var previous = _current;
            var snapshot = previous with
            {
                Recording = previous.Recording with { Enabled = config.Recording.Enabled },
                Dash = previous.Dash with { Enabled = config.Dash.Enabled },
                // Surface the built effective API URL; scheme derives from secure-mode
                // (Tls != null), ADR-0055.
                SourceLink = previous.SourceLink with { ApiBaseUrl = config.Source.BuildApiBaseUrl(config.Tls != null) },
            };
            Volatile.Write(ref _current, snapshot);
            StateChanged?.Invoke(this, snapshot);
            return snapshot;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Pushes the live-RTSP-derived <see cref="MediaFactsSnapshot"/> into the snapshot.
    /// Called by <c>MediaPlaneBridgeHostedService</c> when
    /// <c>IRtspIngestPipeline.MediaFactsResolved</c> fires. Does NOT change
    /// <see cref="ReceiverRuntimeStatus.State"/> (the orchestrator owns transitions); only
    /// mutates <see cref="ReceiverRuntimeStatus.MediaFacts"/> so
    /// <c>GET /api/runtime/status</c> reflects the actual RTSP facts.
    /// </summary>
    public ReceiverRuntimeStatus PublishMediaFacts(MediaFactsSnapshot? facts)
    {
        _writeLock.Wait();
        try
        {
            var snapshot = _current with { MediaFacts = facts };
            Volatile.Write(ref _current, snapshot);
            StateChanged?.Invoke(this, snapshot);
            return snapshot;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Records a session-fatal ingest fault: sets <see cref="ReceiverRuntimeStatus.LastError"/>
    /// and clears <see cref="ReceiverRuntimeStatus.MediaFacts"/> (the fault invalidates the
    /// prior session's pad list). Does NOT flip
    /// <see cref="ReceiverRuntimeStatus.State"/> to <see cref="ReceiverRuntimeStateValue.Failed"/>;
    /// callers needing the machine to leave its current state pair this with
    /// <see cref="MarkFailed"/> (e.g. <c>MediaPlaneBridgeHostedService</c> on a mid-runtime
    /// Source-death fault, so the WS-driven WebClient reacts). Breadcrumb is sticky until the
    /// next <c>runtime/start</c>.
    /// </summary>
    public ReceiverRuntimeStatus PublishFault(string errorCode, string message, ReceiverPipelineStep? step)
    {
        ArgumentException.ThrowIfNullOrEmpty(errorCode);
        ArgumentException.ThrowIfNullOrEmpty(message);

        _writeLock.Wait();
        try
        {
            var snapshot = _current with
            {
                LastError = new ReceiverLastError
                {
                    Code = errorCode,
                    Message = message,
                    OccurredAt = DateTimeOffset.UtcNow,
                    PipelineStep = step,
                },
                MediaFacts = null,
            };
            Volatile.Write(ref _current, snapshot);
            StateChanged?.Invoke(this, snapshot);
            return snapshot;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Attempts to move from the current state to <paramref name="next"/>. Throws on
    /// disallowed transitions per <see cref="AllowedTransitions"/>; returns the new
    /// snapshot on success and raises <see cref="StateChanged"/> after publish.
    /// </summary>
    /// <exception cref="ReceiverAlreadyRunningException"><c>Running → Starting</c> attempted.</exception>
    /// <exception cref="ReceiverInvalidTransitionException">Any other disallowed move.</exception>
    public ReceiverRuntimeStatus TryTransitionTo(
        ReceiverRuntimeStateValue next,
        ReceiverPipelineStep? pipelineStep = null,
        ReceiverLastError? lastError = null)
    {
        _writeLock.Wait();
        try
        {
            var previous = _current;
            var allowed = AllowedTransitions.TryGetValue(previous.State, out var nexts) && nexts.Contains(next);
            if (!allowed)
            {
                _logger.Log(LogLevel.Warning, RejectedTransitionEvent, RejectedState(previous.State, next),
                    exception: null, FormatRejected);

                if (previous.State == ReceiverRuntimeStateValue.Running && next == ReceiverRuntimeStateValue.Starting)
                {
                    throw new ReceiverAlreadyRunningException();
                }

                throw new ReceiverInvalidTransitionException(previous.State.ToString(), next.ToString());
            }

            // Entering Idle clears BOTH the sticky LastError breadcrumb (operator
            // acknowledged the failure by stopping) AND MediaFacts (a fresh /start re-derives
            // facts from RTSP; stale facts would mislead the UI). Clearing facts explicitly
            // here gives a deterministic post-stop shape — the bridge's PublishFault firing
            // during teardown is non-deterministic. Every other transition preserves the
            // prior breadcrumb unless the caller supplies a new one (Failed usually does;
            // intermediate Starting/Stopping steps don't).
            var snapshot = new ReceiverRuntimeStatus
            {
                State = next,
                Since = DateTimeOffset.UtcNow,
                PipelineStep = pipelineStep,
                LastError = lastError ?? (next == ReceiverRuntimeStateValue.Idle ? null : previous.LastError),
                MediaFacts = next == ReceiverRuntimeStateValue.Idle ? null : previous.MediaFacts,
                Recording = previous.Recording,
                Dash = previous.Dash,
                SourceLink = previous.SourceLink,
            };

            Volatile.Write(ref _current, snapshot);

            _logger.Log(LogLevel.Information, TransitionEvent, TransitionState(previous.State, next, pipelineStep),
                exception: null, FormatTransition);

            StateChanged?.Invoke(this, snapshot);
            return snapshot;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Updates <see cref="ReceiverRuntimeStatus.PipelineStep"/> without changing the outer
    /// state — used by the orchestrator while walking the <see cref="ReceiverPipelineStep"/>
    /// sequence inside <c>Starting</c>/<c>Stopping</c>. Refreshes
    /// <see cref="ReceiverRuntimeStatus.Since"/> so the WebClient's "step for N seconds"
    /// badge latches onto each sub-step.
    /// </summary>
    public ReceiverRuntimeStatus SetStep(ReceiverPipelineStep step)
    {
        _writeLock.Wait();
        try
        {
            var previous = _current;
            var snapshot = previous with
            {
                PipelineStep = step,
                Since = DateTimeOffset.UtcNow,
            };
            Volatile.Write(ref _current, snapshot);

            _logger.Log(LogLevel.Debug, StepEvent,
                new[] { new KeyValuePair<string, object?>("step", step.ToString()) },
                exception: null,
                (s, _) => $"Runtime step: {s[0].Value}");

            StateChanged?.Invoke(this, snapshot);
            return snapshot;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Park the machine in <see cref="ReceiverRuntimeStateValue.Failed"/> with the supplied
    /// error breadcrumb. No-op if already <see cref="ReceiverRuntimeStateValue.Failed"/> —
    /// the original breadcrumb wins (preserves root-cause visibility when a secondary
    /// teardown failure piles on after the original fault). Bypasses
    /// <see cref="AllowedTransitions"/> intentionally: a fault can land from any state,
    /// including <c>Stopping</c> where the table would otherwise reject Failed.
    /// </summary>
    public ReceiverRuntimeStatus MarkFailed(string errorCode, string message, ReceiverPipelineStep? step)
    {
        ArgumentException.ThrowIfNullOrEmpty(errorCode);
        ArgumentException.ThrowIfNullOrEmpty(message);

        _writeLock.Wait();
        try
        {
            var previous = _current;
            if (previous.State == ReceiverRuntimeStateValue.Failed)
            {
                // Root cause sticks — a secondary teardown failure must not overwrite the
                // operator-actionable breadcrumb.
                return previous;
            }

            var snapshot = previous with
            {
                State = ReceiverRuntimeStateValue.Failed,
                Since = DateTimeOffset.UtcNow,
                PipelineStep = step,
                LastError = new ReceiverLastError
                {
                    Code = errorCode,
                    Message = message,
                    OccurredAt = DateTimeOffset.UtcNow,
                    PipelineStep = step,
                },
            };
            Volatile.Write(ref _current, snapshot);

            _logger.Log(LogLevel.Error, FailedEvent,
                new[]
                {
                    new KeyValuePair<string, object?>("from", previous.State.ToString()),
                    new KeyValuePair<string, object?>("code", errorCode),
                    new KeyValuePair<string, object?>("step", step?.ToString()),
                },
                exception: null,
                (s, _) => $"Runtime failed from {s[0].Value} · code={s[1].Value} · step={s[2].Value ?? "(null)"}");

            StateChanged?.Invoke(this, snapshot);
            return snapshot;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Transition rules. Mirror of Source's table: Idle has no Failed arm (failures
    /// originate inside transitions); Starting/Stopping flow through Failed rather than
    /// directly to Idle so the pipeline-step breadcrumb is preserved; Failed has no shortcut
    /// to Running.
    /// </summary>
    private static readonly IReadOnlyDictionary<ReceiverRuntimeStateValue, IReadOnlySet<ReceiverRuntimeStateValue>>
        AllowedTransitions = new Dictionary<ReceiverRuntimeStateValue, IReadOnlySet<ReceiverRuntimeStateValue>>
        {
            [ReceiverRuntimeStateValue.Idle] = new HashSet<ReceiverRuntimeStateValue>
            {
                ReceiverRuntimeStateValue.Starting,
            },
            [ReceiverRuntimeStateValue.Starting] = new HashSet<ReceiverRuntimeStateValue>
            {
                ReceiverRuntimeStateValue.Running,
                ReceiverRuntimeStateValue.Failed,
            },
            [ReceiverRuntimeStateValue.Running] = new HashSet<ReceiverRuntimeStateValue>
            {
                ReceiverRuntimeStateValue.Stopping,
                ReceiverRuntimeStateValue.Failed,
            },
            [ReceiverRuntimeStateValue.Stopping] = new HashSet<ReceiverRuntimeStateValue>
            {
                ReceiverRuntimeStateValue.Idle,
                ReceiverRuntimeStateValue.Failed,
            },
            [ReceiverRuntimeStateValue.Failed] = new HashSet<ReceiverRuntimeStateValue>
            {
                ReceiverRuntimeStateValue.Starting,
                ReceiverRuntimeStateValue.Idle,
            },
        };

    private static IReadOnlyList<KeyValuePair<string, object?>> TransitionState(
        ReceiverRuntimeStateValue from,
        ReceiverRuntimeStateValue to,
        ReceiverPipelineStep? step) => new[]
    {
        new KeyValuePair<string, object?>("from", from.ToString()),
        new KeyValuePair<string, object?>("to", to.ToString()),
        new KeyValuePair<string, object?>("pipelineStep", step?.ToString()),
    };

    private static IReadOnlyList<KeyValuePair<string, object?>> RejectedState(
        ReceiverRuntimeStateValue from,
        ReceiverRuntimeStateValue to) => new[]
    {
        new KeyValuePair<string, object?>("from", from.ToString()),
        new KeyValuePair<string, object?>("to", to.ToString()),
    };

    private static string FormatTransition(IReadOnlyList<KeyValuePair<string, object?>> state, Exception? _) =>
        $"Receiver runtime: {state[0].Value} -> {state[1].Value}"
        + (state[2].Value is null ? string.Empty : $" ({state[2].Value})");

    private static string FormatRejected(IReadOnlyList<KeyValuePair<string, object?>> state, Exception? _) =>
        $"Receiver runtime rejected transition {state[0].Value} -> {state[1].Value}";

    private static ReceiverRuntimeStatus BuildInitialSnapshot() => new()
    {
        State = ReceiverRuntimeStateValue.Idle,
        // Best-effort "since boot" — the startup hosted service re-publishes once config
        // loads, overwriting Since with the actual ready moment. Pre-load reads (e.g.
        // /readyz during bootstrap) see this initial value, which is fine.
        Since = DateTimeOffset.UtcNow,
        PipelineStep = null,
        LastError = null,
        MediaFacts = null,
        Recording = new RecordingBranchStatus
        {
            Enabled = false,
            State = ReceiverBranchStateValue.Idle,
            ActivePath = null,
            Since = null,
        },
        Dash = new DashBranchStatus
        {
            Enabled = false,
            State = ReceiverBranchStateValue.Idle,
            ManifestPath = null,
            LastSegmentAt = null,
        },
        SourceLink = new SourceLinkStatus
        {
            Reachable = false,
            LastReachableAt = null,
            // Placeholder until SyncFromConfig sets the real ApiBaseUrl from loaded config;
            // that fires before Kestrel accepts traffic, so operators never see the empty string.
            ApiBaseUrl = string.Empty,
        },
    };
}
