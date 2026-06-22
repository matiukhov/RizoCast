using System;
using System.Collections.Generic;
using System.Threading;
using GstBuffer = Gst.Buffer;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// Per-device-pipeline timeline rebase (ADR-0060). ONE instance per <see cref="DeviceMediaBinding"/>,
/// shared across ALL that device's lanes — every cell/mic <c>appsrc</c> registers on its source's
/// <see cref="RawFanout"/> with this same instance. The latch subtracts one offset from every lane's PTS/DTS.
///
/// <para>
/// <b>One shared offset across lanes (load-bearing).</b> Producers run on a shared clock + frozen base-time
/// (ADR-0059), so running-time PTS grow with uptime; a device pipeline gets its own base-time at connect and
/// its sink would hold "future"-stamped buffers (latency-grows-with-uptime). Subtracting a SINGLE per-device
/// offset shifts the whole device timeline to ~0 while leaving relative lane spacing untouched — A/V and
/// cell-vs-cell stay sample-accurate. A per-LANE offset would reintroduce A/V skew; DO NOT split per appsrc.
/// </para>
///
/// <para>
/// <b>Per device, not per source.</b> One source can feed several devices (source reuse, ADR-0043 §Decision 1),
/// each starting at a different wall time needing its OWN offset — so the offset lives here (attached at
/// consumer registration), not on the shared <see cref="RawFanout"/>.
/// </para>
///
/// <para>
/// <b>Latch on the LATEST lane (cold-connect A/V parity).</b> On a cold connect the device opens during the
/// producers' startup transient and lanes deliver first buffers staggered (webcam first frame lags mic by
/// ~90 ms); latching from the earliest lane would open the timeline before the late lane has data, so the
/// early lane LEADS (audio-leads-video). Instead latch to <c>max(first PTS across all expected lanes)</c> once
/// EVERY lane delivered its first buffer (<see cref="ExpectLanes"/> says how many). Pre-latch buffers are
/// DROPPED (<see cref="Apply"/> returns false) so all lanes start at rebased 0 together, matching the hot-reconnect
/// path. Bounded: the producer-open gate ensures every producer is flowing before wiring, so the latch completes
/// within ~one buffer period. Negative results clamp to 0; untimed buffers pass through. Lock-free after latch.
/// </para>
/// </summary>
internal sealed class DeviceRebaseState
{
    /// <summary>Latched offset in ns; <see cref="Unset"/> until every expected lane has delivered its first buffer.</summary>
    private long _offsetNs = Unset;
    private readonly object _lock = new();

    /// <summary>Number of lanes (cell + mic appsrcs); the latch waits for the first buffer of each. Set via
    /// <see cref="ExpectLanes"/>; 0 until then drops buffers (no latch).</summary>
    private int _expectedLanes;

    /// <summary>First PTS per lane (keyed by consumer appsrc handle), collected until latch. Guarded by <see cref="_lock"/>.</summary>
    private readonly Dictionary<IntPtr, long> _laneFirstPts = new();

    /// <summary>Running max of the per-lane first PTS — becomes the offset once all expected lanes are present.</summary>
    private long _maxFirstPts = long.MinValue;

    /// <summary>
    /// The latched rebase offset in ns, or <see cref="Unset"/> (-1) until latched. The device overlay probe
    /// (<see cref="DeviceMediaBinding"/>, ADR-0060) reads this to reconstruct the SHARED producer running-time
    /// (<c>= device-rebased PTS + offset</c>, ADR-0059) and stamp it as a <c>ReferenceTimestampMeta</c>, so
    /// preview and every RTSP client burn an IDENTICAL overlay timestamp for the same frame. Lock-free read.
    /// </summary>
    public long OffsetNs => Volatile.Read(ref _offsetNs);

    private const long Unset = -1L;

    /// <summary>GStreamer's <c>GST_CLOCK_TIME_NONE</c> sentinel — an unset PTS/DTS; such buffers are passed through unmodified.</summary>
    private const ulong ClockTimeNone = ulong.MaxValue;

    /// <summary>
    /// Declare how many lanes (cell + mic appsrcs) the device registers, so the latch knows when EVERY lane has
    /// delivered its first buffer. MUST be called with the final count before/at consumer wiring; until set (0)
    /// the latch never fires and <see cref="Apply"/> drops buffers.
    /// </summary>
    public void ExpectLanes(int count) => Volatile.Write(ref _expectedLanes, count);

    /// <summary>
    /// Rebase <paramref name="buffer"/> in place and report whether to forward it. Before latch, records this
    /// lane's first PTS and returns <c>false</c> (drop) until every expected lane delivered one; then latches the
    /// offset to <c>max(first PTS across lanes)</c> and rebases. Mutating the buffer's timestamps is safe — it's a
    /// per-consumer CopyRegion clone (writable, shares only frame MEMORY, ADR-0043 zero-frame-copy).
    /// </summary>
    /// <param name="buffer">The per-consumer clone to rebase in place.</param>
    /// <param name="laneKey">Stable per-lane identity (the consumer appsrc handle) used to collect one first PTS per lane.</param>
    /// <returns><c>true</c> to forward (rebased); <c>false</c> to drop (pre-latch, lane set incomplete).</returns>
    public bool Apply(GstBuffer buffer, IntPtr laneKey)
    {
        var pts = buffer.Pts;
        if (pts == ClockTimeNone)
        {
            return true; // Untimed buffer — forward as-is (don't gate the latch on it; raw capture is timed).
        }

        // Lock-free fast path once latched; the lock fires only during startup collection.
        var offset = Volatile.Read(ref _offsetNs);
        if (offset == Unset)
        {
            lock (_lock)
            {
                if (_offsetNs == Unset)
                {
                    // Record this lane's FIRST PTS (once per lane) and track the running max.
                    if (!_laneFirstPts.ContainsKey(laneKey))
                    {
                        _laneFirstPts[laneKey] = (long)pts;
                        if ((long)pts > _maxFirstPts) _maxFirstPts = (long)pts;
                    }

                    // Latch only when every expected lane has shown up — offset = the LATEST lane's first PTS,
                    // so earlier lanes' lead is clamped away and all lanes open at rebased 0 together.
                    var expected = Volatile.Read(ref _expectedLanes);
                    if (expected > 0 && _laneFirstPts.Count >= expected)
                    {
                        _offsetNs = _maxFirstPts;
                        offset = _offsetNs;
                    }
                    else
                    {
                        return false; // Not all lanes present yet — drop this pre-latch buffer (no lane may lead).
                    }
                }
                else
                {
                    offset = _offsetNs;
                }
            }
        }

        var rebasedPts = (long)pts - offset;
        buffer.Pts = rebasedPts >= 0 ? (ulong)rebasedPts : 0UL; // clamp: early lane's pre-latch lead floored to 0

        var dts = buffer.Dts;
        if (dts != ClockTimeNone)
        {
            var rebasedDts = (long)dts - offset;
            buffer.Dts = rebasedDts >= 0 ? (ulong)rebasedDts : 0UL;
        }
        return true;
    }
}
