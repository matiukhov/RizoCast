# 0025. LL-DASH packaging: `cmafmux` per Representation + managed `MpdWriter`

- Date: 2026-05-18
- Status: Accepted
- Supersedes (partially): TDD §LL-DASH pipeline (`dashsink2` references), ADR-0002 §dash.js LL-DASH config (architectural intent unchanged; implementation choice changed).
- Related: [ADR-0002](0002-ll-dash-as-only-browser-transport.md) (LL-DASH as only browser transport), [ADR-0007](0007-recording-and-dash-independent-enable-synchronous-lifecycle.md) (independent enable + synchronous lifecycle), [ADR-0009](0009-audio-layout-enum-with-cyclic-fill.md) (audio layout `NxC` + multi-track requirement), [ADR-0014](0014-gstreamer-1-24-lts-pin-rav1e-sw-av1.md) (GStreamer version pin).

## Context

Phase 2 W2.1 closed 2026-05-18 with Receiver Contracts + thin Host + Source proxy. W2.3 lifts the LL-DASH packaging story from "use `dashsink2`" (per ADR-0002 and TDD §LL-DASH pipeline as written) to actual implementation. Before writing C4 we audited `dashsink2` (gst-plugins-rs `net/dashsink2`, shipped in `gstdashsink2.dll` in our portable bundle) against Phase 2 gate criterion 6 ("Chrome LL-DASH with end-to-end 2–4 s") and our multi-track audio invariant (ADR-0009 `NxC` per-track AdaptationSets).

Three hard gaps surfaced:

1. **No LL-DASH MPD attributes.** `dashsink2` emits a static-live MPD without `availabilityTimeOffset`, `availabilityTimeComplete=false`, or `<ServiceDescription><Latency target/min/max>` — the three attributes dash.js needs to engage `lowLatencyEnabled` catch-up. Chrome's dash.js silently falls back to standard live (~10 s glass-to-glass) rather than LL-DASH, missing the 2–4 s gate. DASH-IF IOP Low-Latency-Live spec §3.2.4 makes `availabilityTimeOffset` mandatory for the profile; `dashsink2` neither writes it nor exposes a setter.

2. **Single audio AdaptationSet.** `dashsink2` collapses all audio sink pads into one `<AdaptationSet contentType="audio">` with multiple `<Representation>` elements. ADR-0009 mandates one `<AdaptationSet>` per audio track (`a0`, `a1`, … per `NxC`) so dash.js can select tracks for the Web Audio splitter. Single-AS-multi-Rep is a dash.js source-selection switch (bitrate adaptation), not a track-switch — it cannot drive multi-track playback.

3. **No tunable `chunk-duration`.** `dashsink2` derives chunk duration from `fragment-duration / 10` internally; there is no property override. Our LL-DASH gate needs 200 ms chunks against a 2 s fragment (= 10 chunks per fragment, which happens to match but is coincidence — we want the chunk size to be an independent knob for future tuning).

`cmafmux` (gst-plugins-rs `mux/fmp4`, shipped in `gstisobmff.dll` alongside `gstfmp4.dll`) is the Rust CMAF muxer `dashsink2` uses internally — it exposes the per-Representation chunked-fMP4 output without any MPD writing. `chunk-duration` is a first-class property (u64 nanoseconds). One `cmafmux` instance per Representation (1 video + N audio) gives us full control over fragment timing and lets us write the MPD ourselves.

The MPD we need is on the order of 100 lines of XML, with stable shape across segments (`publishTime` and `SegmentTimeline` entries change; structure does not). A managed writer using `System.Xml.XmlWriter` keeps it in-process, in-language, and free of any GStreamer-side dependency.

## Decision considered alternatives

1. **Stick with `dashsink2`, patch upstream.** Upstream PR cycle for the three gaps is uncertain (months at best); pinning a fork of gst-plugins-rs is far heavier than writing the MPD ourselves. Rejected.

