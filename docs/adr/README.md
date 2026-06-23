# Architecture Decision Records

Append-only. One file — one decision. Name: `NNNN-short-title.md`.

## Format

```markdown
# NNNN. Title

- Date: YYYY-MM-DD
- Status: Accepted | Superseded by ADR-MMMM | Deprecated

## Context
What existed, what the problem was, which alternatives were considered.

## Decision
What was decided.

## Consequences
What it gives, what it costs, which invariants appear, what it affects in the TDD.
```

## Rules

- **Append-only.** An accepted ADR is not edited, except for the Status field. Changing a decision = a new ADR + changing the old one's Status to `Superseded by NNNN`.
- **One file — one scope.** Do not merge.
- **Cross-references.** An ADR references the TDD/Tier 2 docs. The corresponding TDD/docs section must reference the ADR.
- Numbering is monotonic, with no gaps.

## Index

| # | Title | Status |
| --- | --- | --- |
| 0001 | gstreamer-sharp as the only media stack, no native bridge | Accepted |
| 0002 | LL-DASH as the only browser transport (WebRTC excluded) | Accepted |
| 0003 | One shared `rtspsrc` + `tee` fan-out on the Receiver | Accepted |
| 0004 | Codec presets: AV1+Opus primary, H.264+AAC fallback | Accepted |
| 0005 | Greenfield: no backward-compatibility code | Accepted |
| 0006 | Phase 1 split into 1a (config via web UI) and 1b (RTSP + VLC) | Accepted |
| 0007 | Recording and LL-DASH — independent enable, synchronous lifecycle | Accepted |
| 0008 | Library-first: thin Host projects, endpoint mapping extension method | Accepted |
| 0009 | Audio layout — closed enum NxC with cyclic channel fill | Accepted |
| 0010 | Config: trust the operator, no schema validation or revision | Accepted |
| 0011 | Source — shared capture pipeline with ref-counted lifecycle (preview + RTSP) | Accepted |
| 0012 | gstreamer-sharp acquisition: NuGet (`GstSharpBundle`) + system runtime | Superseded by 0022 |
| 0013 | Portable distribution for Windows x64 (curated GStreamer bundle) | Accepted (self-check part superseded by 0034) |
| 0014 | GStreamer 1.24.x LTS pin + rav1e SW AV1 substitution | Version-pin superseded by 0052 (rav1e SW-AV1 substitution still in force) |
| 0015 | Branch gating via inter-element fan-out | Accepted |
| 0016 | `gst-rtsp-server` via minimal P/Invoke (managed bindings absent from GstSharpBundle) | Accepted |
| 0017 | Hardware-map snapshot carries `Schema` field for invalidation on enumerator drift | Accepted |
| 0018 | Capture format nullable + auto-seed config from hardware map after detection | Accepted |
| 0019 | Single config-change orchestrator (RtspServerHost) + TCP-only RTSP transport + no consumer-side do-timestamp | Accepted |
| 0020 | Preview lifecycle via explicit subscribe / unsubscribe (replaces 2 s sliding TTL) | Superseded by 0021 |
| 0021 | Preview as an MJPEG stream (multipart/x-mixed-replace), HTTP request = lifecycle | Accepted |
| 0022 | gstreamer-sharp: in-repo fork built from upstream + MiniObject ref-leak patch | Accepted |
| 0023 | Producer audio publication gated by first raw video buffer (valve in audio inter branch) | Accepted |
| 0024 | Exclude `mfh264enc` from probe + codec map (CUDA MFT ABI) | Superseded by 0050 |
| 0025 | LL-DASH packaging: `cmafmux` per Representation + managed `MpdWriter` | Accepted |
| 0026 | Optional substream chains in producer pipeline + per-substream runnability gate | Accepted |
| 0027 | RTSP `bindAddress` configurable per `RtspConfig` field (default loopback) | Accepted |
| 0028 | Receiver host runs a dedicated GLib `MainLoop` thread for finalizer drain | Accepted |
| 0029 | LL-DASH setpoint tuning: target 2.0 s glass-to-glass (1 s segment + 1 s H.264 GOP + tuned catchup) | Accepted |
| 0030 | LL-DASH per-session folders + sharded segment storage | Accepted |
| 0031 | Per-consumer-kind inter-element channels (one `intervideosink`/`interaudiosink` per kind in the producer) | Accepted |
| 0032 | LL-DASH audio-leads-video segment-emit phase offset as a healthy baseline (cmafmux + keyframe-alignment, not chain heaviness); warn threshold 2 → 3 | Accepted |
| 0033 | Defer DASH audio publication until `cmafmux` confirms first video keyframe (Plan H rollback; previously misnumbered 0026) | Accepted |
| 0034 | Remove the post-publish `gst-inspect` self-check from the publish scripts (copy-whitelist fail-fast remains) | Accepted |
| 0035 | Source confidentiality mode — producer-level best-effort face blur (appsink→OpenCvSharp→appsrc bridge) | Accepted (amended by 0057 — application point) |
| 0036 | Source audio privacy — producer-level voice anonymization (appsink→DSP→appsrc bridge, randomized McAdams) | Accepted (amended by 0057 — application point) |
| 0037 | TLS for HTTP/WS/RTSP surfaces — operator-provisioned certs (PFX/PEM, secret-ref password), TLS decoupled from auth; single HTTPS-listener, boot-only, fail-fast | Accepted (Phase 7 gate 2026-06-03) |
| 0038 | generalized video `SourceType` taxonomy (`local-capture`/`ipcamera`; typed discriminator, not a deviceId-prefix) for non-enumerable sources | Accepted (Phase 8 gate 2026-06-08) |
| 0039 | IP-camera ingest = dual-mode (passthrough default + decode-to-raw) | Accepted (Phase 8 gate 2026-06-08) |
| 0040 | Windows screen-capture element (`d3d11screencapturesrc`) + monitor addressing (`monitor-index`; native-resolution capture, fps-only; visual monitor picker via `Source/Monitor` enumeration; system-memory normalization via `d3d11download`+`videoconvert`) | **Accepted** (Phase 9 gate 2026-06-09) |
| 0041 | Desktop-audio loopback as a first-class audio `SourceType=desktop-audio` (`wasapi2src loopback=true`; un-filter loopback shadow-sources only under the desktop-audio kind, the ADR-0017 mic-list invariant preserved) | **Rejected** (2026-06-09, before the Phase 9 gate — desktop screen-share uses an ordinary audio capture device; `AudioSourceType` not shipped) |
| 0042 | Multi-source capture pool — `sources[]` replaces singular `capture`; producer per pool source; ADR-0011 refcount keyed by `sourceId`; source-failure cascades to dependent devices | Accepted (Phase 10; operator gate 2026-06-13) |
| 0043 | In-process raw multi-reader fan-out (`appsink`→N `appsrc`, zero-copy ref) + per-device composition (`compositor` grid + per-cell resize + per-device encode) + audio channel-concat (`deinterleave`→`interleave` → ≤4-ch `1×C` tracks); new `compose` path, ADR-0031 unchanged for `{preview,rtsp}` | Accepted (Phase 10; operator gate 2026-06-13) |
| 0044 | Multi-mount RTSP (`/devices/<name>`, one factory per device + per-device recycle) + virtual-device config (`devices[]` ≤8) + per-device runnability + lifecycle; single-mount→multi-mount flip | Accepted (Phase 10; operator gate 2026-06-13) |
| 0045–0046 | _Reserved (provisional) for Phase 11 — created during their implementation; see `docs/master-tracker.md`_ | — |
| 0047 | Receiver: clean shutdown on abrupt Source disconnect (drain-latch + bounded rtspsrc teardown + mid-runtime fault → Failed state) | Accepted |
| 0048 | Subprocess-isolated codec probe (crash-prone `nv*`/`qsv*`/`mf*` elements are probed in a short-lived child process; a probe crash does not bring down the host) | Accepted (Phase 6 gate 2026-06-02) |
| 0049 | Re-enable `gstnvcodec` via a bundled ABI-matched CUDA-12 redist in `runtime/bin` (PATH-prepend shadowing the operator's CUDA; driver DLL operator-provisioned) | Accepted (Phase 6 gate 2026-06-02) |
| 0050 | Re-enable `mfh264enc` on top of the subprocess-isolated probe (ADR-0048) + bundled CUDA-12 (ADR-0049); zero-install hardware-ish H.264, encode-time vendor-MFT risk host-smoke-gated | Accepted (Phase 6 gate 2026-06-02) |
| 0051 | The Opus encoder always encodes at 48 kHz (decoupled from `encoder.audio.sampleRate`) — CMAF track-timescale == DASH MPD audio-timescale == Opus RTP clock; fixes artifact-ridden DASH audio with a non-48k microphone | Accepted |
| 0052 | GStreamer runtime line — 1.29.x (removes the 1.24-LTS version pin ADR-0014); single supported line for the fork binding + bundle, no coarse version-gate | Accepted |
| 0053 | Source audio capture — native capture + real `audioresample` + working-rate normalization (F32LE/workingRate; `workingRate = preset==Opus?48000:encoder.audio.sampleRate`); `capture.audio.format` informative (read-only UI, except channelCount); Opus rate locked in the UI; opusenc input F32LE; removes `ReconcileDefaultDeviceFormat` + fixes "metallic 16 kHz" | Accepted (amended by 0057 — working rate narrowed to constant 48 kHz) |
| 0054 | HTTPS toggle in the admin UI + app-generated self-signed cert (amends 0037 cert-source decision); explicit `POST /api/tls/provision` (ADR-0010 full-doc-write preserved); boot-only/restart-required | Accepted (Phase 7 gate 2026-06-03) |
| 0055 | Unified secure-mode — Receiver HTTPS/WSS toggle (mirrors 0054) + `SourceLinkConfig` host/port redesign (scheme derived from the secure-mode flag, not hand-typed URLs); cert-gen moved to shared RizoCast.Hosting; Source rtsps-URL display | Accepted (Phase 7 gate 2026-06-03) |
| 0056 | Instrumentation burst — managed `appsink→sum→appsrc` bridge (`BurstMixBridge`, verbatim-PTS, eliminates the ~150 ms A/V skew of the old `audiomixer` path) | Accepted (amended by 0057 — application point; amended 2026-06-18 — 3 kHz carrier + producer-time keying) |
| 0057 | Split source pools (`videoSources[]`/`audioSources[]` replace `sources[]`; test sources as pool kinds — global `testMode` removed) + per-device processing (blur/voice-anon/burst on the device output, post-composition pre-encode; amends application point 0035/0036/0056; desktop-blur restriction lifted) + computed layout (`videoSourceIds[]` instead of `layout`/`cells[]`) + independent per-device codecs (`EncoderPreset` removed; element-per-codec `EncoderConfig`) + auto-identity/first-run seeding + `AudioOutputConfig.Layout` removed | Accepted (Phase 10 rework; operator gate 2026-06-13) (amended by 0058 — audio-only device) |
| 0058 | Audio-only virtual device (0 video iff ≥1 audio → audio-only RTSP mount; runnability floor «≥1 of {video, audio}», video 0..4 / 1..4 when present; conditional per-lane encoder element; levels-only preview; video-only symmetric) | Accepted (Phase 10 W10.12; operator gate 2026-06-12) |
| 0059 | Shared clock + shared base-time across per-source producers (every `producer_<id>` is forced onto one `SystemClock` + one `base_time` via `UseClock`/`StartTime=NONE`/`BaseTime`; fixes the ~1–2 s audio-leads-video skew from inter-producer base-time divergence after the split into per-source pipelines) | Accepted (Phase 10 rework; operator host-smoke 2026-06-13) |
| 0060 | Per-device timeline rebase at fan-out ingress (`DeviceRebaseState`: latch the PTS of the device's first buffer, subtract from all lanes → the device timeline starts at ~0, the sink does not hold back "future" buffers; fixes latency-grows-with-uptime from the ADR-0059 frozen anchor; one offset per device preserves A/V/video-video sync; per-consumer rewrite in the `RawFanout` push) | Accepted (Phase 10 rework; operator host-smoke 2026-06-13) (amended by 0061 — overlay render mode; amended 2026-06-18 — latch-on-latest-lane, fixes cold-connect audio-leads-video) |
| 0061 | Unified producer-time overlay across device pipelines (display-only, amends 0060) — `timeoverlay time-mode=reference-timestamp` renders the SHARED producer running-time (= device-rebased PTS + offset, ADR-0059), set by the managed bridge `ProducerTimeStampBridge` (`appsink→CopyRegion(+meta)→appsrc` before `dev_overlay_time` — a pad-probe won't do: the post-compositor buffer is non-writable + gstreamer-sharp does not swap the buffer in a probe); `reference-timestamp-caps` is pinned in managed code (the `x-ntp` default doesn't match); preview + every RTSP/DASH client of the device burn the SAME timestamp for one frame; sync PTS/latency/RTP untouched; burst-vs-overlay coincidence retired | Accepted (Option A; operator host-smoke 2026-06-16 — preview+RTSP+DASH overlay parity, latency unchanged) (amended 2026-06-18 — burst-vs-overlay coincidence RESTORED: burst also keys off producer-time) |
| 0062 | LL-DASH default `chunk-mode=1` (true-LL) + ratify classic-live MPD (amends 0025/0029) — diagnose-first rework found shipped `chunk-mode=2` starves the dash.js buffer per segment → visible H.264 per-segment video freeze out-of-box (hardware AV1 masked it); flip `DashConfig.ChunkMode` default 2→1 (field-less configs inherit fix), keep configurable; classic-live MPD ratified (ATO profile NOT restored); historical mode=1 tail-loss did not reproduce on local-encode; passthrough untested (set 2 if it regresses) | Accepted (LL-DASH rework; operator headed head-to-head 2026-06-18) |
| 0063 | Configurable per-device RTSP mount prefix/suffix (amends 0044) — `VirtualDevice.MountPrefix`/`MountSuffix` (optional scalars) build `/<prefix>/<name>/<suffix>` via one `VirtualDeviceMount.Build` shared by the Source mount + `GET /api/devices` DTO; prefix `null` ⇒ `devices` (existing paths unchanged), explicit `""` ⇒ no leading segment (`/<name>`), blank suffix ⇒ omitted; recycle keys by full path so a prefix/suffix edit = rename (old unmount + new mount); duplicate FULL path → `device_mount_conflict` | Accepted (operator request 2026-06-18) |
| 0064 | Auto-prime NVENC to close the hybrid-laptop first-session gap — on RTX-4070-Laptop/CUDA-12, the first in-process `NvEncOpenEncodeSessionEx` fails (`NV_ENC_ERR_INVALID_VERSION`, CUDA ctx creates fine) unless a full in-host detection pass has run; cached-map startup fast-path skips it. `NvencPrimer` (Source, IHostedService) runs `DetectionMode.Reprobe` (proven primer) **proactively** (first CatalogUpdated + nv* config change) and **reactively** via `IEncoderRecoveryHook` (MediaCore bus-watch classifies the nvenc session-open error → re-prime → self-heal on reconnect); busy-retry + `_primed`/`_priming` guards; external probe process does NOT prime (only in-host). Adds `wasapi2`/`nvenc`/`cuda` to default GST_DEBUG | Accepted (operator-reproduced + harness-verified 2026-06-20) |
| 0065 | Single state WebSocket for Source admin (`/api/state/ws`) — replaces `GET /api/runtime/status/ws` + `GET /api/capture/feed/ws` + all REST reads + the per-device levels poll; `StateFeedBroadcaster` sends a full `StateSnapshot` on every (re)connect and targeted per-domain pushes on change; device levels streamed per-connection gated by `subscribe-levels`; `VirtualDevice.Id` (`dev-`+4hex) added as stable server-authoritative edit-target identity (not in mount path, nullable for legacy compat); REST GETs retained for Receiver + integration tests | Proposed |
| 0066 | Per-machine data namespace — `Source.Host` nests `data/<MachineGuid>/{source.config.json, hardware-map.json, logs/}` (`MachineIdentity` reads `HKLM\…\Cryptography\MachineGuid`, falls back to machine name). Copying the bundle to another machine lands on a different path → host first-runs (re-detects hardware, seeds fresh config) instead of trusting a foreign hardware map whose encoder elements don't match this GPU. Opt-out `RIZOCAST_DISABLE_DATA_NAMESPACE=1` (used by integration tests). Source-only (no codec map on Receiver) | Accepted (operator design 2026-06-21) |
| 0067 | AMD AMF hardware video encoders (`amfh264enc`/`amfav1enc`) — bundle `gstamfcodec.dll` only; AMF runtime `amfrt64.dll` ships with the Adrenalin driver (driver-provisioned, NO CUDA-style redist — contrast ADR-0049). Wired symmetric to `nv*/qsv*/mf*`: probe inventory + `amf`-prefix hardware-risky (ADR-0048 child) + `OwningHardwarePlugin`→`amfcodec` (hardware_unsupported covers no-GPU/driver + pre-RDNA3) + vendor hint `amd` + `CanonicalEncoders` (AV1 nv→qsv→amf→rav1e, H.264 nv→qsv→mf→amf→x264). Audio unaffected (AMF video-only). HEVC out of scope | Proposed (positive host-smoke deferred — no AMD GPU; negative path verified) |
| 0068 | Per-device audio output sample rate (amends 0051/0053/0057 (f)) — splits the encoder OUTPUT rate from the constant 48 kHz WORKING rate. New `DeviceAudioSettings.SampleRate` (UI preset dropdown 8000–48000); `DeviceLaunchBuilder.AppendEncoderFeed` turns the existing `audioresample` into a real 48 kHz→output stage via a caps filter, OMITTED at 48000 (no overhead, launch string unchanged). Working rate stays 48 kHz (shared zero-copy fan-out + interleave concatenation need one uniform rate). Opus FORCED to 48000 in the builder (`EffectiveAudioOutputRate`) — UI also locks the control + info icon (RTP/CMAF clock fixed, ADR-0051). No save-validation (ADR-0010) | Accepted (operator request 2026-06-22) |
| 0069 | Per-source + catalog-device RAW MJPEG preview (amends 0057 (d)) — re-adds the per-source picture 0057 deleted, additive to the device-scoped PROCESSED preview. `GET /api/sources/{id}/preview` synthesises an ephemeral single-cell `VirtualDevice` → reuses `DevicePreviewHost` → rides the shared `RawFanout` (works on idle AND already-mounted sources; no second hardware open, no RTSP rejection). `GET /api/capture/preview?deviceId=` previews a catalog device NOT yet pooled via a standalone `CatalogPreviewHost` (`CaptureSourceFactory.CreateVideo`→jpegenc, no refcount; local-capture only; device-busy if already a live source). Shared `MjpegPreview` writer + one `PreviewImage` client; startup-failure reason probed via `fetch` and shown in the dialog. UI: Preview buttons on Sources video rows + Hardware video devices | Accepted (operator request 2026-06-22) |
| 0071 | RTSP basic-auth on the Source's published mounts — ONE per-server credential pair (single `GstRTSPAuth`, not per-mount/per-device); plaintext password in `source.config.json` (parity with `TlsConfig.Password`, ADR-0010; redaction in logs only); third-party clients (`rtsp://user:pass@host/...`) supported. Matrix {none → no auth; TLS-only → cert + anonymous default token; basic → `make_basic`/`add_basic` token role `rizocast-user`, NO default token → 401; basic+TLS → cert + basic, no anonymous}; per-factory grant of the active role. Fail-fast `auth_credentials_missing` (empty user/pass at bind); removes `auth_not_supported`/`EnsureAuthSupported`. Receiver sets `rtspsrc` `user-id`/`user-pw` element props (never in URL). Orthogonal to TLS (ADR-0037, NOT superseded) — works over plaintext or RTSPS; HTTP `auth.mode` stays disabled | Accepted (gate pending — operator host-smoke) |
| 0070 | Device id carries the STABLE hardware handle, not a positional sort index — fixes config breaking on Reprobe/rebuild. Enumerator builds id `<driver>:<channel>:<handle>`: mediafoundation→`device.path`, wasapi2→concrete endpoint id (`device.actual-id`→`device.id`), asio→`device.id`; directshow/decklink keep numeric slot (no stable string handle). `CaptureSourceFactory` resolves the handle DIRECTLY as the element's targeting property — self-contained, no catalog lookup (dropped `ICaptureCatalogReader` dep). `ParseDeviceId` takes handle verbatim (mf paths contain `:`). wasapi2 default-follow dropped (binds the endpoint frozen at add). `HardwareMapSnapshot.CurrentSchema`=3 invalidates old positional maps; existing configs re-add once (greenfield). Known limitation: ds/dlb stay positional | Accepted (operator request 2026-06-22) |
