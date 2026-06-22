using System;
using RizoCast.Contracts.Receiver;

namespace RizoCast.Receiver.Runtime;

/// <summary>
/// Read-only view onto <see cref="ReceiverRuntimeState"/>. Consumers outside the state
/// machine (WS broadcaster, status endpoint) take this so they cannot drive transitions.
/// Mirror of Source's <c>IRuntimeStateProvider</c>.
/// </summary>
public interface IReceiverRuntimeStateProvider
{
    ReceiverRuntimeStatus Current { get; }

    event EventHandler<ReceiverRuntimeStatus> StateChanged;
}
