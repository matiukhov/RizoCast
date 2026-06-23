using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Receiver;
using RizoCast.Contracts.Runtime;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Receiver.Branching;
using RizoCast.MediaCore.Receiver.Ingest;
using RizoCast.Receiver.Config;
using RizoCast.Receiver.SourceProxy;

namespace RizoCast.Receiver.Runtime;

/// <summary>
/// Drives the Receiver lifecycle on <c>POST /api/runtime/start|stop|restart</c>. Owns the
/// canonical Start/Stop/Restart paths; transitions flow through
/// <see cref="ReceiverRuntimeState"/>'s table, side-effects through
/// <see cref="IRtspIngestPipeline"/> + <see cref="IBranchManager"/> + <see cref="SourceApiProxyClient"/>.
///
/// <para>
/// <b>Concurrency.</b> An <see cref="Interlocked"/>-guarded slot (<see cref="_startInFlight"/>)
/// makes a second concurrent <c>/start</c> surface 409
/// <see cref="ErrorCodes.RuntimeAlreadyRunning"/>; the <see cref="SemaphoreSlim"/> inside
/// <see cref="ReceiverRuntimeState"/> serialises actual transitions. Mirror of Source's
/// <c>ManualLifecycleHandle</c> CAS pattern.
/// </para>
///
/// <para>
/// <b>Failure model.</b> A throw from any step lands in <c>catch</c>, which maps it to an
/// error code (<see cref="MapExceptionToError"/>), parks the machine at
/// <see cref="ReceiverRuntimeStateValue.Failed"/> via <see cref="ReceiverRuntimeState.MarkFailed"/>
/// preserving the <see cref="ReceiverRuntimeStatus.PipelineStep"/> breadcrumb, best-effort
/// tears down the partial start, and rethrows for the endpoint's HTTP-status mapping. The
/// <see cref="ReceiverPipelineStep"/> walk is operator-facing observability, not a code rule.
/// </para>
/// </summary>
public sealed class ReceiverRuntimeOrchestrator
{
    private static readonly EventId StartBeginEvent = new(3301, "Orchestrator-start-begin");
    private static readonly EventId StartDoneEvent = new(3302, "Orchestrator-start-done");
    private static readonly EventId StopBeginEvent = new(3303, "Orchestrator-stop-begin");
    private static readonly EventId StopDoneEvent = new(3304, "Orchestrator-stop-done");
    private static readonly EventId StartFailedEvent = new(3305, "Orchestrator-start-failed");
    private static readonly EventId StopFailedEvent = new(3306, "Orchestrator-stop-failed");

    /// <summary>
    /// Settle window between Stop and Start during Restart: <c>rtspsrc</c> teardown is async
    /// on the bus thread, so a concurrent <see cref="StartAsync"/> can race the still-finalising
    /// close. 100 ms is empirically sufficient — same constant Source uses.
    /// </summary>
    private static readonly TimeSpan RestartSettleDelay = TimeSpan.FromMilliseconds(100);

    private readonly ReceiverRuntimeState _state;
    private readonly IReceiverConfigStore _cfgStore;
    private readonly IRtspIngestPipeline _ingest;
    private readonly IBranchManager _branches;
    private readonly SourceApiProxyClient _proxy;
    private readonly ILogger<ReceiverRuntimeOrchestrator> _logger;

    /// <summary>
    /// Resolved <c>wwwroot/</c>. Pinned to <see cref="AppContext.BaseDirectory"/> rather than
    /// <c>IWebHostEnvironment.WebRootPath</c> (null in dev when no wwwroot/ sits beside the
    /// .csproj; it lives under bin/Debug/.../wwwroot to match the bundle). Same idiom
    /// <see cref="RizoCast.MediaCore.Receiver.Recording.RecordingBranch"/> uses.
    /// </summary>
    private static readonly string WwwRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");

    /// <summary>0 = no /start in flight, 1 = reserved. <see cref="Interlocked.CompareExchange"/>-guarded.</summary>
    private int _startInFlight;

    public ReceiverRuntimeOrchestrator(
        ReceiverRuntimeState state,
        IReceiverConfigStore cfgStore,
        IRtspIngestPipeline ingest,
        IBranchManager branches,
        SourceApiProxyClient proxy,
        ILogger<ReceiverRuntimeOrchestrator> logger)
    {
        _state = state;
        _cfgStore = cfgStore;
        _ingest = ingest;
        _branches = branches;
        _proxy = proxy;
        _logger = logger;
    }

