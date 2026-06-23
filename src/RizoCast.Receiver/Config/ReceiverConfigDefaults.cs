using RizoCast.Contracts.Receiver;
using RizoCast.Contracts.Source;

namespace RizoCast.Receiver.Config;

/// <summary>
/// Produces the first-run <see cref="ReceiverConfig"/> written when no
/// <c>receiver.config.json</c> exists. Unlike Source's not-runnable default, this IS
/// runnable on a single-host setup: <see cref="SourceLinkConfig.Host"/> points at Source's
/// loopback + default API/RTSP ports. No mount stored — each device serves at
/// <c>/devices/&lt;name&gt;</c>, resolved per-start from the device name (ADR-0044). URL
/// scheme derives from secure-mode (<see cref="ReceiverConfig.Tls"/>, default <c>null</c> ⇒
/// plaintext http/rtsp), ADR-0055. Anything wrong (Source down, wrong port, secure-mode
/// mismatch) surfaces at <c>runtime/start</c> as
/// <see cref="Contracts.Errors.ErrorCodes.SourceUnreachable"/>, not at save time (ADR-0010).
/// </summary>
public static class ReceiverConfigDefaults
{
    /// <summary>Build the bootstrap <see cref="ReceiverConfig"/>. Pure function — no I/O.</summary>
    public static ReceiverConfig FirstRun() => new()
    {
        Listener = new ListenerConfig
        {
            // Loopback only — public bind is disallowed in Phase 2 (mirrors Source).
            BindAddress = "127.0.0.1",
            // Default Receiver port per CLAUDE.md (Source occupies :5444, Receiver :5080).
            Port = 5080,
        },
        Auth = new AuthConfig
        {
            // Only valid value in Phase 2; future modes require an ADR.
            Mode = AuthMode.Disabled,
        },
        // null = plaintext HTTP/WS (ADR-0037; Receiver has no RTSP server). TLS is
        // operator opt-in via the WebClient Settings page.
        Tls = null,
        Source = new SourceLinkConfig
        {
            // Source's loopback + listener defaults — single-host operator setup. Scheme is
            // NOT stored: effective http/https + rtsp/rtsps URLs are built from this
            // host/port pair and the secure-mode flag (Tls) at runtime (ADR-0055), so the
            // operator never hand-flips the scheme when Source goes TLS. No fixed mount —
            // each run targets a /devices/<name> mount resolved per-start (ADR-0044).
            Host = "127.0.0.1",
            ApiPort = 5444,
            RtspPort = 8554,
            // Mount NOT stored: each run targets a device by name; Receiver resolves the
            // /devices/<name> mount live from Source (ADR-0044). RTSP credentials likewise NOT
            // stored — resolved live from Source's GET /api/config server-side per-start
            // (ADR-0071), never persisted on the Receiver.
        },
        Recording = new RecordingConfig
        {
            // Recording on by default — primary use case is "record + watch live"
            // (ADR-0007 independent enable). A missing recording surprises operators more
            // than an empty recordings/ folder does; DASH-only users flip this off.
            Enabled = true,
            Root = "recordings",
            Container = RecordingContainer.Matroska,
        },
        Dash = new DashConfig
        {
            // LL-DASH on by default — the WebClient playback page is the primary surface;
            // with neither branch enabled it would show "no usable branch" out-of-box.
            Enabled = true,
            Root = "dash",
            // 1.6 s CMAF segments per ADR-0029 sample-grid alignment: AAC LC at 48 kHz fits
            // whole 1024-sample frames (75 × 1024 / 48000 = 1.6 s exactly) and common
            // 15/30 fps fit whole frames. A 1.0 s default drifted audio/video fragment
            // counts ~0.27% (climbing dash-rep-drift 7510 warning on long soaks). GOP
            // coupling: matches both H.264 and AV1 GOPs (1.6 s) so cmafmux's
            // GOP ≤ fragment-duration invariant holds across presets with no operator action.
            // Non-aligning configs still save+run but log accounting Δ (UI shows a badge).
            // See ADR-0029 §"Sample-grid alignment rationale".
            SegmentDurationMs = 1600,
            // 3.2 s LL-DASH live-edge latency (= 2× SegmentDurationMs, two-segment margin).
            // Single source of truth — drives the MPD's suggestedPresentationDelay +
            // ServiceDescription/Latency.target, which dash.js follows. High-jitter
            // passthrough may need higher (e.g. 3500–4000) for smoother playback.
            LiveDelayMs = 3200,
            // 24 h (86400 s) time-shift buffer — a short default pruned segments while the
            // player briefly drifted behind live edge, leaving dash.js unable to recover.
            // 86400 / 1.6 = 54000 segments/Representation/session, handled by the ADR-0030
            // sharded layout (1000-segment bucket folders keep the NTFS dir b-tree fast).
            TimeShiftBufferDepthSeconds = 86400,
        },
    };
}
