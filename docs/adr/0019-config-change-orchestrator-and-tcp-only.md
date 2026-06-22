# 0019. Single config-change orchestrator + TCP-only RTSP transport

- Date: 2026-05-15
- Status: Accepted
- Related: [ADR-0011](0011-shared-source-capture-refcount.md) (shared-capture lifecycle), [ADR-0015](0015-branch-gating-via-inter-elements.md) (inter-element fan-out), [ADR-0016](0016-gst-rtsp-server-via-pinvoke.md) (P/Invoke surface), [ADR-0018](0018-capture-format-nullable-and-auto-seed.md) (auto-seeder fires ConfigChanged), [runtime-states.md](../runtime-states.md).

## Context

Once `SourceConfigStore.ConfigChanged` was added (so the auto-seeder could trigger RTSP
factory mount on first-run completion, see ADR-0018), the host needed a policy for what
to do when the operator subsequently changes settings via `PUT /api/config` while a
session is running. Three behaviours are in scope:

1. **RTSP factory recycle** — the `gst_parse_launch` template baked into the media
   factory pins specific element names + caps. Encoder change ⇒ new launch string ⇒
   new factory.
2. **Producer pipeline recycle** — the capture-side pipeline (mfvideosrc / wasapi2src
   chain) holds the physical device. Capture device change, format change, audio layout
   change, or test-mode toggle ⇒ pipeline rebuilds against the new selection.
3. **In-flight RTSP client lifecycle** — VLC etc. holding a TCP session through the
   change need to be told the old media is gone, not left dangling on a now-defunct
   pipeline.

Initial implementation had two independent subscribers reacting to `ConfigChanged`:

- `RtspServerHost.OnConfigChanged` recycled factory + server.
- `CaptureLifecycle.OnConfigChanged` diff-compared the capture-affecting subset of the
  config against a cached `CaptureSignature` and force-closed the producer if the
  capture-subset changed.

Two race-prone async paths (GLib idle dispatch for the server side, Task.Run for the
capture side), independent diff logic, and operator complaints about lingering side
effects:

- **A/V drift after device switch.** `intervideosrc do-timestamp=true` /
  `interaudiosrc do-timestamp=true` were rewriting producer-side timestamps with the
  consumer's local clock-of-arrival. Bluetooth HFP audio and 1080p USB video both have
  irregular receive cadence; rewritten PTS lost the producer's capture-time anchor,
  and RTP timestamps reflected jitter rather than capture order. VLC's A/V sync
  diverged within 5–10 s of viewing.
- **Hung VLC sessions after recycle.** Disposing the factory + server didn't close
  existing client TCP connections. VLC sat on a session whose media had been torn down,
  display froze on the last frame, time bar kept running, no error visible.
- **15-second grace timer holding hardware on after VLC's auto-reconnect.** VLC's
  client-side auto-reconnect would briefly open hardware after a config-change kick
  (DESCRIBE+SETUP succeeded), then close immediately when VLC realised something was
  wrong. The 15-s grace then held the producer alive for the remaining ~14.6 s of idle
  before closing — operator observed "the camera briefly went live without my asking,
  then closed itself."

Alternatives considered for orchestration:

1. **Keep dual subscribers, just fix the bugs.** Tractable but the two-subscriber model
   is genuinely harder to reason about than one orchestrator, and the diff-compare
   logic in CaptureLifecycle added complexity for marginal CPU saving.
2. **Move orchestration into a third dedicated service.** Cleaner separation but
   introduces a service whose only job is to call two other services in order. Net
   complexity wash.
3. **Single orchestrator in RtspServerHost; lifecycle exposes RecycleAsync but doesn't
   subscribe itself.** Accepted. RtspServerHost already has a `_lifecycle` dependency
   (for `OnClientConnected.AcquireAsync`), so the wiring is local.

Alternatives considered for transport:

1. **Default (UDP + UDP_MCAST + TCP).** gst-rtsp-server advertises all three in SDP;
   client picks. UDP is fine for loopback but adds two extra socket pairs (RTP+RTCP per
   stream) that Windows ephemeral-port exhaustion + firewall can interfere with.
2. **TCP-only.** RTP/RTCP interleaves over the existing RTSP TCP connection. No
   separate sockets, no firewall surprises, packet ordering via TCP. Trade-off: a slow
   client back-pressures the server send queue — acceptable for Phase 1b's loopback
   topology. Accepted.

## Decision

### Single config-change orchestrator

