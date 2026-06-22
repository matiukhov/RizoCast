using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace RizoCast.Source.Capture;

/// <summary>
/// Production <see cref="IEncoderProber"/> running crash-prone encoder probes in short-lived
/// child processes per
/// <see href="../../../docs/adr/0048-subprocess-isolated-codec-probe.md">ADR-0048</see>. A
/// native <c>c0000005</c> / heap corruption while registering an <c>nv*</c>/<c>qsv*</c>/<c>mf*</c>
/// element is uncatchable in-process and previously took down <c>Source.Host</c> (ADR-0024).
/// In a sacrificial child it's contained: the parent sees a non-zero exit / watchdog timeout and
/// reports <c>Available=false</c> with <c>probe_crashed</c> / <c>probe_timeout</c>.
///
/// <para>
/// Batching (ADR-0048 §Batching): software-only elements share <b>one</b> child; each
/// hardware-risky element gets its <b>own</b> so one crasher can't take its neighbours down.
/// Children run <b>serially</b> — first-instance driver contexts (CUDA/NVENC/D3D11) aren't
/// re-entrant, now across processes too.
/// </para>
///
/// <para>
/// <see cref="RefreshPresenceAsync"/> delegates straight to the in-process prober: pure
/// <c>factory_find</c>, no instantiation, no crash surface — no reason to pay the spawn cost
/// (ADR-0048 keeps <c>startup-fast</c> refresh in-process).
/// </para>
/// </summary>
internal sealed class SubprocessCodecProber : IEncoderProber
{
    /// <summary>
    /// Per-child watchdog. 30 s covers a full GStreamer re-init plus a slow driver-context init
    /// for one hardware encoder; a child hanging past this (wedged driver init) is killed and its
    /// elements reported <c>probe_timeout</c>.
    /// </summary>
    private static readonly TimeSpan ChildTimeout = TimeSpan.FromSeconds(30);

    /// <summary>CLI flag the child binary dispatches on (see <see cref="CodecProbeChild"/>).</summary>
    private const string ProbeCodecsFlag = "--probe-codecs";

    /// <summary>Repeatable per-element flag carried to the child.</summary>
    private const string ElementFlag = "--element";

    private static readonly EventId ChildCrashEvent = new(4210, "Probe-child-crash");
    private static readonly EventId ChildTimeoutEvent = new(4211, "Probe-child-timeout");

    private readonly GstEncoderProber _inProcessProber;
    private readonly ILogger<SubprocessCodecProber> _logger;

    /// <param name="inProcessProber">Concrete in-process prober — owns <see cref="RefreshPresenceAsync"/> (presence-only, no crash surface) and the <see cref="GstEncoderProber.ProbeSingle"/> logic the children re-enter.</param>
    /// <param name="logger">Diagnostics sink; child stderr is logged here at Warning on crash/timeout.</param>
    public SubprocessCodecProber(GstEncoderProber inProcessProber, ILogger<SubprocessCodecProber> logger)
    {
        _inProcessProber = inProcessProber;
        _logger = logger;
    }

    public async Task<IReadOnlyList<ProbeResult>> ProbeAllAsync(CancellationToken cancellationToken)
    {
        var inventory = CodecProbeInventory.Elements;

        // Keyed by element name; reassembled in canonical inventory order at the end so the
        // IEncoderProber contract (one deterministic entry per element) holds regardless of batching.
        var byElement = new Dictionary<string, ProbeResult>(StringComparer.Ordinal);

        // Partition: software-only share one child, each hardware-risky gets its own (ADR-0048
        // §Batching). Inventory order preserved within the SW batch for legible child stdout.
        var softwareBatch = new List<string>();
        var hardwareElements = new List<string>();
        foreach (var (element, _) in inventory)
        {
            if (CodecProbeInventory.IsHardwareRisky(element))
            {
                hardwareElements.Add(element);
            }
            else
            {
                softwareBatch.Add(element);
            }
        }

        // One child for the whole software batch.
        if (softwareBatch.Count > 0)
        {
            await RunChildAsync(softwareBatch, byElement, cancellationToken).ConfigureAwait(false);
        }

        // One child per hardware-risky element, serially (driver contexts not re-entrant).
        foreach (var element in hardwareElements)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await RunChildAsync(new[] { element }, byElement, cancellationToken).ConfigureAwait(false);
        }

