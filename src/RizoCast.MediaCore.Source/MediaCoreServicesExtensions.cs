using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using RizoCast.MediaCore.Source.Lifecycle;
using RizoCast.MediaCore.Source.Pipeline;
using RizoCast.MediaCore.Source.Preview;
using RizoCast.MediaCore.Source.Rtsp;

namespace RizoCast.MediaCore.Source;

/// <summary>
/// Single DI entry point for the Source media plane (RTSP server, shared capture pipeline, preview/levels).
/// The host calls <see cref="AddSourceMediaCore"/> once after <c>AddRizoCastSource()</c> (CLAUDE.md §Library-first).
///
/// <para>
/// <b>GStreamer init contract.</b> Services here assume the native runtime is already initialised by
/// <c>RizoCast.Source.Capture.GstRuntime</c>
/// (<see href="../../docs/adr/0012-gstreamer-sharp-acquisition-via-nuget.md">ADR-0012</see> +
/// <see href="../../docs/adr/0013-portable-distribution-windows-x64.md">ADR-0013</see>), driven by
/// <c>SourceBootstrapHostedService</c>. <c>IHostedService</c>s start in registration order, so registering
/// <c>AddRizoCastSource()</c> first guarantees init completes before any media-plane code touches an element.
/// Not duplicated here — that would need a circular reference or a third "runtime" project.
/// </para>
/// </summary>
public static class MediaCoreServicesExtensions
{
    /// <summary>Wires the media-plane services (capture lifecycle, pipeline host, RTSP server, preview/levels)
    /// into the host's DI container.</summary>
    /// <param name="services">The host's DI service collection.</param>
    /// <returns>The same <paramref name="services"/> for fluent chaining.</returns>
    public static IServiceCollection AddSourceMediaCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // CapturePipelineHost backs ICapturePipelineHost; NoopPipelineHost stays as a test double only.
        services.AddSingleton<CaptureSourceFactory>();
        services.AddSingleton<ICapturePipelineHost, CapturePipelineHost>();
        services.AddSingleton<ICaptureLifecycle, CaptureLifecycle>();

        // Device-scoped levels latch (ADR-0057 (d)). Written by DeviceMediaBinding (RTSP) and DevicePreviewHost;
        // read by GET /api/devices/{name}/levels.
        services.AddSingleton<DeviceLevelsSnapshotStore>();

        // Per-connection device-preview factory (ADR-0057 (d)). Lambda-registered to bundle the INTERNAL
        // ICapturePipelineHost behind the public factory seam.
        services.AddSingleton(sp => new Pipeline.DevicePreviewFactory(
            sp.GetRequiredService<ICapturePipelineHost>(),
            sp.GetRequiredService<ICaptureLifecycle>(),
            sp.GetRequiredService<DeviceLevelsSnapshotStore>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>()));

        // Per-connection CATALOG-device preview factory (ADR-0069). Standalone capture→jpeg pipeline for a
        // hardware device not (yet) a pool source — needs only the internal CaptureSourceFactory.
        services.AddSingleton(sp => new Pipeline.CatalogPreviewFactory(
            sp.GetRequiredService<CaptureSourceFactory>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>()));

        // MJPEG connection registry. Each preview stream registers its CTS so /runtime/stop and config-change
        // can force-close active streams before ForceCloseAsync. The HTTP request lifecycle is the subscription.
        services.AddSingleton<PreviewConnectionRegistry>();

        // ICaptureCatalogReader + ICaptureConfigReader adapters are registered in RizoCast.Source (not here, so
        // this file doesn't reverse the project arrow).

        // RTSP server hosted service (auth preflight rejects basic mode per ADR-0016). Singleton FIRST so the
        // hosted-service mapping and the IRtspClientKicker / viewer-count / device-runtime mappings all resolve
        // the SAME instance (else each would build its own).
        services.AddSingleton<RtspServerHost>();
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<RtspServerHost>());
        // Exposes client-kick to /api/runtime/stop without leaking RtspServerHost's internal type.
        services.AddSingleton<IRtspClientKicker>(sp => sp.GetRequiredService<RtspServerHost>());
        // ADR-0065: live viewer count + change notification for the state feed and status bar.
        services.AddSingleton<IRtspViewerCount>(sp => sp.GetRequiredService<RtspServerHost>());
        // ADR-0065: per-device live runtime (active + viewer count) for the state feed.
        services.AddSingleton<IDeviceRuntimeProvider>(sp => sp.GetRequiredService<RtspServerHost>());

        return services;
    }
}
