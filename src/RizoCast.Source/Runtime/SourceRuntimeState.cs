using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Runtime;
using RizoCast.Contracts.Source;

namespace RizoCast.Source.Runtime;

/// <summary>
/// Thread-safe owner of the Source runtime state machine. Reads are lock-free
/// (<see cref="Volatile.Read{T}"/> on an immutable <see cref="RuntimeStatus"/> snapshot); writes
/// go through a <see cref="SemaphoreSlim"/> so transitions serialize and <see cref="StateChanged"/>
/// sees a consistent sequence. Transition rules live in <see cref="AllowedTransitions"/> (mirrors
/// runtime-states.md).
/// </summary>
public sealed class SourceRuntimeState : IRuntimeStateProvider
{
    private static readonly EventId TransitionEvent = new(1042, nameof(TryTransitionTo));
    private static readonly EventId RejectedTransitionEvent = new(1043, nameof(TryTransitionTo) + "-rejected");

    private readonly ILogger<SourceRuntimeState> _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private RuntimeStatus _current;

    public SourceRuntimeState(ILogger<SourceRuntimeState> logger)
    {
        _logger = logger;
        _current = new RuntimeStatus
        {
            State = SourceRuntimeStateValue.Idle,
            Since = DateTimeOffset.UtcNow,
            PipelineStep = null,
            LastError = null,
            Encoder = null,
            Rtsp = null,
            Hardware = new RuntimeHardwareInfo
            {
                Detection = HardwareDetectionStateValue.Idle,
                LastDetectionAt = null,
            },
        };
    }

    public RuntimeStatus Current => Volatile.Read(ref _current);

    public event EventHandler<RuntimeStatus>? StateChanged;

    /// <summary>
    /// Attempts to move from the current state to <paramref name="next"/>. Throws on
    /// disallowed transitions; returns the new snapshot on success and raises
    /// <see cref="StateChanged"/> once the new snapshot is published.
    /// </summary>
    public RuntimeStatus TryTransitionTo(
        SourceRuntimeStateValue next,
        RuntimePipelineStep? pipelineStep = null,
        RuntimeLastError? lastError = null,
        RuntimeEncoderInfo? encoder = null,
        RuntimeRtspInfo? rtsp = null,
        RuntimeHardwareInfo? hardware = null)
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

                if (previous.State == SourceRuntimeStateValue.Running && next == SourceRuntimeStateValue.Starting)
                {
                    throw new RuntimeAlreadyRunningException();
                }

