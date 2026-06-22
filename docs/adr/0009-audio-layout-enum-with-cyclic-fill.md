# 0009. Audio layout — fixed NxC enum with cyclic channel fill

- Date: 2026-05-13
- Status: Accepted
- Supersedes: within TDD §Component / Data Flow — the sections `MediaLayout` immutable with `logicalChannels[]` and `layout.mode = stereo|mono|matrix` (see [contracts.md](../contracts.md) prior to this ADR, and `technical-design-document.md` §Edge Cases & Nuances).

## Context

The original audio layout design (see early TDD revisions and `contracts.md`) assumed:
- `layout.mode` enum `stereo | mono | matrix`.
- `layout.logicalChannels[]` — free-form array with `id`, `label`, `sources[]` a subset of `{L,R,C,LFE,Ls,Rs,Lb,Rb}`.

Problems:
1. **Too flexible.** The operator has to assemble the channel map by hand; there is no protection against typos like `[L, L, L]` instead of `[L, R, L, R]`.
2. **Track vs channel confusion.** The original design conflated "track" (an audio stream in RTSP/DASH) and "channel" (samples within a track). This broke when trying to describe "2 stereo tracks".
3. **Fragile Receiver contract.** Web Audio split in the browser depends on `logicalChannels[]` matching the RTP payload layout — but the runtime does not check this explicitly; the invariant was held only by convention.
4. **Opaque UX.** The operator does not understand what to choose under `mode=matrix` — the design assumed they would figure it out themselves.

In parallel: a physical capture device emits a fixed N channels (mono=1, stereo=2, 5.1=6, etc.). Mapping these N channels into an arbitrary target layout requires matrix coefficients — a complex Phase-3-level feature with no strong use case in Phase 1.

## Decision

**Audio layout — closed enum `NxC`**, where `N` = the number of audio tracks (separate audio streams in RTSP/DASH), `C` = the number of channels in each track. Closed list:

```
1x1, 1x2, 1x3, 1x4, 1x5, 1x6, 1x8,
2x4, 2x5, 2x6, 2x8,
3x4, 3x5,
4x4, 4x5, 4x8,
8x8
```

Total channels = `N * C`. An unknown value → `config_invalid`.

**Channel fill rule — cyclic source replication.** The source emits `S` channels (`S` = `capture.audio.format.channelCount`). The target layout requires `T = N * C` logical channels. Mapping:

```
target[i] = source[i mod S]   for i ∈ [0, T)
```

Examples:
- Source mono (S=1), layout `2x4` (T=8) → all 8 channels receive the same mono signal.
- Source stereo (S=2, L,R), layout `1x8` (T=8) → `L, R, L, R, L, R, L, R`.
- Source 5.1 (S=6), layout `2x4` (T=8) → `L, R, C, LFE, Ls, Rs, L, R` (first 6 verbatim, then cycling).

The server does not perform downmix, mix-to-mono, or other matrix transformations. This is **distribution**, not **mixing**.

**JSON shape:**

```json
{
  "capture": {
    "audio": {
      "deviceId": "wasapi2:audio:in:0",
      "format": { "sampleRate": 48000, "channelCount": 2, "sampleFormat": "S16LE" }
    }
  },
  "audio": {
    "layout": "1x2"
  },
  "encoder": {
    "preset": "av1-opus",
    "audio": { "element": "opusenc", "bitrateKbps": 128 }
  }
}
```

The `audio.layout` field replaces the old `layout` object entirely. `logicalChannels[]` is removed.

**Immutability:** `audio.layout` is immutable within a runtime session. Changing it requires `stop → edit config → start`. This preserves the "MediaLayout immutable" meaning from the TDD, but renames the concept to **AudioLayout** to eliminate confusion with video.

**Track vs encoder.** Each of the `N` tracks is encoded by the same encoder element (`encoder.audio.element`, e.g. `opusenc`) with the same bitrate. Multi-track in RTSP is `N` parallel RTP media streams with different payload types; in LL-DASH (Phase 2) it is `N` separate AdaptationSets. Transport detail is fixed in Phase 1b/2.

## Consequences

- `layout.mode` and `layout.logicalChannels[]` are removed from contracts. No backward-compat shim (CLAUDE.md "No backward-compatibility code").
- `MediaLayout` (DTO in the TDD) → `AudioLayout` (either a string enum, or a record `{ string Layout; int Tracks; int ChannelsPerTrack; }` generated from the enum). Phase 1a implements it as a string enum in Contracts; helpers `AudioLayout.Parse("2x4") → (2,4)`.
- UX is simplified: in Settings there is a single `Audio layout` dropdown, without a separate channel-routing table.
- The Receiver side (Phase 2) knows `N` (audio track count) and `C` (channels per track) in advance from the layout enum — no need to parse an arbitrary `logicalChannels[]`.
- The closed list of 17 values reflects the pragmatics of typical configurations (mono/stereo/5.1/7.1 + 2..8 parallel tracks). The absence of 2x1, 2x2, 2x3, 3x1, 4x1, etc. is intentional: low-channel multi-track scenarios are covered by 1xC + duplication on the Receiver, or have no production meaning at all.
- The channel fill rule is deterministic and trivially unit-testable.
- TDD §Edge Cases & Nuances "Stereo physical input expands to requested logical layout" is rewritten under the new rule.

## Open considerations (for Phase 2)

- If 5.1/7.1 input + 1x8 layout — is an explicit per-channel mute needed? Decided in Phase 2 when the Web Audio split UX appears.
- `audio.layout` in the Receiver config (Phase 2) is not yet defined; the Receiver simply consumes whatever the Source delivered over RTSP.

