using System;

namespace RizoCast.Receiver.SourceProxy;

/// <summary>
/// Raised by <see cref="SourceApiProxyClient"/> when an HTTP call to Source fails for a
/// "not reachable" reason: connection refused, DNS, TCP timeout, TLS error, or a 5xx.
/// 4xx responses are NOT mapped here (caller errors — surfaced via the proxy endpoint's
/// own error-mapping). Receiver endpoints translate this to a 502 with
/// <see cref="RizoCast.Contracts.Errors.ErrorCodes.SourceUnreachable"/>, folding
/// <see cref="Exception.Message"/> into <c>ErrorResponse.message</c>.
/// </summary>
public sealed class SourceUnreachableException : Exception
{
    public SourceUnreachableException(string message) : base(message)
    {
    }

    public SourceUnreachableException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
