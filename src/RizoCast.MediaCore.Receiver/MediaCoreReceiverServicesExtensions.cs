using Microsoft.Extensions.DependencyInjection;
using RizoCast.MediaCore.Receiver.Branching;
using RizoCast.MediaCore.Receiver.Dash;
using RizoCast.MediaCore.Receiver.Ingest;

namespace RizoCast.MediaCore.Receiver;

/// <summary>
/// DI entry point for the Receiver media plane (shared <c>rtspsrc</c> ingest pipeline +
/// <c>BranchManager</c> + recording / LL-DASH branches).
///
/// <para>
/// <b>Init contract.</b> <see cref="GstRuntime.EnsureInitialized"/> (ADR-0022) must run before
/// any service here touches a GStreamer element. Enforced by start order: <c>Receiver.Host</c>
/// calls <c>AddRizoCastReceiver</c> (queues <c>ReceiverStartupHostedService</c>, which inits)
/// before <c>AddReceiverMediaCore</c>, and only the orchestrator — not the constructors here —
/// calls <see cref="Ingest.IRtspIngestPipeline.StartAsync"/>.
/// </para>
/// </summary>
public static class MediaCoreReceiverServicesExtensions
{
    /// <summary>
    /// Registers the Receiver media-plane singletons: <see cref="Ingest.IRtspIngestPipeline"/>
    /// (one pipeline per process, recycled on <c>runtime/restart</c>) and
    /// <see cref="Branching.IBranchManager"/>. The <c>IReceiverConfigReader</c> adapter is NOT
    /// registered here — it lives in <c>RizoCast.Receiver</c> to keep the project arrow one-way.
    /// </summary>
    public static IServiceCollection AddReceiverMediaCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<IBranchManager, BranchManager>();
        services.AddSingleton<IRtspIngestPipeline, RtspIngestPipeline>();

        // LL-DASH segment registry — bridges DashBranch (writer) and DashStreamEndpoints
        // (reader). Both interfaces resolve to the same singleton so writer + reader share a
        // coherent view of in-flight segments.
        services.AddSingleton<DashSegmentRegistry>();
        services.AddSingleton<IDashSegmentRegistry>(sp => sp.GetRequiredService<DashSegmentRegistry>());
        services.AddSingleton<IDashSegmentRegistryWriter>(sp => sp.GetRequiredService<DashSegmentRegistry>());

        return services;
    }
}
