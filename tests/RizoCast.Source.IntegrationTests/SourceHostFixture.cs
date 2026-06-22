using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace RizoCast.Source.IntegrationTests;

/// <summary>
/// Spawns a <c>Source.Host.exe</c> subprocess for a single test, waits for it to become
/// healthy, exposes an <see cref="HttpClient"/> rooted at the per-test admin port, and tears
/// down cleanly on disposal. Per-test instance — there is no shared host across cases
/// (xunit's <c>parallelizeTestCollections=false</c> keeps execution serial because every case
/// boots a full host + GStreamer runtime; the admin port itself is dynamic since the W10.8 H3
/// fixture migration — Source.Host binds Kestrel from the config's listener slice, so the
/// suite no longer requires 5444 to be free).
///
/// <para>
/// <b>Binary discovery.</b> Resolved in order:
/// <list type="number">
/// <item>Env var <c>RIZOCAST_IT_BINARY</c> — explicit override, used by the CI workflow
/// to point at a published portable bundle.</item>
/// <item><c>publish/source/Source.Host.exe</c> — portable build, preferred when present
/// (bundled GStreamer = reproducible).</item>
/// <item><c>src/Source.Host/bin/Debug/net10.0/Source.Host.exe</c> — dev build, fallback.</item>
/// </list>
/// </para>
///
/// <para>
/// <b>Working directory layout.</b> Each test gets a fresh
/// <c>%TEMP%/rizocast-it/&lt;runId&gt;/&lt;testName&gt;/</c> tree containing
/// <c>source.config.json</c> + <c>logs/</c>. The directory survives a failed test (for
/// post-mortem) and is best-effort deleted on success.
/// </para>
/// </summary>
public sealed class SourceHostFixture : IAsyncDisposable
{
    private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProcessExitTimeout = TimeSpan.FromSeconds(5);

    private readonly string _testName;
    private readonly Process _process;
    private readonly string _stdoutLogPath;
    private readonly string _stderrLogPath;
    private readonly List<string> _stdoutLines = new();
    private readonly List<string> _stderrLines = new();

    public string TempRoot { get; }
    public string ConfigPath { get; }
    public HttpClient Http { get; }

    private SourceHostFixture(string testName, string tempRoot, string configPath, Process process, string stdoutLog, string stderrLog, int adminPort)
    {
        _testName = testName;
        TempRoot = tempRoot;
        ConfigPath = configPath;
        _process = process;
        _stdoutLogPath = stdoutLog;
        _stderrLogPath = stderrLog;
        Http = new HttpClient
        {
            // Per-test dynamic admin port — must match the listener.port the test wrote into
            // the config file (ConfigBuilder.Build adminPort).
            BaseAddress = new Uri($"http://127.0.0.1:{adminPort}"),
            // Long timeout — runtime/start can take several seconds while GStreamer
            // pipelines are constructed; the per-call retry-loops in tests handle the
            // short-timeout case explicitly.
            Timeout = TimeSpan.FromSeconds(20),
        };
    }

