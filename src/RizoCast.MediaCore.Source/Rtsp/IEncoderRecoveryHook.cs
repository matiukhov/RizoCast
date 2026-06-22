namespace RizoCast.MediaCore.Source.Rtsp;

/// <summary>
/// Optional cross-layer hook the RTSP host invokes when a device pipeline reports a hardware video-encoder
/// session-open failure on its bus — the hybrid-laptop NVENC priming gap (ADR-0064 / memory
/// <c>nvenc-failed-to-open-session</c>): the first <c>NvEncOpenEncodeSessionEx</c> in the process fails
/// (<c>NV_ENC_ERR_INVALID_VERSION</c> / <c>CUDA_ERROR_NO_DEVICE</c>) until a full in-process hardware-detection
/// pass primes it.
///
/// <para>
/// The Source layer (<c>RizoCast.Source.Capture.NvencPrimer</c>) runs that pass on demand so the next reconnect
/// builds a working pipeline (self-heal). Same one-way arrow as <see cref="IRtspClientKicker"/> (Source →
/// MediaCore.Source). OPTIONAL on <c>RtspServerHost</c> (defaulted <c>null</c>): without a primer the host just
/// logs the bus error.
/// </para>
/// </summary>
public interface IEncoderRecoveryHook
{
    /// <summary>
    /// Signal a hardware-encoder session-open failure. MUST be non-blocking (called on a GStreamer bus thread):
    /// schedule the re-prime and return. A failed preroll fires repeatedly, so implementations must coalesce/debounce.
    /// </summary>
    /// <param name="deviceLabel">Best-effort identifier for diagnostics (may be a generic label — the prime is process-global, not per-device).</param>
    /// <param name="detail">The bus error's debug string, for the recovery log line.</param>
    void NotifyEncoderSessionFailed(string deviceLabel, string detail);
}
