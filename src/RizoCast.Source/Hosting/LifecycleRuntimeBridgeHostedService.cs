using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using RizoCast.Contracts.Source;
using RizoCast.MediaCore.Source.Lifecycle;
using RizoCast.Source.Runtime;

namespace RizoCast.Source.Hosting;

/// <summary>
/// Bridge that keeps <see cref="SourceRuntimeState"/> aligned with
/// <see cref="ICaptureLifecycle"/>: subscribes to <see cref="ICaptureLifecycle.Changed"/> on host
/// start and forwards every snapshot to <see cref="SourceRuntimeState.SyncFromLifecycle"/>.
///
/// <para>
/// A hosted service so the subscription's lifetime is tied to the host's (avoiding a
/// GC-roots-leak from an unscoped subscription); <see cref="StopAsync"/> detaches before the DI
/// container disposes.
/// </para>
///
/// <para>
/// Pure forwarder. If <c>Changed</c> ever fires on the GLib loop thread, the runtime state's own
/// write-lock serialises the mutation; handlers must be non-blocking per the <c>Changed</c> contract.
/// </para>
/// </summary>
internal sealed class LifecycleRuntimeBridgeHostedService : IHostedService
{
    private readonly ICaptureLifecycle _lifecycle;
    private readonly SourceRuntimeState _runtimeState;

    public LifecycleRuntimeBridgeHostedService(ICaptureLifecycle lifecycle, SourceRuntimeState runtimeState)
    {
        _lifecycle = lifecycle;
        _runtimeState = runtimeState;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Seed from the lifecycle's CURRENT snapshot, else the runtime could stay stale at Idle
        // until the next Changed event (e.g. after a config-driven hot-reload at startup).
        _runtimeState.SyncFromLifecycle(_lifecycle.GetStatus());
        _lifecycle.Changed += OnLifecycleChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _lifecycle.Changed -= OnLifecycleChanged;
        return Task.CompletedTask;
    }

    private void OnLifecycleChanged(object? sender, CaptureLifecycleStatus status) =>
        _runtimeState.SyncFromLifecycle(status);
}