                throw new RuntimeInvalidTransitionException(previous.State.ToString(), next.ToString());
            }

            var snapshot = new RuntimeStatus
            {
                State = next,
                Since = DateTimeOffset.UtcNow,
                PipelineStep = pipelineStep,
                LastError = lastError ?? (next == SourceRuntimeStateValue.Idle ? null : previous.LastError),
                Encoder = encoder ?? previous.Encoder,
                Rtsp = rtsp ?? previous.Rtsp,
                Hardware = hardware ?? previous.Hardware,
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
    /// Align the runtime state with the latest <see cref="ICaptureLifecycle"/> snapshot: the state
    /// is a derivative of the demand-driven lifecycle (acquires → open → grace → closed), not
    /// explicit operator transitions.
    ///
    /// <para>
    /// Mapping: Closed → Idle; Open → Running; Grace → Running (pipeline still holds hardware so
    /// consumers can return within the grace window without a producer rebuild).
    /// </para>
    ///
    /// <para>
    /// Bypasses <see cref="AllowedTransitions"/>: AcquireAsync returns AFTER the producer is
    /// PLAYING, so the "open" event arrives when state has already effectively moved Idle → Running;
    /// routing through Starting would only flicker. <see cref="TryTransitionTo"/> is kept for the
    /// explicit <c>Failed</c> path so the pipeline-step breadcrumb survives.
    /// </para>
    /// </summary>
    public RuntimeStatus SyncFromLifecycle(CaptureLifecycleStatus lifecycle)
    {
        ArgumentNullException.ThrowIfNull(lifecycle);
        var target = lifecycle.Pipeline switch
        {
            LifecycleStateValue.Closed => SourceRuntimeStateValue.Idle,
            LifecycleStateValue.Open => SourceRuntimeStateValue.Running,
            LifecycleStateValue.Grace => SourceRuntimeStateValue.Running,
            _ => Current.State,
        };

        _writeLock.Wait();
        try
        {
            var previous = _current;
            // Same-state no-op: Changed fires on every Acquire/Release, not just outer flips, so
            // most calls short-circuit here.
            if (previous.State == target)
            {
                return previous;
            }

            var snapshot = new RuntimeStatus
            {
                State = target,
                Since = DateTimeOffset.UtcNow,
                PipelineStep = null,
                LastError = target == SourceRuntimeStateValue.Idle ? null : previous.LastError,
                Encoder = previous.Encoder,
                Rtsp = previous.Rtsp,
                Hardware = previous.Hardware,
            };
            Volatile.Write(ref _current, snapshot);
            _logger.Log(LogLevel.Information, TransitionEvent,
                new[]
                {
                    new KeyValuePair<string, object?>("from", previous.State.ToString()),
                    new KeyValuePair<string, object?>("to", target.ToString()),
                    new KeyValuePair<string, object?>("source", "lifecycle"),
                    new KeyValuePair<string, object?>("pipeline", lifecycle.Pipeline.ToString()),
                },
                exception: null,
                (s, _) => $"Runtime: {s[0].Value} -> {s[1].Value} (lifecycle · pipeline={s[3].Value})");
            StateChanged?.Invoke(this, snapshot);
            return snapshot;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Updates the hardware-detection sub-state without changing the main runtime state.
    /// Used by the detection service to publish its <c>idle ↔ running</c> flips.
    /// </summary>
    public RuntimeStatus UpdateHardware(RuntimeHardwareInfo hardware)
    {
        ArgumentNullException.ThrowIfNull(hardware);

        _writeLock.Wait();
        try
        {
            var previous = _current;
            var snapshot = previous with { Hardware = hardware };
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
    /// Transition rules (runtime-states.md §Transitions). A lookup table, not a switch, so the full
    /// legal-move set is in one place — a new state means editing this table plus the diagram.
    /// </summary>
    private static readonly IReadOnlyDictionary<SourceRuntimeStateValue, IReadOnlySet<SourceRuntimeStateValue>>
        AllowedTransitions = new Dictionary<SourceRuntimeStateValue, IReadOnlySet<SourceRuntimeStateValue>>
        {
            // Idle -> Starting only. No Idle -> Failed (failures originate inside a transition);
            // no Idle -> Stopping (nothing to stop) — either would mask a logic bug.
            [SourceRuntimeStateValue.Idle] = new HashSet<SourceRuntimeStateValue>
            {
                SourceRuntimeStateValue.Starting,
            },

            // Starting -> Running or Failed. No Starting -> Idle: a half-started pipeline tears
            // down through Failed so the operator sees the error, not silent "nothing happened".
            [SourceRuntimeStateValue.Starting] = new HashSet<SourceRuntimeStateValue>
            {
                SourceRuntimeStateValue.Running,
                SourceRuntimeStateValue.Failed,
            },

            // Running -> Stopping (operator) or Failed (bus error). Running -> Idle is forbidden so
            // the Stopping step's teardown logs always fire.
            [SourceRuntimeStateValue.Running] = new HashSet<SourceRuntimeStateValue>
            {
                SourceRuntimeStateValue.Stopping,
                SourceRuntimeStateValue.Failed,
            },

            // Stopping -> Idle (clean) or Failed (rare: a stuck pipeline that won't go to NULL).
            [SourceRuntimeStateValue.Stopping] = new HashSet<SourceRuntimeStateValue>
            {
                SourceRuntimeStateValue.Idle,
                SourceRuntimeStateValue.Failed,
            },

            // Failed -> Starting (retry) or Idle (acknowledge). No Failed -> Running shortcut —
            // skipping Starting would skip the pipeline-step breadcrumbs.
            [SourceRuntimeStateValue.Failed] = new HashSet<SourceRuntimeStateValue>
            {
                SourceRuntimeStateValue.Starting,
                SourceRuntimeStateValue.Idle,
            },
        };

    // Build the structured-state payload M.E.Logging expects so JSON-Lines props get the right
    // keys without the formatter knowing JSON. Fresh arrays per call (transitions are rare).

    private static IReadOnlyList<KeyValuePair<string, object?>> TransitionState(
        SourceRuntimeStateValue from,
        SourceRuntimeStateValue to,
        RuntimePipelineStep? step) => new[]
    {
        new KeyValuePair<string, object?>("from", from.ToString()),
        new KeyValuePair<string, object?>("to", to.ToString()),
        new KeyValuePair<string, object?>("pipelineStep", step?.ToString()),
    };

    private static IReadOnlyList<KeyValuePair<string, object?>> RejectedState(
        SourceRuntimeStateValue from,
        SourceRuntimeStateValue to) => new[]
    {
        new KeyValuePair<string, object?>("from", from.ToString()),
        new KeyValuePair<string, object?>("to", to.ToString()),
    };

    // Terminal formatters: short single-line strings. Indices are tied to TransitionState /
    // RejectedState ordering — change both sides together.

    private static string FormatTransition(IReadOnlyList<KeyValuePair<string, object?>> state, Exception? _) =>
        $"Runtime: {state[0].Value} -> {state[1].Value}"
        + (state[2].Value is null ? string.Empty : $" ({state[2].Value})");

    private static string FormatRejected(IReadOnlyList<KeyValuePair<string, object?>> state, Exception? _) =>
        $"Runtime rejected transition {state[0].Value} -> {state[1].Value}";
}