    /// <summary>
    /// Spawn the host, wait for <c>/healthz</c> to return 200, and return the fixture.
    /// Throws <see cref="TimeoutException"/> if the host doesn't become healthy in time;
    /// the test sees the failure and the temp dir is preserved for inspection (the
    /// fixture's DisposeAsync still runs, but it intentionally doesn't delete the dir
    /// on a failure path — that's handled by the test orchestrator).
    /// </summary>
    public static async Task<SourceHostFixture> LaunchAsync(string testName, string configFile, int adminPort, CancellationToken ct = default)
    {
        var tempRoot = Path.GetDirectoryName(Path.GetFullPath(configFile))
            ?? throw new ArgumentException("ConfigFile path has no parent directory.", nameof(configFile));
        var stdoutPath = Path.Combine(tempRoot, "host-stdout.log");
        var stderrPath = Path.Combine(tempRoot, "host-stderr.log");

        var exe = ResolveHostBinary();
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            // --config: explicit path to the per-test JSON we wrote. --data-dir: the
            // temp tree's root; Source.Host treats it as the base for its own logs
            // (so they don't pollute the dev tree under src/Source.Host/data).
            ArgumentList = { "--config", configFile, "--data-dir", tempRoot },
            // WorkingDirectory under the binary's directory so the GStreamer runtime
            // probe in Source.Host's startup picks up a sibling runtime/ folder when
            // running against a portable bundle. For dev builds (no runtime/) the
            // probe falls through to operator-provisioned PATH, which is what we want.
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        // Clear any GST_PLUGIN_PATH_* env vars the test process may have set via
        // GstTestRuntime to pin its OWN probe pipeline against the portable bundle.
        // Source.Host has its own GstRuntime that probes for a sibling runtime/ folder
        // and otherwise falls back to operator-provisioned PATH. Inheriting our pinned
        // GST_PLUGIN_PATH_1_0 would force Source.Host to scan only the portable bundle's
        // plugin directory, which can be stale relative to the operator's install
        // (the gstpango.dll + Pango deps were added in Wave 2 of the test infra and a
        // pre-Wave-2 portable bundle on disk would silently miss clockoverlay). Letting
        // the subprocess do its own discovery removes that coupling. Use TryGetValue +
        // Remove rather than blind Remove so we can also strip the portable bundle's
        // bin path from PATH if it leaked into the test process's env.
        psi.Environment.Remove("GST_PLUGIN_PATH_1_0");
        psi.Environment.Remove("GST_PLUGIN_SYSTEM_PATH_1_0");
        // Disable the per-machine data/<MachineGuid>/ namespace (Source.Host Program.cs) so the host
        // reads the EXACT --config we pre-wrote and writes logs/hardware-map under tempRoot verbatim.
        // The suite is black-box over the media plane, not the machine-binding feature, and relies on
        // deterministic config/artifact paths.
        psi.Environment["RIZOCAST_DISABLE_DATA_NAMESPACE"] = "1";
        // Strip the portable bundle's bin path from PATH so Source.Host doesn't load
        // gstreamer-1.0-0.dll from the stale bundle when its own GstRuntime falls
        // through to operator-provisioned mode. This is the load-bearing fix that
        // env-var clearing alone misses — PATH prepend by the test process persists
        // through to the subprocess's PATH inheritance.
        if (psi.Environment.TryGetValue("PATH", out var currentPath) && !string.IsNullOrEmpty(currentPath))
        {
            var portableBin = "publish\\source\\runtime\\bin";
            var entries = currentPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            var filtered = new List<string>(entries.Length);
            foreach (var e in entries)
            {
                if (!e.EndsWith(portableBin, StringComparison.OrdinalIgnoreCase))
                {
                    filtered.Add(e);
                }
            }
            psi.Environment["PATH"] = string.Join(Path.PathSeparator, filtered);
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var fixture = new SourceHostFixture(testName, tempRoot, configFile, process, stdoutPath, stderrPath, adminPort);
        // Hook event handlers BEFORE Start so we don't miss early output. Lambdas
        // capture the fixture's List<string> fields by reference; every subsequent
        // line lands in the same instances that FlushLogsAsync will read on dispose.
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (fixture._stdoutLines) fixture._stdoutLines.Add(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (fixture._stderrLines) fixture._stderrLines.Add(e.Data); };

        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start Source.Host process from '{exe}'.");
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await fixture.WaitForHealthyAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await fixture.FlushLogsAsync().ConfigureAwait(false);
            await fixture.KillProcessAsync().ConfigureAwait(false);
            throw;
        }

        return fixture;
    }

