using System;
using System.IO;
using System.Threading;
using Gst;

namespace RizoCast.Source.IntegrationTests;

/// <summary>
/// Process-wide one-shot gateway for <see cref="Gst.Application.Init()"/> in the test
/// process. Mirrors <c>src/RizoCast.Source/Capture/GstRuntime.cs</c> (which we can't
/// reference per the black-box rule) with the diagnostic GST_DEBUG capture stripped
/// because tests have their own log destinations.
///
/// <para>
/// Runtime discovery order:
/// <list type="number">
/// <item>Walk up from <see cref="AppContext.BaseDirectory"/> probing for
/// <c>publish/source/runtime/</c> — when present, prepend <c>runtime/bin</c> to PATH and
/// pin <c>GST_PLUGIN_PATH_1_0</c> to <c>runtime/lib/gstreamer-1.0</c>. Matches the host's
/// portable-mode probe (ADR-0013).</item>
/// <item>Otherwise fall back to operator-provisioned PATH. Requires GStreamer 1.29+ on
/// the system PATH (the standard dev setup).</item>
/// </list>
/// </para>
/// </summary>
internal static class GstTestRuntime
{
    private static int _initialized;

    public static void EnsureInitialized()
    {
        // Compare-exchange to make this safe under xUnit's parallel test infrastructure
        // even though our runner.json pins maxParallelThreads=1; defensive in case the
        // setting is overridden externally.
        if (Interlocked.CompareExchange(ref _initialized, 1, 0) != 0)
        {
            return;
        }

        ConfigurePortableOrOperatorProvisioned();
        // Empty array overload: GStreamer parses its own arg flags out of this list. We
        // pass none — tests don't need --gst-debug; per-test diagnostics go through
        // the host's logs in the temp tree.
        Application.Init();
    }

    private static void ConfigurePortableOrOperatorProvisioned()
    {
        // Walk up to 8 levels from the assembly's bin dir, probing for either layout:
        //   1. Test bundle:  <bundle>/source/runtime/  (publish-tests.ps1 output —
        //      the runner runs from <bundle>/runner/ so the probe finds source/
        //      one level up).
        //   2. Repo dev:     <repo>/publish/source/runtime/  (publish-source.ps1
        //      output sitting beside the repo source tree).
        // Bundle layout wins when present because that's the canonical "everything
        // ships together" path the operator uses — same GStreamer for runner + host.
        var probe = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && probe is not null; i++)
        {
            // Test-bundle layout first (mirrors SourceHostFixture.FindBundleRoot).
            var bundleRuntimeBin = Path.Combine(probe, "source", "runtime", "bin");
            var bundlePluginPath = Path.Combine(probe, "source", "runtime", "lib", "gstreamer-1.0");
            if (Directory.Exists(bundleRuntimeBin) && Directory.Exists(bundlePluginPath))
            {
                ApplyPortableEnv(bundleRuntimeBin, bundlePluginPath);
                return;
            }
            // Repo dev layout (publish/source/runtime sibling).
            var repoRuntimeBin = Path.Combine(probe, "publish", "source", "runtime", "bin");
            var repoPluginPath = Path.Combine(probe, "publish", "source", "runtime", "lib", "gstreamer-1.0");
            if (Directory.Exists(repoRuntimeBin) && Directory.Exists(repoPluginPath))
            {
                ApplyPortableEnv(repoRuntimeBin, repoPluginPath);
                return;
            }
            probe = Directory.GetParent(probe)?.FullName;
        }
        // No portable bundle — fall through to operator-provisioned. PATH must already
        // contain GStreamer's bin dir for the next Application.Init() call to succeed.
        // We don't probe operator env vars here because gstreamer-sharp itself reads
        // PATH at LoadLibrary time, not GSTREAMER_1_0_ROOT_MSVC_X86_64.
    }

    private static void ApplyPortableEnv(string runtimeBin, string pluginPath)
    {
        // Prepend so the portable runtime wins over any operator dev install. The
        // portable runtime is the same one Source.Host loads, so the test process +
        // host process see the same plugin set + native ABI — a requirement for
        // matching codec/depayloader behaviour.
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        Environment.SetEnvironmentVariable("PATH", runtimeBin + Path.PathSeparator + path);
        Environment.SetEnvironmentVariable("GST_PLUGIN_PATH_1_0", pluginPath);
        // Blank GST_PLUGIN_SYSTEM_PATH_1_0 so GStreamer's plugin scan doesn't also
        // pull in any system-wide install (which could differ in version).
        Environment.SetEnvironmentVariable("GST_PLUGIN_SYSTEM_PATH_1_0", string.Empty);
    }
}
