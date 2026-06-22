using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using Microsoft.Extensions.Logging;
using Task = System.Threading.Tasks.Task;

namespace RizoCast.MediaCore.Receiver.Dash;

/// <summary>
/// Per-session managed LL-DASH MPD generator (ADR-0025: cmafmux + managed MpdWriter).
/// Emits a <c>$Number$ + duration</c> SegmentTemplate with no <c>&lt;SegmentTimeline&gt;</c>.
///
/// <para>
/// <b>Why no SegmentTimeline.</b> $Number$+duration lets clients compute segment URLs from
/// wall-clock arithmetic without re-fetching the MPD. SegmentTimeline is for VOD or
/// non-uniform durations; cmafmux produces uniform fragments.
/// </para>
///
/// <para>
/// <b>Write cadence.</b> Three triggers: (1) all Representations' init segments on disk
/// (<see cref="NotifyInitWritten"/>), (2) fragment-1 start wall-clock latched
/// (<see cref="RecordFirstFragmentStart"/>, AST-correct), (3) stop
/// (<see cref="WriteFinalAsync"/>, <c>type="static"</c>). The static variant adds
/// <c>@mediaPresentationDuration</c> and drops live-only
/// <c>minimumUpdatePeriod</c>/<c>timeShiftBufferDepth</c>/ATO hints so a finished recording
/// replays as valid VOD (without the duration dash.js rejects it with error 31).
/// Fragment writes (<see cref="NotifyFragmentWritten"/>) only touch the internal Timeline
/// used by <see cref="GetOldestRetainedSegment"/>; they do NOT rewrite the MPD — the body
/// is stable after step (2) (startNumber permanently 1; ATO/AST/duration/timescale fixed;
/// no SegmentTimeline). Only <c>publishTime</c> would change, which dash.js ignores for
/// playback; eliminating per-fragment rewrites saved ~1 File.Replace/sec/session.
/// </para>
///
/// <para>
/// <b>Atomicity.</b> Each rewrite goes through <see cref="File.Replace(string, string, string?)"/>
/// after the temp file closes, so <c>manifest.mpd</c> serves never observe a partial XML
/// document (same contract as <c>SourceConfigStore</c>/<c>ReceiverConfigStore</c>).
/// </para>
///
/// <para>
/// <b>Thread-safety.</b> Called from each Representation's appsink streaming thread.
/// <see cref="_gate"/> guards the state map; <see cref="_writeFileGate"/> serializes the
/// XML+File.Replace half so concurrent notifies don't race their on-disk writes.
/// </para>
/// </summary>
internal sealed class MpdWriter
{
    private static readonly EventId MpdWrittenEvent = new(7501, "Mpd-written");
    private static readonly EventId MpdWriteFailedEvent = new(7502, "Mpd-write-failed");
    // Diagnostic-only: detect inter-rep segment-count drift (audio falling behind video)
    // over a long session. Drift fired at Warning when |max-min| ≥ 3 segments, Error ≥ 10.
    // Rates = periodic per-rep heartbeat with avg segs/sec. Warn threshold is 3 not 2 per
    // ADR-0032: driftSegs=2 is the healthy steady-state baseline (intrinsic cmafmux
    // fragment-close + keyframe-alignment phase offset); regression signal is sustained ≥ 3.
    private static readonly EventId DashRepDriftEvent = new(7510, "Dash-rep-drift");
    private static readonly EventId DashRepRatesEvent = new(7511, "Dash-rep-rates");

    /// <summary>Inter-rep segment-count drift at/above this triggers <see cref="DashRepDriftEvent"/> at Warning. See ADR-0032.</summary>
    private const long DriftWarnThresholdSegments = 3;
    /// <summary>Inter-rep segment-count drift at/above this triggers <see cref="DashRepDriftEvent"/> at Error.</summary>
    private const long DriftErrorThresholdSegments = 10;
    /// <summary>Minimum interval between <see cref="DashRepRatesEvent"/> emissions (per MpdWriter instance, not per rep).</summary>
    private const int RateHeartbeatIntervalMs = 60_000;

    private readonly ILogger<MpdWriter> _logger;
    private readonly string _mpdPath;
    private readonly string _mpdTempPath;
    private readonly int _segmentDurationMs;
    private readonly int _chunkDurationMs;
    private readonly int _timeShiftBufferDepthSeconds;
    private readonly DateTimeOffset _buildTimeUtc;
    private readonly object _gate = new();
    private readonly object _writeFileGate = new();
    private readonly Dictionary<string, DashRepresentationState> _states = new(StringComparer.Ordinal);
    private bool _suppressInitialEmit = true;

