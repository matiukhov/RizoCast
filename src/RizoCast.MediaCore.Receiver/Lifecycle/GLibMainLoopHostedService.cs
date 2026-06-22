using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace RizoCast.MediaCore.Receiver.Lifecycle;

/// <summary>
/// Public DI extension for wiring <see cref="GLibMainLoopHostedService"/> without exposing the
/// <see langword="internal"/> service type. Mirrors the Source-side <c>RtspServerHost</c> pattern.
/// </summary>
public static class GLibMainLoopServicesExtensions
{
    /// <summary>
    /// Registers the receiver-side GLib <c>MainLoop</c> drain as an <see cref="IHostedService"/>.
    /// MUST be invoked after <c>GstRuntime.EnsureInitialized</c> (typically right after
    /// <c>ReceiverStartupHostedService</c>) so <c>g_main_loop_new</c> lands on an initialised
    /// GLib runtime (ADR-0028).
    /// </summary>
    public static IServiceCollection AddReceiverGLibMainLoop(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHostedService<GLibMainLoopHostedService>();
        return services;
    }
}

/// <summary>
/// Owns a process-wide <see cref="GLib.MainLoop"/> on a dedicated background thread for the
/// Receiver host (ADR-0028). Exists for ONE reason: drain the finalizer-scheduled native
/// unrefs gstreamer-sharp queues on the default <c>GMainContext</c> whenever a managed
/// <c>GLib.Opaque</c> wrapper (<c>Gst.Buffer</c>/<c>Sample</c>/<c>Caps</c>/<c>MapInfo</c>/<c>Pad</c>…)
/// is finalized.
///
/// <para>
/// <b>Why.</b> <c>GLib.Opaque.~Opaque()</c> defers the real <c>g_object_unref</c> via
/// <c>GLib.Timeout.Add</c>, which registers a source on the default <c>GMainContext</c>.
/// Without a running <see cref="GLib.MainLoop"/> on that context the source never dispatches:
/// the <c>TimeoutProxy</c> stays pinned (managed leak) and the native unref never runs
/// (dominant native leak — ~70 MB/min under active media plane, e.g. 583 MB in 6 min on the
/// 2026-05-22 dump). Source.Host avoids this because <c>RtspServerHost</c> already runs a
/// MainLoop (gst-rtsp-server requires one); the Receiver needs its own.
/// </para>
///
/// <para>
/// <b>Boot ordering.</b> Registered after <c>ReceiverStartupHostedService</c> (which runs
/// <c>Gst.Application.Init</c>, making <c>g_main_loop_new</c> safe) and before
/// <c>MediaPlaneBridgeHostedService</c>, so the loop iterates before any pipeline is built.
/// </para>
///
/// <para>
/// <b>Start-race avoidance.</b> Spinning the thread straight into <c>_loop.Run()</c> races a
/// <c>StopAsync</c> <c>Quit()</c> that lands before <c>Run</c> sets <c>is_running=TRUE</c>
/// (which would then iterate forever). Closed by queueing a one-shot <c>GLib.Idle.Add</c>
/// before <c>Run()</c>; its handler signals a <see cref="ManualResetEventSlim"/> from the
/// first iteration. <see cref="StartAsync"/> waits on it, so any later <c>Quit</c> lands in
/// an iterating loop and unblocks <c>Run</c> deterministically.
/// </para>
/// </summary>
internal sealed class GLibMainLoopHostedService : IHostedService, IDisposable
{
    /// <summary>Event ID range 7500–7599 reserved for GLib main-loop infrastructure events.</summary>
    private static readonly EventId LoopStartedEvent = new(7500, "GLib-mainloop-started");
    private static readonly EventId LoopStoppedEvent = new(7501, "GLib-mainloop-stopped");
    private static readonly EventId LoopStartTimeoutEvent = new(7502, "GLib-mainloop-start-timeout");
    private static readonly EventId LoopStopTimeoutEvent = new(7503, "GLib-mainloop-stop-timeout");

    /// <summary>Budget for the loop thread to reach its first iteration before failing host start. Generous — normally microseconds; a multi-second delay means a wedged scheduler, which we don't silently tolerate.</summary>
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Budget for the loop thread to exit after <c>Quit</c>. On overrun we log and continue — the process is shutting down and a leaked background thread is acceptable then.</summary>
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

    private readonly ILogger<GLibMainLoopHostedService> _logger;
    private readonly ManualResetEventSlim _loopStarted = new(initialState: false);

    private GLib.MainLoop? _loop;
    private Thread? _thread;

    /// <summary>Pinned managed delegate for the one-shot start-barrier idle source. Stored as a field (not a stack-local) to make the rooting story explicit — <c>GLib.Idle.Add</c> hands the closure to native code via a GCHandle.</summary>
    private GLib.IdleHandler? _startBarrierHandler;