    /// <summary>
    /// Walks <c>Idle → Starting → Running</c> through the full
    /// <see cref="ReceiverPipelineStep"/> sequence. On any failure parks the machine in
    /// <see cref="ReceiverRuntimeStateValue.Failed"/> and rethrows. The ConnectSource step
    /// resolves <paramref name="deviceName"/> to its <c>/devices/&lt;name&gt;</c> mount.
    /// </summary>
    /// <param name="deviceName">The virtual device to ingest; resolved live from Source's <c>GET /api/devices</c> to its <c>/devices/&lt;name&gt;</c> mount (ADR-0044). Never persisted.</param>
    /// <exception cref="DeviceNotFoundException">No device with that name exists on Source.</exception>
    /// <exception cref="DeviceNotRunnableException">The device exists but is not runnable.</exception>
    public async Task StartAsync(string deviceName, CancellationToken cancellationToken)
    {
        // CAS guard: second concurrent /start surfaces 409 without doing work. Released in
        // `finally` so a failed Start also clears the slot for retry.
        if (!TryReserveStart())
        {
            throw new ReceiverAlreadyRunningException();
        }

        _logger.Log(LogLevel.Information, StartBeginEvent,
            exception: null,
            state: 0,
            formatter: (_, _) => "orchestrator-start-begin");

        try
        {
            // Step 1: ValidateConfig — runnability preflight, NOT schema validation (ADR-0010).
            _state.TryTransitionTo(ReceiverRuntimeStateValue.Starting, ReceiverPipelineStep.ValidateConfig);
            var cfg = _cfgStore.Current;
            ValidateRunnable(cfg);

            // Step 2: ConnectSource — single GetRuntimeStatusAsync probe. Source API here is
            // CONTROL plane only (start trigger + reachability); media facts derive strictly
            // from RTSP per CLAUDE.md §Control vs media plane invariant.
            _state.SetStep(ReceiverPipelineStep.ConnectSource);
            var srcStatus = await _proxy.GetRuntimeStatusAsync(cancellationToken).ConfigureAwait(false);

            // Resolve the operator-selected device → its /devices/<name> mount, LIVE from Source
            // (ADR-0044). Control-plane only; the mount is never persisted (no SourceLinkConfig.MountPoint).
            // Media facts still derive from RTSP DESCRIBE/SETUP/PLAY (CLAUDE.md §Control vs media plane).
            var devices = await _proxy.GetDevicesAsync(cancellationToken).ConfigureAwait(false);
            var deviceEntry = devices.Devices.FirstOrDefault(d => d.Device.Name == deviceName)
                ?? throw new DeviceNotFoundException(deviceName);
            if (!deviceEntry.Runnable)
            {
                throw new DeviceNotRunnableException(deviceName, deviceEntry.MissingFields);
            }
            var mountPath = deviceEntry.MountPath;

            // Resolve RTSP credentials LIVE from Source's GET /api/config, server-side (control
            // plane, ADR-0044/0071). They are NOT stored on the Receiver (no SourceLinkConfig.Credentials)
            // and NEVER flow through a browser-facing proxy response — they are fed straight into rtspsrc.
            // A fetch failure maps to SourceUnreachableException via the existing catch ladder (no new handling).
            var srcConfig = await _proxy.GetConfigAsync(cancellationToken).ConfigureAwait(false);
            var credentials = srcConfig.Rtsp.Credentials;

            // Step 3: StartSourceRuntime — best-effort. Source's runtime is consumer-demand-driven
            // (ADR-0011); the Receiver becomes the consumer when RTSP connects. Explicit POST
            // /api/source/runtime/start is a HINT, not a hard dependency. If Source is already
            // running → skip the trigger (consumer-demand fans in when rtspsrc DESCRIBE lands).
            if (srcStatus.State != SourceRuntimeStateValue.Running)
            {
                _state.SetStep(ReceiverPipelineStep.StartSourceRuntime);
                await _proxy.StartSourceRuntimeAsync(cancellationToken).ConfigureAwait(false);
                // No WaitForRunningAsync — rtspsrc DESCRIBE at step 4 is the actual gate.
            }

            // Step 4: RtspDiscover — rtspsrc DESCRIBE/SETUP/PLAY. IRtspIngestPipeline.StartAsync
            // returns after no-more-pads (per its docstring), which means step 5 (DeriveMediaFacts)
            // is also covered by this call. Step labels are split for operator-facing
            // observability, not code structure.
            _state.SetStep(ReceiverPipelineStep.RtspDiscover);
            await _ingest.StartAsync(mountPath, credentials, cancellationToken).ConfigureAwait(false);

            // Step 5: DeriveMediaFacts — MediaPlaneBridgeHostedService already published facts
            // into the state snapshot when MediaFactsResolved fired inside StartAsync above.
            // Defensive check — IRtspIngestPipeline contract guarantees CurrentFacts populated
            // after StartAsync returns.
            _state.SetStep(ReceiverPipelineStep.DeriveMediaFacts);
            if (_ingest.CurrentFacts is null)
            {
                throw new InvalidOperationException(
                    "Media facts not populated after IRtspIngestPipeline.StartAsync returned — interface contract violation.");
            }

            // Step 6: StartBranches — branches attach eagerly via BranchManager.AttachStreamAsync
            // inside the ingest pipeline's pad-added handlers; StartBranchesAsync is the
            // explicit hook per IBranchManager.StartBranchesAsync docstring (no-op today,
            // reserved for atomic ADR-0007 lifecycle in case branches go demand-driven later).
            _state.SetStep(ReceiverPipelineStep.StartBranches);
            await _branches.StartBranchesAsync(cancellationToken).ConfigureAwait(false);
            PublishBranchesRunning(cfg);

            // Step 7: VerifyBranches — defensive smoke check. Branches reach PLAYING via
            // SyncStateWithParent in AttachStream; the only failure mode left is "branch
            // exists in config but BranchManager didn't actually build it" — caught here.
            _state.SetStep(ReceiverPipelineStep.VerifyBranches);
            VerifyBranchesHealthy(cfg);

            // Step 8: Running — terminal step inside Starting. TryTransitionTo flips the
            // outer state Idle → Running with PipelineStep=Running so the runtime/status
            // snapshot reads cleanly.
            _state.TryTransitionTo(ReceiverRuntimeStateValue.Running, ReceiverPipelineStep.Running);

            _logger.Log(LogLevel.Information, StartDoneEvent,
                exception: null,
                state: 0,
                formatter: (_, _) => "orchestrator-start-done");
        }
        catch (ReceiverInvalidTransitionException)
        {
            // State-machine guard violation (e.g. Running → Starting attempted because
            // the outer state was already Running when the second /start arrived after the
            // CAS slot of an earlier call released). Re-throw verbatim WITHOUT MarkFailed:
            // this is a usage error, not a pipeline failure — corrupting the runtime state
            // would tear down the actually-running pipeline. Endpoint maps to 409.
            throw;
        }
        catch (ReceiverAlreadyRunningException)
        {
            // Same rationale as ReceiverInvalidTransitionException — TryTransitionTo
            // throws this specifically when going Running → Starting. Endpoint maps to 409.
            throw;
        }
        catch (Exception ex)
        {
            var step = _state.Current.PipelineStep;
            var (code, message) = MapExceptionToError(ex);
            _state.MarkFailed(code, message, step);

            _logger.Log(LogLevel.Error, StartFailedEvent, exception: ex,
                state: (code, step),
                formatter: (s, _) => $"orchestrator-start-failed · code={s.Item1} step={s.Item2?.ToString() ?? "(null)"}");

            // Cleanup on partial start — best-effort, swallow secondary failures so the
            // original throw propagates with the right type for the endpoint catch ladder.
            // Using CancellationToken.None: the operator's request token may already be
            // cancelled; we still want teardown to run.
            try { await _ingest.StopAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception cleanupEx)
            {
                _logger.LogWarning(cleanupEx, "orchestrator-start cleanup: ingest StopAsync failed");
            }
            try { await _branches.StopBranchesAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception cleanupEx)
            {
                _logger.LogWarning(cleanupEx, "orchestrator-start cleanup: branches StopBranchesAsync failed");
            }
            ClearBranchStatuses();
            throw;
        }
        finally
        {
            ReleaseStart();
        }
    }