    /// <summary>
    /// AST (availabilityStartTime) reported in the MPD. dash.js derives "what segment is
    /// available now" via <c>startNumber + floor((wallclock - AST) / segmentDuration)</c>,
    /// so AST MUST coincide with when fragment <c>startNumber</c> actually begins being
    /// written — otherwise the player races ahead of the muxer (asks for segment 50 when
    /// only 30 exists) or lags behind (asks for pruned segments).
    /// <para>
    /// <c>null</c> at Build (unknown until first OpenNextFragment);
    /// <see cref="RecordFirstFragmentStart"/> captures the real fragment-1 wall-clock on
    /// first call (subsequent calls no-op). Until then MPD emission is suppressed.
    /// </para>
    /// </summary>
    private DateTimeOffset? _firstFragmentStartUtc;

    /// <summary>
    /// Stopwatch timestamp of the most recent <see cref="DashRepRatesEvent"/> emit. Zero
    /// before the first rate heartbeat. Guarded by <see cref="_gate"/>. Diagnostic-only.
    /// </summary>
    private long _lastRateHeartbeatTimestamp;

    /// <summary>
    /// High-water-mark of inter-rep segment drift since the last time drift fell back to
    /// 0/1. The drift event only fires when the current drift exceeds this watermark, so
    /// a steady-state lag of N segments produces ONE warning at N (not one per finalize).
    /// Catch-up (drift ≤ 1) resets the watermark to 0 so the next divergence triggers a
    /// fresh warning. Guarded by <see cref="_gate"/>.
    /// </summary>
    private long _lastReportedDrift;

    public MpdWriter(
        ILogger<MpdWriter> logger,
        string mpdPath,
        int segmentDurationMs,
        int chunkDurationMs,
        int timeShiftBufferDepthSeconds,
        DateTimeOffset buildTimeUtc)
    {
        _logger = logger;
        _mpdPath = mpdPath;
        _mpdTempPath = mpdPath + ".tmp";
        _segmentDurationMs = segmentDurationMs;
        _chunkDurationMs = chunkDurationMs;
        _timeShiftBufferDepthSeconds = timeShiftBufferDepthSeconds;
        _buildTimeUtc = buildTimeUtc;
    }

    /// <summary>
    /// Latch the wall-clock at which fragment 1 STARTED being written. Called from
    /// <see cref="DashBranch"/>.OnNewSample when the first styp arrives. First call
    /// wins; subsequent calls are no-ops (a session has exactly one fragment-1 start).
    /// Triggers an MPD rewrite if all init segments are already on disk.
    /// </summary>
    public void RecordFirstFragmentStart(DateTimeOffset utc)
    {
        bool wasNull;
        lock (_gate)
        {
            wasNull = _firstFragmentStartUtc is null;
            if (wasNull)
            {
                _firstFragmentStartUtc = utc;
            }
        }
        if (wasNull)
        {
            // Emit a fresh MPD with the corrected AST. Gated by _suppressInitialEmit until
            // init segments are written.
            TryWriteUnderLock();
        }
    }

    /// <summary>Register a Representation that participates in this MPD. Idempotent on <see cref="DashRepresentationDescriptor.Id"/>.</summary>
    public void RegisterRepresentation(DashRepresentationDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        lock (_gate)
        {
            _states[descriptor.Id] = new DashRepresentationState { Descriptor = descriptor };
        }
    }

    /// <summary>
    /// Swap in a precise RFC 6381 codec string for <paramref name="repId"/>, derived by
    /// <see cref="InitSegmentCodecParser"/> from the on-the-wire init segment. MUST be
    /// called BEFORE <see cref="NotifyInitWritten"/> for the same rep so the first MPD
    /// emission already carries the correct string — otherwise dash.js / Chrome MSE
    /// initialises the SourceBuffer with the wrong codec and the bitstream is rejected.
    /// No-op when the rep is not registered (logged at Warning) or when the new string
    /// equals the existing one.
    /// </summary>
    public void RefineRepresentationCodecs(string repId, string newCodecs)
    {
        ArgumentNullException.ThrowIfNull(repId);
        ArgumentNullException.ThrowIfNull(newCodecs);
        lock (_gate)
        {
            if (!_states.TryGetValue(repId, out var state))
            {
                _logger.LogWarning("MpdWriter.RefineRepresentationCodecs received id={Id} not in state table; ignoring.", repId);
                return;
            }
            if (string.Equals(state.Descriptor.Codecs, newCodecs, StringComparison.Ordinal))
            {
                return;
            }
            // Records are value-equal but reference-typed; `with` clones the descriptor so
            // we don't mutate an object another thread might be reading mid-emit.
            state.Descriptor = state.Descriptor with { Codecs = newCodecs };
        }
    }