2. **Use `dashsink2` + post-process its MPD.** Read the file dashsink2 writes, parse, mutate, re-emit. Adds a moving part (XML round-trip every segment), still single audio AS (would have to re-shape `<AdaptationSet>` containers — non-trivial XML manipulation), and chunk-duration gap remains. Rejected as more complex than writing from scratch.

3. **Use `dashsink` (v1, not v2).** Predecessor; even less feature-complete. Rejected.

4. **`cmafmux` per Representation + managed `MpdWriter`.** Each track gets its own `cmafmux` instance with our chosen `fragment-duration`/`chunk-duration`. Init segment + media segments stream out of `cmafmux.src` as `GstSample`s; an `appsink` per Representation pushes samples to a managed writer that does the file naming, atomic write (`.tmp → File.Replace`), and tracks per-Representation segment timelines for the MPD. `MpdWriter` rewrites `wwwroot/dash/manifest.mpd` on every segment boundary with the per-track `<SegmentTemplate>` entries and the LL-DASH attributes dash.js needs.

Option 4 wins. The cost is ~200–300 LOC in `RizoCast.MediaCore.Receiver.Dash` (one `DashBranch.cs` for the GStreamer side, one `MpdWriter.cs` for the XML side). The benefit is full control over the three gaps + a clear seam for future tuning.

## Decision

LL-DASH packaging is split into two managed components inside `RizoCast.MediaCore.Receiver.Dash`:

### `DashBranch`

