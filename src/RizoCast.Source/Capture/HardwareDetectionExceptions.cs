using System;
using RizoCast.Contracts.Errors;

namespace RizoCast.Source.Capture;

/// <summary>
/// Base for the two hardware-detection failure modes. Carries the error code the endpoint
/// helper translates into <see cref="RizoCast.Contracts.Errors.ErrorResponse.Code"/>.
/// </summary>
internal abstract class HardwareDetectionException : Exception
{
    protected HardwareDetectionException(string errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    /// <summary>Stable snake_case code from <see cref="ErrorCodes"/>.</summary>
    public string ErrorCode { get; }
}

/// <summary>
/// Thrown when <see cref="IHardwareDetectionService.StartAsync"/> runs while another detection
/// holds the single-flight gate. Maps to HTTP 409
/// <see cref="ErrorCodes.HardwareDetectionBusy"/>. Caller polls the status endpoint until
/// <c>idle</c>; queuing instead would silently amplify load.
/// </summary>
internal sealed class HardwareDetectionBusyException : HardwareDetectionException
{
    public HardwareDetectionBusyException()
        : base(ErrorCodes.HardwareDetectionBusy, "Hardware detection is already in progress.")
    {
    }
}

/// <summary>
/// Thrown when the detection routine faults (monitor crash, probe exception, persistence I/O).
/// Maps to HTTP 500 <see cref="ErrorCodes.HardwareDetectionFailed"/>. The persisted snapshot is
/// left intact; recovery is <c>POST /api/capture/hardware-detection/rebuild</c>.
/// </summary>
internal sealed class HardwareDetectionFailedException : HardwareDetectionException
{
    public HardwareDetectionFailedException(string message, Exception? innerException = null)
        : base(ErrorCodes.HardwareDetectionFailed, message)
    {
        Inner = innerException;
    }

    /// <summary>Underlying exception for logging; not the <see cref="Exception.InnerException"/>
    /// chain — callers read <see cref="HardwareDetectionException.ErrorCode"/>, not nested causes.</summary>
    public Exception? Inner { get; }
}