    /// <summary>
    /// Poll <c>/healthz</c> until it returns 200 or the timeout elapses. Surfaces a
    /// descriptive error including the captured stderr so failure to start (typically
    /// a missing GStreamer DLL or a port collision) is debuggable from the test output.
    /// </summary>
    private async Task WaitForHealthyAsync(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + HealthTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (_process.HasExited)
            {
                throw new InvalidOperationException(
                    $"Source.Host exited before becoming healthy. Code={_process.ExitCode}. "
                    + $"Last stderr: {GetTailJoined(_stderrLines, 10)}");
            }
            try
            {
                using var resp = await Http.GetAsync("/healthz", ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // Connection refused / reset while the host is still binding Kestrel.
                // Expected during the first second after process start; keep polling.
            }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"Source.Host did not respond to /healthz within {HealthTimeout.TotalSeconds:F0}s. "
            + $"Last stderr: {GetTailJoined(_stderrLines, 10)}");
    }

    /// <summary>
    /// Poll <c>/api/runtime/status</c> until the returned JSON's <c>state</c> field
    /// equals one of <paramref name="expected"/>. Throws <see cref="TimeoutException"/>
    /// after <paramref name="timeout"/> — typically called with 15 s for "starting →
    /// running" and 5 s for "stopping → idle".
    /// </summary>
    public async Task WaitForRuntimeStateAsync(string[] expected, TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        string? lastState = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var resp = await Http.GetAsync("/api/runtime/status", ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    // Minimal JSON extraction — we only need the `state` string. Avoiding
                    // a full deserialize keeps the test free of a dependency on the
                    // RuntimeStatus DTO's exact shape (which is allowed to evolve).
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("state", out var stateElem))
                    {
                        lastState = stateElem.GetString();
                        foreach (var e in expected)
                        {
                            if (string.Equals(lastState, e, StringComparison.Ordinal))
                            {
                                return;
                            }
                        }
                    }
                }
            }
            catch (HttpRequestException) { /* host transient — retry */ }
            catch (JsonException) { /* incomplete response under race — retry */ }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"Runtime state did not reach [{string.Join(",", expected)}] within {timeout.TotalSeconds:F0}s. "
            + $"Last observed: '{lastState ?? "<none>"}'.");
    }

    public async ValueTask DisposeAsync()
    {
        // Best-effort graceful stop. Failure here is tolerated — Kill below is the
        // authoritative cleanup.
        try
        {
            if (!_process.HasExited)
            {
                using var stopResp = await Http.PostAsync("/api/runtime/stop", content: null!).ConfigureAwait(false);
                // Wait briefly for runtime to reach idle; if the host is already torn
                // down (e.g. test threw before runtime/start), this times out fast.
                try
                {
                    await WaitForRuntimeStateAsync(new[] { "idle" }, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (TimeoutException) { /* expected when host is mid-teardown */ }
            }
        }
        catch (Exception) { /* swallow — Kill is next */ }

        await FlushLogsAsync().ConfigureAwait(false);
        await KillProcessAsync().ConfigureAwait(false);
        Http.Dispose();
        _process.Dispose();
    }

    private async Task KillProcessAsync()
    {
        if (_process.HasExited) return;
        try
        {
            // entireProcessTree=true catches any child processes spawned by Source.Host
            // (e.g., a `dotnet` shim if the binary was launched via `dotnet run` — not
            // our path, but defensive). On a clean direct-exe launch this is just the
            // single Source.Host.exe.
            _process.Kill(entireProcessTree: true);
            await Task.Run(() => _process.WaitForExit((int)ProcessExitTimeout.TotalMilliseconds)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Process may have exited between HasExited check and Kill — race is safe
            // because Kill is idempotent on already-exited processes (throws Win32Exception
            // which we ignore).
        }
    }

    private async Task FlushLogsAsync()
    {
        try
        {
            await File.WriteAllLinesAsync(_stdoutLogPath, _stdoutLines).ConfigureAwait(false);
            await File.WriteAllLinesAsync(_stderrLogPath, _stderrLines).ConfigureAwait(false);
        }
        catch (IOException) { /* best-effort */ }
    }

    private static string GetTailJoined(List<string> lines, int count)
    {
        lock (lines)
        {
            var start = Math.Max(0, lines.Count - count);
            return string.Join(" | ", lines.GetRange(start, lines.Count - start));
        }
    }

    private static string ResolveHostBinary()
    {
        var envOverride = Environment.GetEnvironmentVariable("RIZOCAST_IT_BINARY");
        if (!string.IsNullOrEmpty(envOverride))
        {
            if (!File.Exists(envOverride))
            {
                throw new FileNotFoundException(
                    $"RIZOCAST_IT_BINARY is set to '{envOverride}' but the file does not exist.", envOverride);
            }
            return envOverride;
        }

        // Walk up from the test assembly's load location and probe the known binary
        // locations in priority order:
        //   1. Portable test bundle: <bundle>\source\Source.Host.exe. Detected via
        //      FindBundleRoot which requires BOTH the source\ and runner\ siblings,
        //      so a stale <repo>\publish\source\ alone doesn't accidentally match.
        //      When running from the bundle this wins — it's the freshly-built
        //      Source.Host whose runtime\ subfolder the runner also consumes.
        //   2. Dev build (matches the active source tree — relevant for `dotnet test`
        //      after `dotnet build` in the repo).
        //   3. Repo-level portable bundle (<repo>\publish\source\) as last-resort
        //      fallback for legacy workflows that pre-date publish-tests.ps1.
        // A stale repo-level publish\source\ would otherwise be picked first when
        // reversed and silently shadow freshly-recompiled MediaCore.Source.dll.
        var bundleRoot = FindBundleRoot();
        if (bundleRoot is not null)
        {
            return Path.Combine(bundleRoot, "source", "Source.Host.exe");
        }
        var probe = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && probe is not null; i++)
        {
            var dev = Path.Combine(probe, "src", "Source.Host", "bin", "Debug", "net10.0", "Source.Host.exe");
            if (File.Exists(dev)) return dev;
            var portable = Path.Combine(probe, "publish", "source", "Source.Host.exe");
            if (File.Exists(portable)) return portable;
            probe = Directory.GetParent(probe)?.FullName;
        }

        throw new FileNotFoundException(
            "Could not locate Source.Host.exe. Build the solution first (dotnet build RizoCast.slnx) "
            + "or publish a portable bundle (build/publish-source.ps1), "
            + "or set the RIZOCAST_IT_BINARY environment variable to an explicit path.");
    }

    /// <summary>
    /// Allocate a free TCP port via the bind-port-0 trick. Releases the port immediately
    /// after reading the assigned number so Source.Host can claim it. There is a TOCTOU
    /// race against any other process binding the same port in the gap; in practice this
    /// is the standard pattern and we accept the rare flake (manifests as the host
    /// failing healthz with "port in use" — visible in stderr log).
    /// </summary>
    public static int AllocateFreePort()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>
    /// Walk up from <see cref="AppContext.BaseDirectory"/> looking for the portable-test
    /// bundle root — the directory built by <c>build/publish-tests.ps1</c> that has
    /// <c>source\Source.Host.exe</c> + <c>runner\RizoCast.Source.IntegrationTests.dll</c>
    /// + <c>runtime\</c> as siblings. Returns the bundle root path when found, otherwise
    /// null (dev workflow — repo layout). Stable contract: any caller that needs the
    /// bundle's <c>source\</c>, <c>runner\</c>, or <c>runtime\</c> directories can build
    /// its paths from the returned root.
    /// </summary>
    public static string? FindBundleRoot()
    {
        var probe = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && probe is not null; i++)
        {
            if (File.Exists(Path.Combine(probe, "source", "Source.Host.exe"))
                && File.Exists(Path.Combine(probe, "runner", "RizoCast.Source.IntegrationTests.dll")))
            {
                return probe;
            }
            probe = Directory.GetParent(probe)?.FullName;
        }
        return null;
    }
}