`RtspServerHost.OnConfigChanged` is the sole subscriber to
`ICaptureConfigReader.ConfigChanged`. Per event it stages two parallel teardown/rebuild
flows:

| Context | Work |
| --- | --- |
| **GLib main-loop thread** (via `GLib.Idle.Add`) | `DetachAndTearDown`: detach server's GSource, kick every tracked RTSP client via `gst_rtsp_client_close`, dispose mount points, dispose server. `BindAndAttach`: build fresh server with the new config (new launch string mounted if runnable). |
| **Threadpool** (via `Task.Run`) | `_lifecycle.RecycleAsync()`: cancel any pending grace timer, call `_pipelineHost.CloseAsync()` (disposes preview branch, level collector, producer pipeline → NULL), clear consumer bookkeeping. |

`CaptureLifecycle` no longer subscribes to `ConfigChanged`. It exposes
`Task RecycleAsync()` and trusts the orchestrator to call it. `CaptureSignature` diff
logic is removed — full recycle on any config save, regardless of which field changed.
The operator-facing contract: "save settings → everything restarts → next preview poll
or RTSP connect reopens hardware with new selection."

### Why "always full recycle"

Save writes are gated by `SourceConfigStore.WriteAsync`'s `ConfigWriteLockedException`
when runtime state is `starting`/`running`/`stopping`. By the time a write succeeds, the
runtime is in `idle` or `failed` — there are no live RTSP sessions to disrupt by design
(once the runtime state machine in Phase 1b W1b4 T1 enforces this). Until W1b4 T1 lands
the gate is permissive, but the recycle policy still works: in-flight VLC sessions get
explicit `gst_rtsp_client_close`, which sends a final RTSP response and severs TCP.
Operator-visible behaviour: client disconnects cleanly.

The cost of a full recycle on (say) a `listener.port` change that doesn't actually need
factory or producer reset is one wasted teardown/rebuild cycle. Acceptable for the
clarity gain.

### Explicit RTSP client kick