        // Reassemble in canonical inventory order. An element with no parseable result line
        // degrades to probe_crashed — never dropped, so CodecMapBuilder sees the complete set.
        var ordered = new List<ProbeResult>(inventory.Count);
        foreach (var (element, category) in inventory)
        {
            ordered.Add(byElement.TryGetValue(element, out var result)
                ? result
                : new ProbeResult(element, category, Available: false,
                    UnavailableReason: "probe_crashed", Profile: null));
        }
        return ordered;
    }

    public Task<IReadOnlyList<ProbeResult>> RefreshPresenceAsync(
        IReadOnlyList<ProbeResult> cachedResults,
        CancellationToken cancellationToken)
        // Presence-only refresh has no instantiation and thus no crash surface — keep it
        // in-process to avoid the spawn cost (ADR-0048: startup-fast stays in-process).
        => _inProcessProber.RefreshPresenceAsync(cachedResults, cancellationToken);

    /// <summary>
    /// Spawn one <c>--probe-codecs</c> child for <paramref name="elements"/>, read its stdout
    /// JSON Lines under the <see cref="ChildTimeout"/> watchdog, and record each result into
    /// <paramref name="sink"/>. Any element the child was responsible for that doesn't yield a
    /// parseable line is recorded <c>probe_crashed</c>; a watchdog timeout records every
    /// responsible element as <c>probe_timeout</c> after killing the process tree.
    /// </summary>
    private async Task RunChildAsync(
        IReadOnlyList<string> elements,
        Dictionary<string, ProbeResult> sink,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            // Re-enter the SAME running binary in --probe-codecs mode. ProcessPath is the host
            // exe even under `dotnet Source.Host.dll` (apphost / muxer re-dispatches correctly).
            FileName = Environment.ProcessPath!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add(ProbeCodecsFlag);
        foreach (var element in elements)
        {
            startInfo.ArgumentList.Add(ElementFlag);
            startInfo.ArgumentList.Add(element);
        }

        // Link the incoming ct with a fresh per-child timeout so cancellation OR watchdog
        // expiry both abort the wait; dispose the CTS deterministically.
        using var timeoutCts = new CancellationTokenSource(ChildTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        using var process = new Process { StartInfo = startInfo };

        // Buffer stdout/stderr asynchronously to avoid the classic full-pipe deadlock
        // (child blocks writing while parent blocks on WaitForExit).
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) { lock (stdout) { stdout.AppendLine(e.Data); } } };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) { lock (stderr) { stderr.AppendLine(e.Data); } } };

        var timedOut = false;
        var started = false;
        try
        {
            process.Start();
            started = true;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            try
            {
                await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);

                // Drain the async read-pump: WaitForExitAsync signals OS exit but doesn't
                // guarantee all OutputDataReceived callbacks fired (dotnet/runtime #42556); the
                // parameterless WaitForExit() is the documented flush barrier. Without it the
                // child's last JSON line can be lost, silently downgrading a healthy encoder to
                // probe_crashed. Process already dead, so this returns fast.
                process.WaitForExit();
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested
                                                     && !cancellationToken.IsCancellationRequested)
            {
                // Watchdog fired (not caller cancellation) — kill the whole tree so a wedged
                // driver-init thread or any grandchild can't outlive us, then mark timeout.
                timedOut = true;
                TryKillTree(process);
            }
        }
        finally
        {
            // On caller-cancel (not timeout) the process may still be running after
            // WaitForExitAsync returns — kill the tree so it doesn't leak. Guard on `started`:
            // HasExited throws for a never-started process, which would mask the original Start()
            // failure (e.g. a Win32Exception for a missing binary).
            if (started && !process.HasExited)
            {
                TryKillTree(process);
            }
        }

        // Snapshot the buffered streams after the process has exited / been killed.
        string capturedStdout;
        string capturedStderr;
        lock (stdout) { capturedStdout = stdout.ToString(); }
        lock (stderr) { capturedStderr = stderr.ToString(); }

        if (timedOut)
        {
            // Every element this child carried is unavailable with probe_timeout. Log the
            // captured stderr for diagnostics (driver init traces land here).
            _logger.Log(LogLevel.Warning, ChildTimeoutEvent,
                exception: null,
                "Codec probe child timed out after {TimeoutSeconds}s for [{Elements}]. Child stderr: {Stderr}",
                ChildTimeout.TotalSeconds, string.Join(", ", elements), Trim(capturedStderr));
            foreach (var element in elements)
            {
                sink[element] = MakeFailure(element, "probe_timeout");
            }
            return;
        }

        // Parse each stdout line; un-deserializable lines are skipped (GStreamer may emit stray
        // output despite the child routing its managed logger to stderr — noise must not corrupt a result).
        var parsed = new Dictionary<string, ProbeResult>(StringComparer.Ordinal);
        foreach (var rawLine in capturedStdout.Split('\n'))
        {
            // Trim() (not TrimEnd('\r')): AppendLine wrote \r\n, so splitting on '\n' leaves a
            // trailing '\r' to strip, plus any incidental whitespace before deserialize.
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }
            ProbeResult? result = null;
            try
            {
                result = JsonSerializer.Deserialize(line, CodecProbeJsonContext.Default.ProbeResult);
            }
            catch (JsonException)
            {
                // Not a ProbeResult line — almost certainly diagnostic noise. Skip it.
                continue;
            }
            if (result is not null)
            {
                parsed[result.Element] = result;
            }
        }

        // A non-zero / abnormal exit OR a responsible element that produced no parseable line
        // ⇒ probe_crashed for that element. exitCode is read here (process has exited).
        var exitCode = SafeExitCode(process);
        var crashed = exitCode != 0;
        if (crashed)
        {
            _logger.Log(LogLevel.Warning, ChildCrashEvent,
                exception: null,
                "Codec probe child exited {ExitCode} for [{Elements}]. Child stderr: {Stderr}",
                exitCode, string.Join(", ", elements), Trim(capturedStderr));
        }

        foreach (var element in elements)
        {
            if (parsed.TryGetValue(element, out var result))
            {
                // Clean line is authoritative for its own element, even if the overall exit code
                // was non-zero (a later element in the batch crashed but this one succeeded).
                sink[element] = result;
            }
            else
            {
                // No line ⇒ child died before emitting it (or it was noise). probe_crashed.
                sink[element] = MakeFailure(element, "probe_crashed");
            }
        }
    }

    /// <summary>Build a uniform unavailable result, recovering the element's category from the inventory.</summary>
    private static ProbeResult MakeFailure(string element, string reason)
    {
        foreach (var (name, cat) in CodecProbeInventory.Elements)
        {
            if (string.Equals(name, element, StringComparison.Ordinal))
            {
                return new ProbeResult(element, cat, Available: false, UnavailableReason: reason, Profile: null);
            }
        }

        // Unreachable: every caller passes an element from CodecProbeInventory.Elements. Fail
        // fast on a caller bug — a wrong ProbeCategory would mis-route in CodecMapBuilder
        // (CLAUDE.md §Fail fast).
        throw new InvalidOperationException(
            $"MakeFailure called for '{element}', which is not in CodecProbeInventory.Elements — caller bug.");
    }

    /// <summary>Kill the child and any descendants; swallow races where it already exited.</summary>
    private static void TryKillTree(Process process)
    {
        try
        {
            // entireProcessTree: a wedged encoder may have spawned driver helpers whose survival
            // would leak handles / the GPU context.
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Process already exited between the HasExited check and Kill — benign race.
        }
    }

    /// <summary>Read the exit code, treating an un-readable code (already-disposed race) as a crash signal.</summary>
    private static int SafeExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            // ExitCode throws if the process hasn't exited; treat the unknown case as crash —
            // fail-safe toward Available=false.
            return -1;
        }
    }

    /// <summary>Cap captured stderr in log lines so a chatty child can't flood the log.</summary>
    private static string Trim(string s)
    {
        // 2000 chars captures a native crash banner / GStreamer error without bloating the log.
        const int max = 2000;
        s = s.Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }
}