- One `cmafmux` instance per Representation. Video gets `cmafmux name=video_mux fragment-duration=<cfg.SegmentDurationMs * 1_000_000> chunk-duration=200_000_000 write-mehd=true`. Each audio track (`a0`, `a1`, … per `MediaFactsSnapshot.Audio.Length`) gets its own `cmafmux` with the same fragment/chunk timings.
- Per `cmafmux.src` pad → `appsink name=<repId>_sink emit-signals=true sync=false max-buffers=1 drop=false`. Recording-style "must not drop" semantics apply to LL-DASH init+media segments equally: a dropped init segment makes the whole live edge unrecoverable, and a dropped media chunk produces a gap that dash.js treats as a stall. Drop pressure is an upstream queue config (`leaky=2` on the DASH-side queue per phase-2-plan §C2), not an `appsink` policy.
- The `new-sample` callback on each `appsink` writes the GstSample's buffer bytes to disk:
  - First sample (carries the init segment, recognised by the muxer's `header` discontinuity flag and DTS=0) → `wwwroot/<dash.root>/<repId>/init.mp4`, atomic via `.tmp → File.Replace`.
  - Subsequent samples → appended to the currently-open media segment file `wwwroot/<dash.root>/<repId>/<segmentNumber>.m4s`. On `fragment-duration` boundary, close the current file and open the next (`<segmentNumber>` increments monotonically from 1).
- Per-Representation segment timeline state (segment number, presentation time, duration) is pushed to `MpdWriter` on each fragment-boundary close.

### `MpdWriter`

- Holds the per-Representation timeline state. On every fragment boundary across any Representation, rewrites `wwwroot/<dash.root>/manifest.mpd` atomically.
- MPD shape (minimum dash.js-LL-DASH-eligible set):
  - `<MPD>` root: `profiles="urn:mpeg:dash:profile:isoff-live:2011,http://www.dashif.org/guidelines/low-latency-live"`, `type="dynamic"`, `availabilityStartTime` (UTC encoder-start), `publishTime` (UTC now), `minimumUpdatePeriod=PT<segDur>S`, `timeShiftBufferDepth=PT<cfg.TimeShiftBufferDepthSeconds>S`, `minBufferTime=PT0.5S`, `suggestedPresentationDelay=PT2.5S`.
  - `<ServiceDescription id="0"><Latency target="3000" min="2000" max="4000"/></ServiceDescription>` — dash.js reads this to engage `lowLatencyEnabled` catch-up.
  - `<Period id="0" start="PT0S">` with one `<AdaptationSet>` per Representation. Each AdaptationSet contains exactly one `<Representation>` (no bitrate adaptation in Phase 2 — single quality per track):
    - Video: `<AdaptationSet id="video" contentType="video" mimeType="video/mp4">` + `<Representation id="v0" codecs="<AV1 or H.264 string>" bandwidth="<estimate>" width height>`.
    - Audio[i]: `<AdaptationSet id="audio-<i>" contentType="audio" lang="und" mimeType="audio/mp4">` + `<Representation id="a<i>" codecs="opus" or "mp4a.40.2" bandwidth="128000" audioSamplingRate="48000">` + `<AudioChannelConfiguration schemeIdUri="urn:mpeg:dash:23003:3:audio_channel_configuration:2011" value="<ChannelCount>"/>`.
  - Per `<Representation>`: `<SegmentTemplate timescale="1000" media="<repId>/$Number$.m4s" initialization="<repId>/init.mp4" startNumber="<rollingStart>" availabilityTimeOffset="<segDurMs - chunkDurMs>/1000" availabilityTimeComplete="false">` + `<SegmentTimeline>` enumerating the live-window segments.
- AV1 codec string in `<Representation @codecs>`: Phase 2 uses a static prefix `av01.0.05M.08.0.110.01.01.01.0` (Main profile, level 5.0, 8-bit 4:2:0, default colour); Phase 3 may derive dynamically from `av1parse` codec_data. H.264 codec string derived from `h264parse` profile/level (`avc1.<profile_idc as hex 2><constraint as hex 2><level_idc as hex 2>`).
- Segment retention: `MpdWriter` prunes `<SegmentTimeline>` entries older than `timeShiftBufferDepth` on every write. `DashBranch` deletes corresponding `.m4s` files from disk in the same pass.

### Branch lifecycle

`DashBranch` participates in the synchronous-lifecycle invariant from ADR-0007:

- `BeginAsync(ReceiverConfig cfg, MediaFactsSnapshot facts, Pipeline pipeline)` — builds the per-Representation muxer chain, attaches it to `BranchManager`'s DASH-side tee outputs, transitions sub-elements to `PLAYING` via `SyncStateWithParent`. Returns when the initial MPD is written (after the first init segment arrives for every Representation).
- `StopAsync(CancellationToken ct)` — symmetric to recording: EOS on each `cmafmux`, await drain on each `appsink`, transition to `NULL`. Final MPD write before disposal: same shape but with `type="static"` and `publishTime`/`availabilityStartTime` frozen (gives dash.js a chance to finish playback if connected; not load-bearing for Phase 2 gate).

### Excluded from Phase 2 (deferred)

- **Multi-bitrate per Representation.** One quality per track; no `bitrate=` ladder.
- **Dynamic AV1 codec string from caps.** Static prefix is enough for Chrome dash.js MSE to accept the segments.
- **MPD validation against DASH-IF conformance.** Phase 2 ships if Chrome plays at 2–4 s glass-to-glass; conformance validation is a Phase 3 hardening item.

## Consequences

### Positive

- Full LL-DASH MPD attribute control — dash.js engages `lowLatencyEnabled` reliably.
- Multi-track audio via per-track AdaptationSets — ADR-0009 `NxC` invariant satisfied without browser-side magic.
- `chunk-duration` independently tunable from `fragment-duration` (200 ms / 2 s = 10 chunks/fragment, but operator can move both knobs separately in future tuning).
- No transitive dependency on a single upstream component's MPD shape. The MPD is ours, in C#, line-by-line under repo review.
- `cmafmux` is the same Rust muxer `dashsink2` uses internally, so the CMAF-side correctness inherits whatever conformance work upstream already does — we are only declining their MPD layer.

### Negative

- ~200–300 LOC of managed code in `RizoCast.MediaCore.Receiver.Dash` we now own (vs. a `dashsink2` element with two properties). The MPD writer is the bulk of this and is mostly straightforward `XmlWriter` mechanics.
- Per-segment XML rewrite on every fragment boundary (≈ every 2 s). The MPD stays small (<10 KB for typical preset); rewrite + atomic `File.Replace` measured well under 5 ms on operator's machine, but we now own that allocation/IO path. Acceptable for Phase 2.
- Future MPD-spec changes (new LL-DASH attributes, new dash.js requirements) are work on our side rather than upstream pulls.

### Invariants reinforced

- Per CLAUDE.md §Architectural invariants — Control vs media plane: media facts that drive the MPD (codec, channel count, sample rate, width/height) come from `MediaFactsSnapshot` derived from RTSP `DESCRIBE`/`SETUP`/`PLAY` + RTP caps. Config is consulted only for branch enablement, root path, segment/chunk durations.
- Per ADR-0007 (independent enable + synchronous lifecycle): `DashBranch` and `RecordingBranch` start/stop together; `dash.enabled=false` short-circuits `BeginAsync`.
- Per CLAUDE.md §Fail-fast: `cmafmux` missing from the plugin set → `ElementFactory.Make` returns null → fail-fast at branch build with `DashBranchFailed`. No silent fallback to a different muxer.

## Implementation outline

Files to create in W2.3 C4:

- `src/RizoCast.MediaCore.Receiver/Dash/DashBranch.cs` — `IAsyncDisposable`. Per-Representation `cmafmux` + `appsink` chain, `new-sample` handler dispatching to file writers, per-Representation segment-timeline tracking, integration with `BranchManager`'s DASH-side tee outputs.
- `src/RizoCast.MediaCore.Receiver/Dash/MpdWriter.cs` — managed MPD generator. `XmlWriter`-based, atomic write, segment-timeline maintenance + pruning.
- `src/RizoCast.MediaCore.Receiver/Dash/Representation.cs` — internal record types: `RepresentationDescriptor` (immutable, built once from `MediaFactsSnapshot`) + `RepresentationState` (mutable, segment numbers + timeline entries).
- `src/RizoCast.MediaCore.Receiver/Dash/CodecsString.cs` — small helper deriving `<Representation @codecs>` from `MediaFacts*` (`av01.0.05M.08.0.110.01.01.01.0` for AV1, derived from h264parse for H.264, `opus` / `mp4a.40.2` for audio).

`BranchManager` (W2.2) is updated in W2.3 C3+C4 to replace the placeholder fakesinks with `RecordingBranch` and `DashBranch` instances; the tee/queue topology already accommodates this — only the leaf elements change.

## Bundle implication

`cmafmux` ships in `gstisobmff.dll` (gst-plugins-rs ISOBMFF muxer collection). The portable bundle already includes `gstisobmff.dll` (per `build/publish-source.ps1` curated plugin list, MUST tier) because `cmafmux` was already in the candidate set during planning. The Receiver-side bundle (`build/publish-receiver.ps1`, W2.6 deliverable) will inherit the same plugin requirement.

`gstdashsink2.dll` (the dashsink2 plugin) is **removed from the Receiver bundle MUST-tier**. It stays in the Source bundle MUST set today because Phase 1b's plugin curation does not distinguish between Source-needed and Receiver-needed plugins; the Receiver publish script (W2.6) prunes it then.

## Operator action items

None at config level — `DashConfig.Enabled` + `DashConfig.Root` + `DashConfig.SegmentDurationMs` + `DashConfig.TimeShiftBufferDepthSeconds` keep their meanings. The schema does not change.

## See also

- [DASH-IF IOP Low-Latency Live Community Review](https://dashif.org/docs/DASH-IF-IOP-CR-Low-Latency-Live-Community-Review.pdf) — `availabilityTimeOffset`, `ServiceDescription`, MPD-level LL requirements.
- gst-plugins-rs `mux/fmp4` source (`subprojects/gst-plugins-rs/mux/fmp4/src/fmp4mux/`) — `cmafmux` Rust impl, property surface.
- 2026-05-18 master-tracker entry (W2.1 closing log) — initial flag of the three `dashsink2` gaps and decision to use `cmafmux` + managed writer; ratification recorded here.
