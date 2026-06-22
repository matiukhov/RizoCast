using System;
using System.Collections.Generic;
using RizoCast.Contracts.Errors;

namespace RizoCast.Receiver.Runtime;

/// <summary>
/// Base type for every Receiver runtime-state guard. Carries the snake_case
/// <see cref="ErrorCodes"/> the endpoint helper maps onto the API <c>code</c> field.
/// Duplicated from Source's <c>RuntimeStateException</c> (not promoted to Contracts, which
/// is DTO-only).
/// </summary>
public abstract class ReceiverRuntimeException : Exception
{
    protected ReceiverRuntimeException(string errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    public string ErrorCode { get; }
}

/// <summary>
/// Disallowed transition through <see cref="ReceiverRuntimeState.TryTransitionTo"/>
/// (e.g. <c>Stopping → Starting</c>). Maps to 409 + <see cref="ErrorCodes.RuntimeInvalidTransition"/>.
/// The already-running case has its own subtype (<see cref="ReceiverAlreadyRunningException"/>)
/// so the orchestrator's catch ladder forks on it without inspecting strings.
/// </summary>
public sealed class ReceiverInvalidTransitionException : ReceiverRuntimeException
{
    public ReceiverInvalidTransitionException(string from, string to)
        : base(ErrorCodes.RuntimeInvalidTransition,
            $"Receiver cannot transition from '{from}' to '{to}'.")
    {
        From = from;
        To = to;
    }

    public string From { get; }
    public string To { get; }
}

/// <summary>
/// Concurrent <c>POST /api/runtime/start</c> attempt while a session is already
/// reserved by an earlier call (CAS race) OR while the state is already
/// <see cref="Contracts.Receiver.ReceiverRuntimeStateValue.Running"/>. Maps to 409 +
/// <see cref="ErrorCodes.RuntimeAlreadyRunning"/>.
/// </summary>
public sealed class ReceiverAlreadyRunningException : ReceiverRuntimeException
{
    public ReceiverAlreadyRunningException()
        : base(ErrorCodes.RuntimeAlreadyRunning,
            "Receiver runtime is already running. POST /api/runtime/stop first.")
    {
    }
}

/// <summary>
/// Preflight rejected the config: both
/// <see cref="Contracts.Receiver.RecordingConfig.Enabled"/> and
/// <see cref="Contracts.Receiver.DashConfig.Enabled"/> are false. Maps to 409 +
/// <see cref="ErrorCodes.NoUsableBranch"/> (CLAUDE.md §invariants — zero usable branches
/// must fail loudly).
/// </summary>
public sealed class NoUsableBranchException : ReceiverRuntimeException
{
    public NoUsableBranchException()
        : base(ErrorCodes.NoUsableBranch,
            "Receiver config disables both recording and LL-DASH branches; at least one must be enabled before runtime/start.")
    {
    }
}

/// <summary>
/// Recording branch's configured <see cref="Contracts.Receiver.RecordingConfig.Root"/>
/// does not resolve under <c>wwwroot/</c> at preflight (deleted by operator after host
/// boot, drive unmounted, etc.). Maps to 409 + <see cref="ErrorCodes.RecordingRootMissing"/>.
/// </summary>
public sealed class RecordingRootMissingException : ReceiverRuntimeException
{
    public RecordingRootMissingException(string root)
        : base(ErrorCodes.RecordingRootMissing,
            $"Recording root '{root}' does not exist under wwwroot/. Create the directory or change config.recording.root.")
    {
    }
}

/// <summary>
/// LL-DASH branch's configured <see cref="Contracts.Receiver.DashConfig.Root"/> does
/// not resolve under <c>wwwroot/</c> at preflight. Symmetric to
/// <see cref="RecordingRootMissingException"/>; maps to 409 +
/// <see cref="ErrorCodes.DashRootMissing"/>.
/// </summary>
public sealed class DashRootMissingException : ReceiverRuntimeException
{
    public DashRootMissingException(string root)
        : base(ErrorCodes.DashRootMissing,
            $"LL-DASH root '{root}' does not exist under wwwroot/. Create the directory or change config.dash.root.")
    {
    }
}

/// <summary>
/// A branch (recording or LL-DASH) failed to reach <c>PLAYING</c> within the orchestrator's
/// startup deadline at <c>VerifyBranches</c>. Maps to 500 +
/// <see cref="ErrorCodes.BranchStartupTimeout"/>. Carries the branch label + elapsed
/// budget so the operator can correlate with bus errors in the file log.
/// </summary>
public sealed class BranchStartupTimeoutException : ReceiverRuntimeException
{
    public BranchStartupTimeoutException(string branch, TimeSpan elapsed)
        : base(ErrorCodes.BranchStartupTimeout,
            $"Branch '{branch}' did not reach running within {elapsed.TotalSeconds:F1} s; check bus errors in data/logs/.")
    {
        Branch = branch;
        Elapsed = elapsed;
    }

    public string Branch { get; }
    public TimeSpan Elapsed { get; }
}

/// <summary>
/// <c>runtime/start</c> named a virtual device that Source's <c>GET /api/devices</c> does not list
/// (renamed/removed since the WebClient loaded the list). Maps to 404 +
/// <see cref="ErrorCodes.DeviceNotFound"/>.
/// </summary>
public sealed class DeviceNotFoundException : ReceiverRuntimeException
{
    public DeviceNotFoundException(string deviceName)
        : base(ErrorCodes.DeviceNotFound,
            $"Source has no virtual device named '{deviceName}'. Pick an existing device and retry.")
    {
        DeviceName = deviceName;
    }

    public string DeviceName { get; }
}

/// <summary>
/// <c>runtime/start</c> named a device that exists on Source but is not runnable (an unresolved cell
/// source, out-of-range quadrant, …). Maps to 409 + <see cref="ErrorCodes.DeviceNotRunnable"/>; carries
/// the dotted <c>missingFields</c> reasons for the operator-facing message.
/// </summary>
public sealed class DeviceNotRunnableException : ReceiverRuntimeException
{
    public DeviceNotRunnableException(string deviceName, IReadOnlyList<string> missingFields)
        : base(ErrorCodes.DeviceNotRunnable,
            $"Device '{deviceName}' is not runnable on Source: {string.Join(", ", missingFields)}")
    {
        DeviceName = deviceName;
        MissingFields = missingFields;
    }

    public string DeviceName { get; }
    public IReadOnlyList<string> MissingFields { get; }
}