    public GLibMainLoopHostedService(ILogger<GLibMainLoopHostedService> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Creates the <see cref="GLib.MainLoop"/>, spawns the dedicated loop thread, and
    /// blocks until the loop has begun iterating.
    /// </summary>
    /// <exception cref="InvalidOperationException">Loop thread did not reach its first iteration within <see cref="StartTimeout"/> (hung scheduler or <c>Gst.Application.Init</c> never completed) — fatal, so we fail boot rather than run a non-draining loop.</exception>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _loop = new GLib.MainLoop();
        _thread = new Thread(LoopThreadEntry)
        {
            IsBackground = true,
            Name = "rzc-receiver-glib-loop",
        };
        _thread.Start();

        // Block until the start-barrier idle fires (= loop iterating), else a Quit() before
        // Run() starts loses the race (glib's is_running=TRUE-on-Run-entry semantics).
        if (!_loopStarted.Wait(StartTimeout, cancellationToken))
        {
            _logger.Log(LogLevel.Error, LoopStartTimeoutEvent,
                exception: null,
                state: StartTimeout,
                formatter: (t, _) => $"GLib main-loop did not reach its first iteration within {t.TotalSeconds}s; aborting host start.");
            throw new InvalidOperationException(
                $"GLib main-loop did not start within {StartTimeout.TotalSeconds}s — receiver finalizer drain will not work.");
        }

        _logger.Log(LogLevel.Information, LoopStartedEvent,
            exception: null,
            state: _thread.Name!,
            formatter: (n, _) => $"GLib main-loop iterating on dedicated thread · name={n}");

        return Task.CompletedTask;
    }

    /// <summary>
    /// Signals the loop to exit (<see cref="GLib.MainLoop.Quit"/>) and joins the thread.
    /// Idempotent — a second call after a successful stop is a no-op.
    /// </summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (_loop is null)
        {
            return Task.CompletedTask;
        }

        // g_main_loop_quit sets is_running=FALSE and wakes the context (eventfd/pipe), so
        // the loop's next iteration falls out of the while-loop and Run() returns. Safe to
        // call from any thread.
        _loop.Quit();

        if (_thread is not null)
        {
            if (!_thread.Join(StopTimeout))
            {
                // Wedged loop thread is non-fatal at shutdown (process is exiting). Log for
                // diagnostics — repeated occurrences indicate something stuck in the main
                // context (e.g. a native callback in an infinite loop).
                _logger.Log(LogLevel.Warning, LoopStopTimeoutEvent,
                    exception: null,
                    state: StopTimeout,
                    formatter: (t, _) => $"GLib main-loop thread did not exit within {t.TotalSeconds}s after Quit; proceeding with shutdown.");
            }
        }

        _logger.Log(LogLevel.Information, LoopStoppedEvent,
            exception: null,
            state: 0,
            formatter: (_, _) => "GLib main-loop stopped");

        _loop = null;
        _thread = null;
        _startBarrierHandler = null;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Loop thread entry point. Enqueues the start-barrier idle source on the default
    /// <c>GMainContext</c> before the blocking <c>Run()</c> call, so the first iteration
    /// signals <see cref="_loopStarted"/> and unblocks <see cref="StartAsync"/>.
    /// </summary>
    private void LoopThreadEntry()
    {
        // Idle.Add queues on the default GMainContext that Run() iterates. Handler returns
        // false → source removed after one dispatch; IdleProxy self-disposes on false, so
        // this one-shot does not leak (unlike the bug class this service prevents).
        _startBarrierHandler = SignalStarted;
        GLib.Idle.Add(_startBarrierHandler);

        try
        {
            _loop!.Run();
        }
        catch (Exception ex)
        {
            // Run() only throws on an unrecoverable native GLib panic. Log and exit the
            // thread; the process is effectively broken but diagnostics still help.
            _logger.LogCritical(ex, "GLib main-loop thread terminated unexpectedly; finalizer drain is now offline.");
            // Signal started so StartAsync doesn't deadlock waiting for a dead loop.
            _loopStarted.Set();
        }
    }

    /// <summary>
    /// One-shot idle handler that runs on the loop thread during the first iteration of
    /// <see cref="GLib.MainLoop.Run"/>. Signalling the event here proves the loop is
    /// actually dispatching sources — not merely that the thread has been started.
    /// </summary>
    private bool SignalStarted()
    {
        _loopStarted.Set();
        // false → remove the source. The IdleProxy disposes itself per glib-sharp's
        // SourceProxy.Handler logic, so the one-shot doesn't accumulate.
        return false;
    }

    public void Dispose()
    {
        _loopStarted.Dispose();
    }
}
