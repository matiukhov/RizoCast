using System;
using RizoCast.Contracts.Runtime;

namespace RizoCast.Source.Runtime;

/// <summary>
/// Read-only view onto <see cref="SourceRuntimeState"/>. Consumers outside the runtime owner take
/// this interface so they can't drive transitions — only the owner does.
/// </summary>
public interface IRuntimeStateProvider
{
    RuntimeStatus Current { get; }

    event EventHandler<RuntimeStatus> StateChanged;
}