    /// <summary>
    /// Swap in resolved RTSP-derived facts for <paramref name="repId"/>: width/height
    /// for video reps, sample-rate/channel-count for audio reps. <paramref name="bandwidth"/>
    /// is currently always passed as <see langword="null"/> (no source of truth on the
    /// pure-RTSP ingest path) and the resulting MPD omits the <c>@bandwidth</c> attribute.
    ///
    /// <para>
    /// MUST be called BEFORE <see cref="NotifyInitWritten"/> for the video rep so the
    /// first MPD emission already carries real dimensions. Pad-attach ordering
    /// (no-more-pads precedes the first video buffer) guarantees this is achievable; see
    /// <c>BranchManager.NotifyAllPadsAttachedAsync</c>.
    /// </para>
    ///
    /// <para>
    /// Fields not relevant to the rep's contentType are ignored (e.g. width/height for an
    /// audio rep). Passing <see langword="null"/> for any field leaves that field
    /// unchanged on the descriptor — useful for partial refinements when only some facts
    /// are known.
    /// </para>
    /// </summary>
    public void RefineRepresentationFacts(string repId, int? width, int? height, int? sampleRate, int? channelCount, int? bandwidth, int? audioOrderKey = null)
    {
        ArgumentNullException.ThrowIfNull(repId);
        lock (_gate)
        {
            if (!_states.TryGetValue(repId, out var state))
            {
                _logger.LogWarning("MpdWriter.RefineRepresentationFacts received id={Id} not in state table; ignoring.", repId);
                return;
            }
            var d = state.Descriptor;
            // `with` builds a copy with overrides — null arguments preserve the existing
            // field so partial refinement is a no-op for absent facts.
            state.Descriptor = d with
            {
                Width = width ?? d.Width,
                Height = height ?? d.Height,
                SampleRate = sampleRate ?? d.SampleRate,
                ChannelCount = channelCount ?? d.ChannelCount,
                Bandwidth = bandwidth ?? d.Bandwidth,
                // audioOrderKey (RTP pt) drives the deterministic audio AdaptationSet order at
                // write time — see DashRepresentationDescriptor.AudioOrderKey + the write loop.
                AudioOrderKey = audioOrderKey ?? d.AudioOrderKey,
            };
        }
    }

    /// <summary>Mark the init segment as written. MPD is not emitted until every registered Representation has its init segment on disk.</summary>
    public void NotifyInitWritten(string repId)
    {
        ArgumentNullException.ThrowIfNull(repId);
        bool allInitsReady;
        lock (_gate)
        {
            if (!_states.TryGetValue(repId, out var state))
            {
                _logger.LogWarning("MpdWriter.NotifyInitWritten received id={Id} not in state table; ignoring.", repId);
                return;
            }
            state.InitSegmentWritten = true;
            allInitsReady = true;
            foreach (var s in _states.Values)
            {
                if (!s.InitSegmentWritten) { allInitsReady = false; break; }
            }
        }
        if (allInitsReady)
        {
            lock (_gate) _suppressInitialEmit = false;
            TryWriteUnderLock();
        }
    }