`DetachAndTearDown` iterates `_clients` (the dict populated by `OnClientConnected`) and
calls `gst_rtsp_client_close(clientPtr)` on each tracked pointer BEFORE disposing the
server. Without this, disposing the server alone leaves clients stranded — their TCP
connection persists, their session's media gets torn down out from under them, and the
operator observes "video freezes on the last frame, time bar keeps running until I
manually reconnect." `gst_rtsp_client_close` sends a final response + closes the TCP
socket; the client sees a clean disconnect and (in VLC's case) the client-side
auto-reconnect kicks in.

The new P/Invoke entry is added to `GstRtspServerInterop` per ADR-0016's "minimal
P/Invoke" policy.

### TCP-only transport

`RtspServerHost.TryMountFactory` calls
`factory.SetProtocols(GstRtspLowerTrans.Tcp)` immediately after `SetShared(true)`. The
underlying entry is the new `gst_rtsp_media_factory_set_protocols` P/Invoke. Default in
gst-rtsp-server is `Udp | UdpMulticast | Tcp`; we restrict to `Tcp` only.

Behavioural consequences:

- SDP no longer advertises UDP transports. Clients negotiate to interleaved-TCP only.
- RTP + RTCP travel inside the existing RTSP TCP connection (interleaved channels per
  RFC 2326 §10.12).
- No separate ephemeral UDP sockets for RTP/RTCP per stream. With pay0 + pay1 this saves
  4 sockets per session.
- Packet ordering and loss recovery handled by TCP. The receiver doesn't need a jitter
  buffer for re-ordering — just buffer-for-latency.
- VLC + ffplay + dash.js (Receiver Phase 2) all support TCP-interleaved transport
  natively; no client-side reconfiguration needed.

### Drop `do-timestamp=true` on consumer-side inter sources

`RtspLaunchBuilder` no longer emits `do-timestamp=true` on `intervideosrc` /
`interaudiosrc`. Producer-side `mfvideosrc` / `wasapi2src` already stamp PTS with their
capture-time clock; `gst-plugins-bad`'s inter elements preserve PTS via `gst_buffer_copy`
through the channel; consumer-side `do-timestamp=true` would overwrite those stamps with
the consumer's clock-of-arrival, leaking BT-HFP and USB jitter into the RTP timestamp
stream. Removing it lets the producer's capture-time PTS propagate end-to-end so VLC's
A/V sync logic operates on a single coherent clock.

### Producer state-change timeouts bumped

`CapturePipelineHost.ProducerStateChangeTimeout` raised from 5 s to 15 s.
`ProducerFirstBufferTimeout` raised from 2 s to 5 s. Reason: mid-session capture-device
swap with USB webcam swap + Bluetooth HFP audio codec switch reliably exceeded the 5-s
budget (Lenovo FHD Webcam needed ~6 s for PAUSED→PLAYING because both the previous
camera's USB bandwidth allocation hadn't fully released and the BT-headset audio
endpoint needed its codec switch from A2DP playback to HFP capture). 15 s gives
realistic headroom for typical USB + BT combos while still surfacing genuinely-stuck
hardware as a timeout.

### Grace timer stays at 15 s

`CaptureLifecycle.GraceDuration` stays at 15 s per ADR-0011. The "ghost VLC reconnect
keeps hardware on" pattern is mitigated by `gst_rtsp_client_close` cleanly severing
in-flight sessions — VLC's auto-reconnect attempts are now distinct sessions that
proceed through the normal acquire/release path, and the grace window applies the same
way it does to any operator-driven disconnect.

## Consequences

- `CaptureLifecycle` ctor no longer takes `ICaptureConfigReader`; the
  `CaptureSignature` record struct is deleted; the `OnConfigChanged` handler is deleted.
  Net code reduction in the lifecycle.
- `RtspServerHost.OnConfigChanged` is the single contractual entry point for
  "configuration changed at runtime". It runs unconditionally on every save, never
  diffs. Documentation pointing at "if the capture subset changes the lifecycle handles
  it" is superseded by this ADR.
- `gst_rtsp_client_close` and `gst_rtsp_media_factory_set_protocols` are new entries on
  the P/Invoke surface (still well within ADR-0016's "minimal" policy).
- The RTSP factory's `SetEnableRtcp(true)` call is removed — it duplicated the default.
  Future code that needs to flip RTCP off (or wire other factory properties) has
  precedent for adding back via the SafeHandle.
- A/V sync is anchored on the producer's capture-time clock end-to-end. Operator
  reports of "audio drifts behind video by ~1 s after 30 s of viewing" should no longer
  reproduce.
- Loopback RTSP sessions consume one TCP connection per VLC instance instead of one
  TCP + four UDP sockets. Helpful when the host's ephemeral port range is constrained.
- Phase 2 Receiver-side ingest (`rtspsrc location=rtsp://127.0.0.1:8554/live`) needs to
  request TCP transport explicitly (it defaults to UDP first then falls back to TCP) —
  `rtspsrc protocols=tcp` or equivalent. Documented when Phase 2 lands.

## Open considerations

- **Operator-driven runtime config change while a session is genuinely critical.** Per
  Phase 1b architecture this is an `idle`-state operation; runtime state machine
  (W1b4 T1) will enforce that. If a future requirement makes runtime config edits a
  legitimate scenario, the orchestrator's "always full recycle" policy needs revisiting
  — either grace-cancel-and-resume the active session, or queue the config change for
  after the runtime returns to idle. Not in scope for Phase 1b.
- **Producer state-change timeout 15 s is hardware-class dependent.** Different combos
  (e.g. ASIO + DeckLink SDI) may need different values. Hard-coded for now; a future
  ADR could parameterise via config if a real operator hits the ceiling.
- **TCP-only restricts multicast.** Phase 2 considered LL-DASH for browser delivery
  (ADR-0002), so multicast RTSP isn't on any roadmap. Restated here to make the loss
  explicit.

## См. также

- `RizoCast.MediaCore.Source/Rtsp/RtspServerHost.cs` — `OnConfigChanged`,
  `DetachAndTearDown`, `BindAndAttach`, `TryMountFactory` (calls `SetProtocols`).
- `RizoCast.MediaCore.Source/Rtsp/Native/GstRtspServerInterop.cs` — new entries
  `RtspClientClose`, `RtspMediaFactorySetProtocols`, `GstRtspLowerTrans` enum.
- `RizoCast.MediaCore.Source/Rtsp/RtspLaunchBuilder.cs` — `do-timestamp=true` removed.
- `RizoCast.MediaCore.Source/Pipeline/CapturePipelineHost.cs` —
  `ProducerStateChangeTimeout = 15 s`, `ProducerFirstBufferTimeout = 5 s`.
- `RizoCast.MediaCore.Source/Lifecycle/CaptureLifecycle.cs` — exposes `RecycleAsync`,
  no longer subscribes to ConfigChanged.
- [runtime-states.md](../runtime-states.md) — invariants on config-change recycle.