    /// <summary>
    /// Walks <c>Running → Stopping → Idle</c> through the teardown <see cref="ReceiverPipelineStep"/>
    /// sequence. Idempotent: returns immediately when state is already Idle. On fault
    /// during teardown parks the machine in <see cref="ReceiverRuntimeStateValue.Failed"/>
    /// and rethrows.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Idempotent no-op when already Idle. Other states all have legal paths to
        // Stopping/Idle through the transition table or via MarkFailed (which bypasses it).
        var initial = _state.Current.State;
        if (initial == ReceiverRuntimeStateValue.Idle)
        {
            return;
        }

        // From Failed we want to land in Idle as the operator-visible "acknowledged" state
        // without going through Stopping (the table allows Failed → Idle directly). From
        // Running/Starting/Stopping we go through Stopping for the audit trail.
        if (initial == ReceiverRuntimeStateValue.Failed)
        {
            ClearBranchStatuses();
            _state.TryTransitionTo(ReceiverRuntimeStateValue.Idle);
            return;
        }

        _logger.Log(LogLevel.Information, StopBeginEvent,
            exception: null,
            state: initial,
            formatter: (s, _) => $"orchestrator-stop-begin · from={s}");

        _state.TryTransitionTo(ReceiverRuntimeStateValue.Stopping, ReceiverPipelineStep.StopBranches);