## Implementation (Phase 1b PR1, 2026-05-14)

Initial Phase 1b implementation (W1b2) built the matrix as `deinterleave → audiointerleave × N` (gst-plugins-good `gstinterleave.dll` + gst-plugins-base `gstaudiomixer.dll`). This pair is `GstAggregator`-derived; the aggregator state-machine forbids PAUSED transition without at least one sink pad, and the original wiring requested `audiointerleave` sink pads only in `deinterleave.NoMorePadsEvent` (after upstream caps fixate). On the first acquire the upstream branch valve was dropping events (W1b2 valve gating bug), so deinterleave never fixated caps, `NoMorePadsEvent` never fired, and the entire pipeline deadlocked at PAUSED→PLAYING. W1b2 closed with the matrix bypassed (audio RTSP branch → fakesink placeholder) and the deadlock logged as Phase 1b blocker.

PR1 (2026-05-14) pivots to **`audiomixmatrix`** (gst-plugins-bad `gstaudiomixmatrix.dll`) — a static-pad transform element that performs N-in × M-out channel matrix mixing in a single element via a coefficient matrix property. Properties:

- `in-channels` (int) — source channel count.
- `out-channels` (int) — channels per output track.
- `matrix` (`GValueArray<GValueArray<double>>`) — coefficient matrix, row-major (`matrix[outChannel][inChannel]`).
- `channel-mask` is set on the downstream `capsfilter`'s caps, not on the matrix element itself.

For ADR-0009 cyclic-fill semantics, the coefficient matrix has exactly one `1.0` per row at column `(outChannel mod sourceChannelCount)`. No summing, no weighted mixing — pure index-based selection. Special case for `channelsPerTrack == 1` from multi-channel source: take LEFT only (matrix row `[1.0, 0.0, ...]`), do NOT average — Windows capture L+R can phase-cancel under naive downmix (reference behaviour from `D:/Projects/srs/RizoCast/src/RizoCast.GstBridge.Native/src/rizocast_gstbridge_catalog_03.c` lines 86–101). Pass-through optimisation: when `channelsPerTrack == sourceChannelCount`, the matrix element is omitted entirely — `audioconvert` handles any format/sample-rate adaptation downstream.

N tracks = N parallel branches off the source-side `audio_tee`, each with its own `audiomixmatrix` instance. All pads are static and exist at pipeline construction time, eliminating the aggregator timing race that motivated this pivot.

**Channel-mask values** (set on per-track `capsfilter` caps, matching gst-libs/gst/audio/audio-channels.h bitfields):

| Channels | Mask     | Meaning |
| -------- | -------- | --- |
| 1        | 0x000    | unpositioned mono |
| 2        | 0x003    | FL+FR |
| 3        | 0x007    | FL+FR+FC |
| 4        | 0x033    | FL+FR+RL+RR (Opus quad) |
| 5        | 0x037    | FL+FR+FC+RL+RR (no LFE) |
| 6        | 0x03F    | 5.1 — FL+FR+FC+LFE+RL+RR |
| 8        | 0xC3F    | 7.1 — 5.1 + SL+SR |

AAC's alternative "4.0 surround" (FC+FL+FR+RC = 0x107) is intentionally omitted — Phase 1b emits one track per RTP stream and RTP carries no channel-mask metadata, so the codec-specific 4ch variant has no observable effect downstream. Revisit when LL-DASH AAC AdaptationSets land.

**Property-setting mechanism.** The `matrix` property's type is a nested `GValueArray<GValueArray<double>>`. gstreamer-sharp 1.24.3-preview6's `GLib.ValueArray` wrapper crashes on the nested-array copy path that `g_object_set` invokes. The implementation therefore sets the property via `gst_util_set_object_arg` (`Gst.Util.SetObjectArg` in managed code) with the GStreamer-canonical textual form `<<(double)c00,(double)c01,...>,<(double)c10,...>>`. The `(double)` typecast prefix is mandatory — without it the value-deserialiser infers `int` and the property setter rejects with `"value array is not a list of doubles"`. Helper: `AudioLayoutExtensions.FormatMatrixForAudioMixMatrix(double[][])` in `RizoCast.Contracts`.

**Numeric caveat.** `audiomixmatrix` internally promotes input samples to floating-point, applies the coefficient (always `1.0` or `0.0` in our cyclic-fill case), and rounds back to the configured output format. For floating-point coefficients this is exact for `1.0`/`0.0`; for general non-{0,1} coefficients an LSB-level rounding artifact is possible on S16LE/S24LE output. RizoCast's level tap is upstream of the matrix (always-on, runs on raw producer PCM before any track expansion), so loudness measurements are unaffected. Document for future contributors so the implementation is not "improved" with a different mixer assuming numeric parity with `deinterleave+audiointerleave`.

**Files:**
- `src/RizoCast.Contracts/Source/AudioLayoutExtensions.cs` — `BuildCyclicCoefficientMatrix`, `FormatMatrixForAudioMixMatrix`, `ChannelMaskFor`.
- `src/RizoCast.MediaCore.Source/Pipeline/AudioLayoutMatrix.cs` — pipeline element construction per track.
- `src/RizoCast.MediaCore.Source/Pipeline/GstElementExtensions.cs` — `PropString` helper wraps `Gst.Util.SetObjectArg`.
- `build/publish-source.ps1` — `gstaudiomixmatrix.dll` whitelist, `audiomixmatrix` in MUST self-check.

## See also

- [contracts.md §`source.config.json`](../contracts.md#sourceconfigjson)
- [ux/source-admin.md §Settings tab](../ux/source-admin.md#settings-tab)
- TDD §Edge Cases & Nuances, §Replication Guide.
