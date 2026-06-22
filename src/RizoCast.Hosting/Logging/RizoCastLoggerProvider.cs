using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.Extensions.Logging;
using RizoCast.Contracts.Media;

namespace RizoCast.Hosting.Logging;

/// <summary>
/// Owns the per-process general log file <c>data/logs/logs-YYYY-MM-DD-HH-MM-SS.log</c> (JSON Lines)
/// and the terminal sink. Creates <c>data/logs/</c> and <c>data/logs/rtsp/</c> on construction (the
/// <c>rtsp/</c> subdir holds Source-side per-session logs; harmless to pre-create on the Receiver).
/// Subsecond-restart collisions resolve by appending <c>-2</c>, <c>-3</c>, … (logging.md §File naming).
/// The <paramref name="terminalCategoryPrefixes"/> whitelist is host-supplied, not picked here, so
/// the provider stays domain-agnostic. No rotation — operators clean up manually.
///
/// <para>
/// <b>Durability.</b> Three mechanisms make log lines survive a hard kill (native gstreamer-sharp
/// crash, OOM, power loss) and stay visible to tailing tools while the host runs:
/// <list type="number">
///   <item><description><see cref="FileOptions.WriteThrough"/> (<c>FILE_FLAG_WRITE_THROUGH</c>):
///   each write commits to the disk subsystem before returning, including the size update.</description></item>
///   <item><description>Per-write <c>FileStream.Flush(flushToDisk: true)</c> in <see cref="Write"/>:
///   guarantees every emitted line is committed before the next instruction — without it, a native
///   crash left the file truncated with recent lines stranded in the controller's cache. ~1 ms/line
///   on SSD, well below budget (steady &lt;2 lines/s, burst &lt;100 lines/s on hardware detection).</description></item>
///   <item><description>A periodic timer (<see cref="DiskFlushInterval"/>): backstop for the edge
///   case where the per-write flush is skipped (e.g. exception before <see cref="Write"/> reaches
///   the lock).</description></item>
/// </list>
/// All three are required: some Windows storage stacks ignore <c>WRITE_THROUGH</c> without an
/// explicit <c>FlushFileBuffers</c>, and per-write flush is the only lever that survives a kill on
/// the next instruction after the log call.
/// </para>
/// </summary>
public sealed class RizoCastLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    /// <summary>
    /// How often the background timer issues <c>FlushFileBuffers</c>. 30 s — a final safety net,
    /// since per-write flush in <see cref="Write"/> already commits every line synchronously; this
    /// only matters when the per-write path is skipped (exception before reaching the lock).
    /// </summary>
    private static readonly TimeSpan DiskFlushInterval = TimeSpan.FromSeconds(30);

    private readonly StreamWriter _generalFile;
    private readonly object _generalFileLock = new();
    private readonly TerminalSink _terminal;
    private readonly ConcurrentDictionary<string, RizoCastLogger> _loggers = new();
    private readonly Timer _flushTimer;
    private readonly IReadOnlyList<string> _terminalCategoryPrefixes;
    /// <summary>EventIds whose Warning/Information records are written to the file but NOT mirrored
    /// to the terminal (Error/Critical still always surface). Lets a host mark a high-frequency
    /// diagnostic as file-only without dropping it from the JSON-Lines log. Empty unless the host
    /// passes a set.</summary>
    private readonly IReadOnlySet<int> _terminalSuppressedEventIds;
    private static readonly IReadOnlySet<int> EmptyEventIds = new HashSet<int>();
    private IExternalScopeProvider? _scopeProvider;
    private int _disposed; // 0 = alive, 1 = disposed (Interlocked-protected so the timer callback can bail)

    /// <summary>
    /// Construct the provider and open the general log file.
    /// </summary>
    /// <param name="dataDir">Resolved absolute path to the host's <c>--data-dir</c> root. Must exist or be creatable by the calling process.</param>
    /// <param name="terminalCategoryPrefixes">Category-name prefixes whose Warning/Information records mirror to the terminal in addition to the unconditional Error/Critical mirroring. Pass an empty list to send only Error/Critical to the terminal. Linear-scanned per record so order is irrelevant; duplicates are harmless.</param>
    /// <exception cref="ArgumentException"><paramref name="dataDir"/> is null or empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="terminalCategoryPrefixes"/> is null.</exception>
    public RizoCastLoggerProvider(string dataDir, IReadOnlyList<string> terminalCategoryPrefixes, IReadOnlySet<int>? terminalSuppressedEventIds = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataDir);
        ArgumentNullException.ThrowIfNull(terminalCategoryPrefixes);
        _terminalSuppressedEventIds = terminalSuppressedEventIds ?? EmptyEventIds;

        var logsDir = Path.Combine(dataDir, "logs");
        var rtspDir = Path.Combine(logsDir, "rtsp");
        Directory.CreateDirectory(logsDir);
        Directory.CreateDirectory(rtspDir);

        var path = ResolveUniqueGeneralPath(logsDir, DateTimeOffset.UtcNow);
        // WriteThrough is the primary durability lever: NTFS does NOT update the directory entry
        // (file size) until FlushFileBuffers fires or the handle closes, so without it a tailing
        // operator sees 0 bytes and a hard kill strands recent lines in cache. WriteThrough sets
        // FILE_FLAG_WRITE_THROUGH so every write commits to disk (size included) before returning —
        // one syscall per line, acceptable at our volume (~100 lines/s burst on detection).
        _generalFile = new StreamWriter(new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 4096,
            FileOptions.WriteThrough))
        {
            AutoFlush = true,
        };
        _terminal = new TerminalSink(Console.Out);
        _terminalCategoryPrefixes = terminalCategoryPrefixes;

        GeneralLogPath = path;

        // Belt-and-suspenders periodic FlushFileBuffers — see §Durability on the class
        // doc-comment for why both this and WriteThrough are necessary. The first tick
        // fires at DiskFlushInterval (not 0) so we don't double-flush during startup.
        _flushTimer = new Timer(FlushToDiskCallback, state: null, DiskFlushInterval, DiskFlushInterval);
    }

    /// <summary>Resolved absolute path of the active general log file (used for startup banner).</summary>
    public string GeneralLogPath { get; }

    /// <summary>Snapshot of the whitelist passed to the constructor. Consumed by <see cref="RizoCastLogger.Log"/> on every Warning/Information record.</summary>
    internal IReadOnlyList<string> TerminalCategoryPrefixes => _terminalCategoryPrefixes;

    /// <summary>EventIds the host marked file-only; checked by <see cref="RizoCastLogger.Log"/> to skip terminal mirroring for matching Warning/Information records.</summary>
    internal IReadOnlySet<int> TerminalSuppressedEventIds => _terminalSuppressedEventIds;

    public ILogger CreateLogger(string categoryName) =>
        _loggers.GetOrAdd(categoryName, name => new RizoCastLogger(name, this));

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) =>
        _scopeProvider = scopeProvider;

    public void Dispose()
    {
        // CompareExchange so a concurrent Dispose call (e.g. host shutting down twice)
        // does not race with the timer callback. After this returns, the timer is gone
        // and any in-flight callback has already observed _disposed==1 via FlushToDiskCallback.
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
        {
            return;
        }

        // Dispose the timer first so no new callback can sneak in after we've closed
        // the file. The synchronous overload waits for any in-flight callback to finish.
        _flushTimer.Dispose();

        lock (_generalFileLock)
        {
            _generalFile.Flush();
            // Explicit Flush(true) on the FileStream before disposing — guarantees the
            // final batch of writes hits the disk subsystem even if WriteThrough was
            // somehow no-op on this storage (network drive, removable media, …).
            if (_generalFile.BaseStream is FileStream fs)
            {
                fs.Flush(flushToDisk: true);
            }
            _generalFile.Dispose();
        }
    }

    internal void Write(LogRecord record, bool toTerminal)
    {
        var line = LogRecordWriter.Serialize(record);

        lock (_generalFileLock)
        {
            _generalFile.WriteLine(line);
            // Per-write durability — every line committed before this returns. Both flushes are
            // needed: StreamWriter.Flush() alone doesn't reach FlushFileBuffers, and WRITE_THROUGH is
            // only a hint on some Windows storage stacks. A native gstreamer-sharp crash otherwise
            // left the file truncated at the line before the crash. ~1 ms/line on NVMe, below budget.
            // Swallow ObjectDisposedException for the Dispose-vs-final-Write race (line already
            // written; the missing flush is benign at shutdown).
            try
            {
                _generalFile.Flush();
                if (_generalFile.BaseStream is FileStream fs)
                {
                    fs.Flush(flushToDisk: true);
                }
            }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
        }

        if (toTerminal)
        {
            _terminal.Write(record);
        }
    }

    /// <summary>
    /// Timer callback that issues an explicit <c>FlushFileBuffers</c> on the log file.
    /// Required because some Windows storage stacks honour <see cref="FileOptions.WriteThrough"/>
    /// only as a buffer-cache hint and still hold the most recent writes in the disk
    /// controller's volatile cache until an explicit flush arrives.
    /// </summary>
    /// <remarks>
    /// Swallows <see cref="ObjectDisposedException"/> because the timer can fire after
    /// Dispose has begun closing the stream — the race is benign (we already flushed in
    /// Dispose) but the unhandled exception would bubble through the ThreadPool finaliser
    /// and crash the host. <see cref="IOException"/> is swallowed for the same reason
    /// (file handle invalidated mid-flush during process teardown).
    /// </remarks>
    private void FlushToDiskCallback(object? state)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        try
        {
            lock (_generalFileLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }
                _generalFile.Flush();
                if (_generalFile.BaseStream is FileStream fs)
                {
                    fs.Flush(flushToDisk: true);
                }
            }
        }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
    }

    internal IExternalScopeProvider? ScopeProvider => _scopeProvider;

    private static string ResolveUniqueGeneralPath(string logsDir, DateTimeOffset now)
    {
        var basePath = Path.Combine(logsDir, $"logs-{now.UtcDateTime:yyyy-MM-dd-HH-mm-ss}.log");
        if (!File.Exists(basePath))
        {
            return basePath;
        }

        for (var n = 2; n <= 99; n++)
        {
            var candidate = Path.Combine(logsDir, $"logs-{now.UtcDateTime:yyyy-MM-dd-HH-mm-ss}-{n}.log");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        // Astronomically unlikely (≥100 restarts in the same second); fall back to a Guid suffix.
        return Path.Combine(logsDir, $"logs-{now.UtcDateTime:yyyy-MM-dd-HH-mm-ss}-{Guid.NewGuid():N}.log");
    }
}