        try
        {
            // Order: branches first (drains EOS into matroskamux/cmafmux per C3/C4
            // invariants), then ingest (tears down rtspsrc). Ingest StopAsync closes
            // Receiver's RTSP TCP socket; Source's gst-rtsp-server fires its `closed`
            // signal, decrements Source's rtsp-kind refcount per ADR-0011, and lets its
            // own 15-second grace timer close the producer iff no other consumer is held.
            //
            // We deliberately do NOT POST Source's /api/runtime/stop here. That endpoint
            // is operator-intent for "stop everything" and kicks BOTH RTSP and preview
            // MJPEG consumers via PreviewConnectionRegistry.CancelAllAsync. Receiver
            // tearing down its own ingest is a different intent — an unrelated operator
            // sitting on the SourceAdminClient Preview tab must not lose their stream as
            // collateral damage. The RTSP refcount decrement above is the correct
            // notification; Source's grace timer handles producer cleanup naturally.
            await _branches.StopBranchesAsync(cancellationToken).ConfigureAwait(false);

            _state.SetStep(ReceiverPipelineStep.TeardownRtsp);
            await _ingest.StopAsync(cancellationToken).ConfigureAwait(false);

            ClearBranchStatuses();
            _state.TryTransitionTo(ReceiverRuntimeStateValue.Idle);

            _logger.Log(LogLevel.Information, StopDoneEvent,
                exception: null,
                state: 0,
                formatter: (_, _) => "orchestrator-stop-done");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Client cancelled mid-stop. Leave the state as Stopping; the next operator
            // /stop or /restart will run again. Do NOT MarkFailed — the request is the
            // canceller, not a true fault.
            throw;
        }
        catch (Exception ex)
        {
            var step = _state.Current.PipelineStep;
            var (code, message) = MapExceptionToError(ex);
            _state.MarkFailed(code, message, step);

            _logger.Log(LogLevel.Error, StopFailedEvent, exception: ex,
                state: (code, step),
                formatter: (s, _) => $"orchestrator-stop-failed · code={s.Item1} step={s.Item2?.ToString() ?? "(null)"}");
            throw;
        }
    }

    /// <summary>
    /// Sequential <see cref="StopAsync"/> + brief settle + <see cref="StartAsync"/>. The
    /// settle window mirrors Source's <c>RuntimeEndpointHandlers.Restart</c> rationale —
    /// rtspsrc teardown is async on the bus thread, and an immediate Start can race the
    /// still-finalising NULL transition.
    /// </summary>
    /// <param name="deviceName">Forwarded to the inner <see cref="StartAsync"/> after the stop completes — the device to ingest for the restarted session.</param>
    public async Task RestartAsync(string deviceName, CancellationToken cancellationToken)
    {
        await StopAsync(cancellationToken).ConfigureAwait(false);
        await Task.Delay(RestartSettleDelay, cancellationToken).ConfigureAwait(false);
        await StartAsync(deviceName, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runnability preflight. NOT schema validation (CLAUDE.md §No-validation invariant:
    /// ADR-0010 — config schema validation is the operator's responsibility). Surfaces
    /// the small set of preflight checks that the orchestrator owns: at least one branch
    /// enabled, and each enabled branch's <c>Root</c> resolves under <c>wwwroot/</c>.
    /// </summary>
    private void ValidateRunnable(ReceiverConfig cfg)
    {
        if (!cfg.Recording.Enabled && !cfg.Dash.Enabled)
        {
            throw new NoUsableBranchException();
        }

        if (cfg.Recording.Enabled)
        {
            var recAbs = Path.Combine(WwwRoot, cfg.Recording.Root);
            if (!Directory.Exists(recAbs))
            {
                throw new RecordingRootMissingException(cfg.Recording.Root);
            }
        }

        if (cfg.Dash.Enabled)
        {
            var dashAbs = Path.Combine(WwwRoot, cfg.Dash.Root);
            if (!Directory.Exists(dashAbs))
            {
                throw new DashRootMissingException(cfg.Dash.Root);
            }
        }
    }

    /// <summary>
    /// VerifyBranches step. With the W2.3 eager-attach lifecycle, branches reach PLAYING
    /// during AttachStream; the only remaining failure mode here is the inconsistency
    /// between "config says enabled" and "BranchManager actually has a path for it" —
    /// e.g. a future refactor that skips Build under some race condition. Surfaces as
    /// <see cref="BranchStartupTimeoutException"/>.
    /// </summary>
    private void VerifyBranchesHealthy(ReceiverConfig cfg)
    {
        if (cfg.Recording.Enabled && _branches.RecordingActivePath is null)
        {
            throw new BranchStartupTimeoutException("recording", TimeSpan.Zero);
        }
        if (cfg.Dash.Enabled && _branches.DashManifestPath is null)
        {
            throw new BranchStartupTimeoutException("dash", TimeSpan.Zero);
        }
    }

    /// <summary>
    /// Promote the recording/dash branch sub-statuses to <see cref="ReceiverBranchStateValue.Running"/>
    /// and populate <see cref="RecordingBranchStatus.ActivePath"/> / <see cref="DashBranchStatus.ManifestPath"/>
    /// from <see cref="IBranchManager"/>'s accessors. Called at the end of the
    /// <see cref="ReceiverPipelineStep.StartBranches"/> step.
    /// </summary>
    private void PublishBranchesRunning(ReceiverConfig cfg)
    {
        var snapshot = _state.Current;
        var now = DateTimeOffset.UtcNow;

        var recording = snapshot.Recording with
        {
            Enabled = cfg.Recording.Enabled,
            State = cfg.Recording.Enabled ? ReceiverBranchStateValue.Running : ReceiverBranchStateValue.Idle,
            ActivePath = cfg.Recording.Enabled ? _branches.RecordingActivePath : null,
            Since = cfg.Recording.Enabled ? now : null,
        };

        var dash = snapshot.Dash with
        {
            Enabled = cfg.Dash.Enabled,
            State = cfg.Dash.Enabled ? ReceiverBranchStateValue.Running : ReceiverBranchStateValue.Idle,
            ManifestPath = cfg.Dash.Enabled ? _branches.DashManifestPath : null,
            // LastSegmentAt is mutated by the DashBranch on each fragment write — not the
            // orchestrator's concern; left at whatever the previous snapshot held (null at
            // start of a fresh session).
            LastSegmentAt = snapshot.Dash.LastSegmentAt,
        };

        _state.Publish(snapshot with
        {
            Recording = recording,
            Dash = dash,
        });
    }

    /// <summary>
    /// Reset recording/dash sub-statuses to idle + clear active paths on teardown or
    /// after a failed start. Mirror of <see cref="PublishBranchesRunning"/>.
    /// </summary>
    private void ClearBranchStatuses()
    {
        var snapshot = _state.Current;
        var recording = snapshot.Recording with
        {
            State = ReceiverBranchStateValue.Idle,
            ActivePath = null,
            Since = null,
        };
        var dash = snapshot.Dash with
        {
            State = ReceiverBranchStateValue.Idle,
            ManifestPath = null,
            LastSegmentAt = null,
        };
        _state.Publish(snapshot with
        {
            Recording = recording,
            Dash = dash,
        });
    }

    /// <summary>
    /// Map an in-flight exception to the (errorCode, message) tuple the endpoint handler
    /// will emit. Typed Receiver runtime exceptions carry their own
    /// <see cref="ReceiverRuntimeException.ErrorCode"/>; ingest-layer faults surface via
    /// <see cref="IRtspIngestPipeline.LastFault"/>; everything else collapses to
    /// <see cref="ErrorCodes.InternalError"/>.
    /// </summary>
    private (string Code, string Message) MapExceptionToError(Exception ex)
    {
        return ex switch
        {
            ReceiverRuntimeException rex => (rex.ErrorCode, rex.Message),
            SourceUnreachableException => (ErrorCodes.SourceUnreachable, ex.Message),
            HttpRequestException => (ErrorCodes.SourceRuntimeFailed, ex.Message),
            _ when _ingest.LastFault is { } fault => (fault.Code, fault.Message),
            _ => (ErrorCodes.InternalError, $"{ex.GetType().Name}: {ex.Message}"),
        };
    }

    /// <summary>Atomic CAS reservation of the single in-flight /start slot.</summary>
    private bool TryReserveStart() => Interlocked.CompareExchange(ref _startInFlight, 1, 0) == 0;

    private void ReleaseStart() => Interlocked.Exchange(ref _startInFlight, 0);
}
