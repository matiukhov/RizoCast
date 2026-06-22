using System;
using RizoCast.Contracts.Errors;

namespace RizoCast.Source.Runtime;

/// <summary>
/// Base for runtime-state guards. Carries the error code the endpoint helper maps to the API
/// <c>code</c> field.
/// </summary>
public abstract class RuntimeStateException : Exception
{
    protected RuntimeStateException(string errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    public string ErrorCode { get; }
}

public sealed class RuntimeInvalidTransitionException : RuntimeStateException
{
    public RuntimeInvalidTransitionException(string from, string to)
        : base(ErrorCodes.RuntimeInvalidTransition,
            $"Runtime cannot transition from '{from}' to '{to}'.")
    {
        From = from;
        To = to;
    }

    public string From { get; }
    public string To { get; }
}

public sealed class RuntimeAlreadyRunningException : RuntimeStateException
{
    public RuntimeAlreadyRunningException()
        : base(ErrorCodes.RuntimeAlreadyRunning, "Runtime is already in the 'running' state.")
    {
    }
}

public sealed class RuntimeNotRunningException : RuntimeStateException
{
    public RuntimeNotRunningException()
        : base(ErrorCodes.RuntimeNotRunning, "Runtime is not running.")
    {
    }
}