    /// <summary>
    /// Record a closed fragment for <paramref name="repId"/>. Maintains the rolling
    /// startNumber so dash.js's wall-clock-based segment-number computation aligns with
    /// what's actually on disk after retention pruning.
    /// </summary>
    public void NotifyFragmentWritten(string repId, long segmentNumber, long durationMs)
    {
        ArgumentNullException.ThrowIfNull(repId);
        // Buffered diagnostic emissions (out of the lock to keep _gate hot path small).
        DiagDriftEmission? driftEmit = null;
        List<DiagRateRow>? ratesEmit = null;
        lock (_gate)
        {
            if (!_states.TryGetValue(repId, out var state))
            {
                _logger.LogWarning("MpdWriter.NotifyFragmentWritten received id={Id} not in state table; ignoring.", repId);
                return;
            }

            // Rolling window for startNumber + retention pruning. No per-segment <S> entries
            // in the MPD (no SegmentTimeline); the window only tracks which segments are
            // still available so startNumber advances as old ones are pruned.
            long presentationStartMs;
            if (state.Timeline.Count > 0)
            {
                var last = state.Timeline[^1];
                presentationStartMs = last.PresentationStartMs + last.DurationMs;
            }
            else
            {
                presentationStartMs = 0;
            }

            state.Timeline.Add(new DashSegmentTimelineEntry(segmentNumber, presentationStartMs, durationMs));
            state.NextSegmentNumber = segmentNumber + 1;
            if (state.FirstFragmentTimestamp == 0)
            {
                state.FirstFragmentTimestamp = Stopwatch.GetTimestamp();
            }

            // Retention: prune internal Timeline so GetOldestRetainedSegment advances and
            // DashBranch can delete the matching .m4s files. Not emitted to the MPD; tracks
            // only what's still on disk for prune decisions.
            var liveEdgeMs = presentationStartMs + durationMs;
            // Total-duration accumulator. presentationStartMs is monotonic (Timeline[^1] —
            // the just-added newest entry — always survives front-pruning) so the live edge
            // only grows. WriteFinalAsync reads this for @mediaPresentationDuration; capturing
            // here (not from Timeline) keeps it correct after retention trims old entries.
            state.MaxPresentationEndMs = liveEdgeMs;
            var horizonMs = (long)_timeShiftBufferDepthSeconds * 1000L;
            while (state.Timeline.Count > 0 && (liveEdgeMs - state.Timeline[0].PresentationStartMs) > horizonMs)
            {
                state.Timeline.RemoveAt(0);
            }

            // Drift detection — only when ≥2 reps have produced at least one fragment.
            // FirstFragmentTimestamp gate skips reps that haven't started; using
            // NextSegmentNumber-1 (= last finalized seg) on the started ones.
            string? maxRep = null, minRep = null;
            long maxSeg = long.MinValue, minSeg = long.MaxValue;
            int startedReps = 0;
            foreach (var (id, s) in _states)
            {
                if (s.FirstFragmentTimestamp == 0) continue;
                startedReps++;
                var latest = s.NextSegmentNumber - 1;
                if (latest > maxSeg) { maxSeg = latest; maxRep = id; }
                if (latest < minSeg) { minSeg = latest; minRep = id; }
            }
            if (startedReps >= 2 && maxRep is not null && minRep is not null)
            {
                var drift = maxSeg - minSeg;
                // Emit only when drift exceeds the watermark — steady-state lag at N warns
                // once per increment, not per finalize. Catch-up resets the watermark so the
                // next divergence re-warns. Threshold is the floor (< DriftWarnThresholdSegments
                // never reports).
                if (drift <= 1)
                {
                    _lastReportedDrift = 0;
                }
                else if (drift >= DriftWarnThresholdSegments && drift > _lastReportedDrift)
                {
                    _lastReportedDrift = drift;
                    driftEmit = new DiagDriftEmission(
                        Level: drift >= DriftErrorThresholdSegments ? LogLevel.Error : LogLevel.Warning,
                        MaxRep: maxRep, MaxSeg: maxSeg,
                        MinRep: minRep, MinSeg: minSeg,
                        Drift: drift);
                }
            }

            // Rate heartbeat — once per RateHeartbeatIntervalMs across the writer (not per
            // rep). Snapshot every started rep's avg segs/sec, emit one line per rep outside
            // the lock.
            var nowTs = Stopwatch.GetTimestamp();
            if (_lastRateHeartbeatTimestamp == 0 ||
                Stopwatch.GetElapsedTime(_lastRateHeartbeatTimestamp, nowTs).TotalMilliseconds >= RateHeartbeatIntervalMs)
            {
                _lastRateHeartbeatTimestamp = nowTs;
                ratesEmit = new List<DiagRateRow>(_states.Count);
                foreach (var (id, s) in _states)
                {
                    if (s.FirstFragmentTimestamp == 0) continue;
                    var elapsedSec = Stopwatch.GetElapsedTime(s.FirstFragmentTimestamp, nowTs).TotalSeconds;
                    if (elapsedSec <= 0) continue;
                    var segs = s.NextSegmentNumber - 1;
                    ratesEmit.Add(new DiagRateRow(id, segs, elapsedSec, segs / elapsedSec));
                }
            }
        }

        // Diagnostic emit outside the lock — formatters allocate; keep _gate hot path small.
        if (driftEmit is { } d)
        {
            _logger.Log(d.Level, DashRepDriftEvent,
                exception: null,
                state: (d.MaxRep, d.MaxSeg, d.MinRep, d.MinSeg, d.Drift),
                formatter: (s, _) => $"dash-rep-drift · maxRep={s.Item1} maxSeg={s.Item2} minRep={s.Item3} minSeg={s.Item4} driftSegs={s.Item5}");
        }
        if (ratesEmit is { } rows)
        {
            foreach (var r in rows)
            {
                _logger.Log(LogLevel.Information, DashRepRatesEvent,
                    exception: null,
                    state: (r.Rep, r.Segs, r.ElapsedSec, r.Rate),
                    formatter: (s, _) => $"dash-rep-rates · rep={s.Item1} segs={s.Item2} sinceStartSec={s.Item3:F0} avgSegsPerSec={s.Item4:F3}");
            }
        }

        // Intentionally NOT calling TryWriteUnderLock() here. After the init-ready emit and
        // the AST-latch emit (RecordFirstFragmentStart), the MPD body is stable for the live
        // session ($Number$+duration, no SegmentTimeline, startNumber permanently 1, ATO/AST
        // fixed). Only publishTime would change, which dash.js ignores for playback. Skipping
        // the per-fragment rewrite saves ~1 File.Replace/sec/session. WriteFinalAsync on stop
        // rewrites once more with fresh publishTime + type=static.
    }

    /// <summary>
    /// Returns the oldest still-retained segment number for <paramref name="repId"/>.
    /// <see cref="DashBranch"/> uses this to delete the corresponding <c>.m4s</c> files.
    /// </summary>
    public long GetOldestRetainedSegment(string repId)
    {
        lock (_gate)
        {
            if (!_states.TryGetValue(repId, out var state) || state.Timeline.Count == 0)
            {
                return long.MaxValue;
            }
            return state.Timeline[0].SegmentNumber;
        }
    }

    /// <summary>Final MPD emission on stop — type=<c>static</c> with the timeline frozen. Best-effort.</summary>
    public Task WriteFinalAsync()
    {
        lock (_writeFileGate)
        {
            try
            {
                WriteMpd(typeIsDynamic: false);
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Warning, MpdWriteFailedEvent,
                    exception: ex,
                    state: _mpdPath,
                    formatter: (p, _) => $"mpd-write-failed (final) · path={p}");
            }
        }
        return Task.CompletedTask;
    }

    private void TryWriteUnderLock()
    {
        bool suppress;
        lock (_gate) suppress = _suppressInitialEmit;
        if (suppress) return;

        lock (_writeFileGate)
        {
            try
            {
                WriteMpd(typeIsDynamic: true);
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Warning, MpdWriteFailedEvent,
                    exception: ex,
                    state: _mpdPath,
                    formatter: (p, _) => $"mpd-write-failed · path={p}");
            }
        }
    }

    private void WriteMpd(bool typeIsDynamic)
    {
        Dictionary<string, DashRepresentationState> snapshot;
        lock (_gate)
        {
            snapshot = new Dictionary<string, DashRepresentationState>(_states.Count, StringComparer.Ordinal);
            foreach (var (id, state) in _states)
            {
                var copy = new DashRepresentationState { Descriptor = state.Descriptor };
                copy.InitSegmentWritten = state.InitSegmentWritten;
                copy.NextSegmentNumber = state.NextSegmentNumber;
                copy.MaxPresentationEndMs = state.MaxPresentationEndMs;
                copy.Timeline.AddRange(state.Timeline);
                snapshot[id] = copy;
            }
        }

        var settings = new XmlWriterSettings
        {
            Indent = true,
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            OmitXmlDeclaration = false,
        };

        using (var stream = new FileStream(_mpdTempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = XmlWriter.Create(stream, settings))
        {
            writer.WriteStartDocument(standalone: true);
            writer.WriteStartElement("MPD", "urn:mpeg:dash:schema:mpd:2011");

            // Profile isoff-live (classic live DASH). The DASH-IF low-latency-live profile was
            // removed: combined with availabilityTimeComplete=false + ATO it put dash.js into
            // LL mode (shallow edge-pinned buffer). We don't deliver chunk-by-chunk in practice,
            // so classic live (whole-segment availability + normal buffer) plays robustly.
            writer.WriteAttributeString("profiles", "urn:mpeg:dash:profile:isoff-live:2011");

            writer.WriteAttributeString("type", typeIsDynamic ? "dynamic" : "static");
            // AST = first-fragment-start wall clock when latched (RecordFirstFragmentStart);
            // build-time fallback in the brief window between init-write and first-fragment-open.
            // Fallback rarely visible: _suppressInitialEmit holds writes until init is on disk,
            // and styp arrives ~50 ms after init under normal load.
            DateTimeOffset astUtc;
            lock (_gate) astUtc = _firstFragmentStartUtc ?? _buildTimeUtc;
            writer.WriteAttributeString("availabilityStartTime",
                astUtc.UtcDateTime.ToString("o", CultureInfo.InvariantCulture));
            writer.WriteAttributeString("publishTime",
                DateTimeOffset.UtcNow.UtcDateTime.ToString("o", CultureInfo.InvariantCulture));

            if (typeIsDynamic)
            {
                // minimumUpdatePeriod is REQUIRED for type=dynamic. Set to timeShiftBufferDepth
                // (default 24 h) because the MPD body is stable for the whole live session
                // (startNumber permanently 1, ATO/AST fixed after latch); only publishTime would
                // change, which dash.js ignores. A short value just generates redundant
                // GET /manifest.mpd traffic; PT86400S refetches at most once per session.
                writer.WriteAttributeString("minimumUpdatePeriod", FormatDurationSeconds(_timeShiftBufferDepthSeconds));
                writer.WriteAttributeString("timeShiftBufferDepth", FormatDurationSeconds(_timeShiftBufferDepthSeconds));
            }
            else
            {
                // STATIC FINALIZE (stop). With $Number$+duration and no SegmentTimeline there's
                // no per-segment list, so the total presentation duration is the ONLY way
                // dash.js can bound the timeline. Without it dash.js throws error 31 and never
                // starts (observed replaying a finished recording). Take the max live edge
                // across reps (audio/video may differ by a fragment). minimumUpdatePeriod /
                // timeShiftBufferDepth are live/DVR-only — omitted for a static VOD MPD.
                long maxPresentationEndMs = 0;
                foreach (var s in snapshot.Values)
                {
                    if (s.MaxPresentationEndMs > maxPresentationEndMs) maxPresentationEndMs = s.MaxPresentationEndMs;
                }
                writer.WriteAttributeString("mediaPresentationDuration", FormatDurationMs(maxPresentationEndMs));
            }
            // minBufferTime = one segment (classic live). The LL build pinned this to chunk
            // duration (0.2 s) for edge-pinning; classic live wants a normal robust buffer, so
            // we advertise a full segment. The client buffers well beyond this floor; it just
            // must not be the tiny chunk value that forced edge-pinned behaviour.
            writer.WriteAttributeString("minBufferTime", FormatDuration(_segmentDurationMs));
            writer.WriteAttributeString("maxSegmentDuration", FormatDuration(_segmentDurationMs));
            // No suggestedPresentationDelay / ServiceDescription ON PURPOSE. Our MPD is
            // classic-live (SegmentTemplate@duration, no ATO — ADR-0062), so dash.js never
            // enters LL mode and IGNORES ServiceDescription/Latency + suggestedPresentationDelay
            // (DASH-IF LL requires ATO to honour them; dash.js #3649 applies ServiceDescription
            // too late; explicit client streaming.delay.liveDelay wins by spec). WebClient pins
            // liveDelay = DashConfig.LiveDelayMs directly (buildDashSettings) + sets the
            // liveCatchup window client-side. Emitting these inert attributes only created a
            // false "server drives latency" impression.

            writer.WriteStartElement("Period");
            writer.WriteAttributeString("id", "0");
            writer.WriteAttributeString("start", "PT0S");

            // Deterministic AdaptationSet order: video first, then audio by AudioOrderKey (RTP
            // payload type) ascending — NOT the nondeterministic rtspsrc pad-arrival order. So
            // WebClient Track 1/2/… numbering matches the Source's payloader order (lower pt =
            // earlier track). Unrefined pt (AudioOrderKey null) sorts last, tie-broken by Id.
            var ordered = snapshot.Values
                .OrderBy(s => s.Descriptor.IsVideo ? 0 : 1)
                .ThenBy(s => s.Descriptor.AudioOrderKey ?? int.MaxValue)
                .ThenBy(s => s.Descriptor.Id, StringComparer.Ordinal);
            foreach (var state in ordered)
            {
                WriteAdaptationSet(writer, state, typeIsDynamic);
            }

            writer.WriteEndElement(); // Period
            writer.WriteEndElement(); // MPD
            writer.WriteEndDocument();
            writer.Flush();
        }

        if (!File.Exists(_mpdPath))
        {
            File.Move(_mpdTempPath, _mpdPath);
        }
        else
        {
            File.Replace(_mpdTempPath, _mpdPath, destinationBackupFileName: null);
        }

        _logger.Log(LogLevel.Debug, MpdWrittenEvent,
            exception: null,
            state: (_mpdPath, snapshot.Count, typeIsDynamic),
            formatter: (s, _) => $"mpd-written · path={s.Item1} reps={s.Item2} type={(s.Item3 ? "dynamic" : "static")}");
    }

    private void WriteAdaptationSet(XmlWriter writer, DashRepresentationState state, bool typeIsDynamic)
    {
        var d = state.Descriptor;
        writer.WriteStartElement("AdaptationSet");
        writer.WriteAttributeString("id", d.AdaptationSetId);
        writer.WriteAttributeString("contentType", d.ContentType);
        writer.WriteAttributeString("mimeType", d.MimeType);
        writer.WriteAttributeString("startWithSAP", "1");
        if (d.IsVideo)
        {
            writer.WriteAttributeString("segmentAlignment", "true");
            writer.WriteAttributeString("bitstreamSwitching", "true");
        }
        else
        {
            writer.WriteAttributeString("lang", "und");
        }

        WriteSegmentTemplate(writer, state, typeIsDynamic);

        writer.WriteStartElement("Representation");
        writer.WriteAttributeString("id", d.Id);
        writer.WriteAttributeString("codecs", d.Codecs);
        // bandwidth OPTIONAL in our output (spec marks it mandatory): no source of truth on
        // pure-RTSP ingest (SDP carries no bitrate; encoder config isn't proxied). dash.js
        // accepts it missing with a single Representation per AdaptationSet — no ABR rests on
        // it. A future multi-Rep config must populate Bandwidth before adding more Reps.
        if (d.Bandwidth is int bandwidth)
        {
            writer.WriteAttributeString("bandwidth", bandwidth.ToString(CultureInfo.InvariantCulture));
        }
        if (d.IsVideo)
        {
            // Width/Height from MediaFactsSnapshot.Video (applied via RefineRepresentationFacts
            // after the first IDR / sequence header). Omitted when null so the MPD doesn't carry
            // placeholder dimensions — dash.js reads real ones from avcC/av1C anyway.
            if (d.Width is int w)
            {
                writer.WriteAttributeString("width", w.ToString(CultureInfo.InvariantCulture));
            }
            if (d.Height is int h)
            {
                writer.WriteAttributeString("height", h.ToString(CultureInfo.InvariantCulture));
            }
            // frameRate omitted: VideoMediaFacts has no FrameRate field (RTSP/SDP doesn't
            // expose it; SPS / AV1 sequence header is the real source). dash.js treats it as
            // informational — omission is safer than hardcoding a possibly-wrong value.
        }
        else
        {
            // audioSamplingRate from AudioMediaFacts.ClockRate. Omitted when null — the AAC
            // decoder reads sample rate from the AudioSpecificConfig in init.mp4's esds box.
            if (d.SampleRate is int sr)
            {
                writer.WriteAttributeString("audioSamplingRate", sr.ToString(CultureInfo.InvariantCulture));
            }
            // AudioChannelConfiguration REQUIRED by DASH-IF for audio Reps. @value is an INDEX
            // into the ISO/IEC 23003-3 §6.4.4.7 Table 68 channelConfigurationIndex table, NOT a
            // literal channel count. For our set {1,2,3,4,5,6,8} the indices are {1,2,3,4,5,6,7}
            // — only 8ch (7.1 = index 7) diverges from a naive count→string mapping. Unknown
            // channel count → value="1" (mono), the safest dash.js default.
            writer.WriteStartElement("AudioChannelConfiguration");
            writer.WriteAttributeString("schemeIdUri", "urn:mpeg:dash:23003:3:audio_channel_configuration:2011");
            writer.WriteAttributeString("value", ChannelCountToTable68Index(d.ChannelCount).ToString(CultureInfo.InvariantCulture));
            writer.WriteEndElement(); // AudioChannelConfiguration
        }
        writer.WriteEndElement(); // Representation

        writer.WriteEndElement(); // AdaptationSet
    }

    private void WriteSegmentTemplate(XmlWriter writer, DashRepresentationState state, bool typeIsDynamic)
    {
        writer.WriteStartElement("SegmentTemplate");

        // Per-rep timescale = the track's media timescale (the one cmafmux writes into the
        // moov mdhd box). Keeps dash.js's wall-clock→segment-number arithmetic in the same
        // units as the tfdt it parses from each moof, avoiding conversion-rounding mismatch.
        //   - Video: 90000 Hz (RTP convention for H.264/AV1; cmafmux default for video)
        //   - Audio: the actual sample rate (e.g. 48000 for Opus/AAC at 48 kHz)
        // duration follows: 2 s at 90000 Hz = 180000; at 48000 = 96000.
        long timescale;
        if (state.Descriptor.IsVideo)
        {
            timescale = 90000;
        }
        else
        {
            timescale = state.Descriptor.SampleRate ?? 48000;
        }
        var durationInTimescale = (long)_segmentDurationMs * timescale / 1000;
        writer.WriteAttributeString("timescale", timescale.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("media", $"{state.Descriptor.Id}/$Number$.m4s");
        writer.WriteAttributeString("initialization", $"{state.Descriptor.Id}/init.mp4");

        // duration = nominal segment length in `timescale` units. With $Number$+duration,
        // dash.js computes availability via wall-clock:
        //   segNum(now) = startNumber + floor((now - AST - PresentationTimeOffset) * timescale / duration)
        // No SegmentTimeline needed — the formula is deterministic.
        writer.WriteAttributeString("duration", durationInTimescale.ToString(CultureInfo.InvariantCulture));

        // CLASSIC LIVE: no availabilityTimeOffset / availabilityTimeComplete. Those were the
        // LL-DASH chunked-prefetch signal (complete=false = segment fetchable before fully
        // written; ATO = how early) that flipped dash.js into edge-pinned LL mode. Removed
        // because we don't deliver chunk-by-chunk: each segment is requested at its nominal
        // end (AST + N*duration), complete on disk and served whole, so dash.js buffers
        // normally.

        // startNumber = the segment at presentation time 0. ALWAYS 1 for the session. If we
        // advanced it with retention pruning, dash.js would double-shift the formula (once via
        // startNumber, once via elapsed time) and request nonexistent segments (404 storm: seg
        // 50 asked when only 31 produced). Keep 1; timeShiftBufferDepth already tells the
        // client which old segments are pruned.
        writer.WriteAttributeString("startNumber", "1");

        writer.WriteEndElement(); // SegmentTemplate
    }

    private static string FormatDuration(int ms)
        => "PT" + (ms / 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "S";

    /// <summary>
    /// <see cref="FormatDuration(int)"/> for a millisecond value that can exceed
    /// <see cref="int"/> range — used for <c>@mediaPresentationDuration</c>, where a
    /// long session's total can overflow a 32-bit ms count (int caps at ~24.8 days of ms).
    /// </summary>
    private static string FormatDurationMs(long ms)
        => "PT" + (ms / 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "S";

    private static string FormatDurationSeconds(int s)
        => "PT" + s.ToString(CultureInfo.InvariantCulture) + "S";

    /// <summary>
    /// Map an RTSP-derived channel count to its ISO/IEC 23003-3 Table 68
    /// <c>channelConfigurationIndex</c> (the <c>@value</c> for <c>AudioChannelConfiguration</c>).
    /// Indices for our supported counts {1,2,3,4,5,6,8} = {1,2,3,4,5,6,7}: only 8ch (7.1 =
    /// index <b>7</b>) diverges from a naive count-as-string — writing <c>value="8"</c> was a
    /// latent bug (Table 68-aware players treat "8" as unrecognised). <see langword="null"/>
    /// falls back to index <b>1</b> (mono). Other values (0, 7, &gt;8) shouldn't occur given
    /// the closed <c>AudioLayout</c> set; passed through as-is so an unexpected value surfaces
    /// in the MPD rather than being silently downcast.
    /// </summary>
    internal static int ChannelCountToTable68Index(int? channelCount) => channelCount switch
    {
        null or <= 0 => 1,
        1 or 2 or 3 or 4 or 5 or 6 => channelCount.Value,
        8 => 7,
        _ => channelCount.Value,
    };

    /// <summary>Buffered drift-event payload — built under <see cref="_gate"/>, logged outside.</summary>
    private readonly record struct DiagDriftEmission(LogLevel Level, string MaxRep, long MaxSeg, string MinRep, long MinSeg, long Drift);

    /// <summary>One row of the periodic per-rep rate heartbeat — built under <see cref="_gate"/>, logged outside.</summary>
    private readonly record struct DiagRateRow(string Rep, long Segs, double ElapsedSec, double Rate);
}
