# Receiver WebClient UX (Phase 2)

> Tier 2 reference for `clients/WebClient/` — the React 19 + Vite 8 SPA that
> ships under `src/Receiver.Host/wwwroot/`. Distinct from
> [`source-admin.md`](source-admin.md), which documents the Source-side admin UI.

## Surface scope

WebClient is the **operator-facing browser surface** for the whole RizoCast
system (CLAUDE.md §Architectural invariants — "Browser-facing surface only
on Receiver"). It is the only browser surface that talks to a live media plane;
SourceAdminClient never plays media, only configures Source-side capture.

The WebClient is served by `Receiver.Host` at `http://127.0.0.1:5080/`
(loopback only; `https` when the Secure transport toggle is on — Phase 7 W7.6,
see §Settings, [ADR-0055](../adr/0055-unified-secure-mode-receiver-toggle-and-sourcelink-redesign.md)).
Static-file MIME for
LL-DASH artefacts (`.mpd` → `application/dash+xml`, `.m4s` → `video/mp4`) is
registered in `Receiver.Host/Program.cs` via `FileExtensionContentTypeProvider`
(W2.5 E0 — without this dash.js sees HTML for MPD fetches and aborts).

## Tab structure

| Path           | Purpose                                                                  | Verbs used                                        |
| -------------- | ------------------------------------------------------------------------ | ------------------------------------------------- |
| `/`            | **Playback** — live LL-DASH via dash.js v5 + multi-track Web Audio mixer | `GET /api/live`, runtime WS                       |
| `/source`      | **Source** — read-only mirror of Source config + hardware + runtime      | `GET /api/source/{config,capture/catalog,runtime/status}` |
| `/recordings`  | **Recordings** — file list under `wwwroot/recordings/`                   | `GET /api/recordings`                             |
| `/settings`    | **Settings** — Receiver config editor                                    | `GET /api/config`, `PUT /api/config`              |

### Settings — how changes apply

**Save (`PUT /api/config`) updates the live config in-memory** (`ReceiverConfigStore`
overwrites `_current` + fires `ConfigChanged`) and writes `receiver.config.json` —
**no host restart needed**. How a saved change takes effect depends on the field:

- **Media-plane fields** (`recording.*`, `dash.*` incl. `segmentDurationMs` / `liveDelayMs`,
  `source.*`) are read by the orchestrator's `StartAsync` from `ConfigStore.Current` on each
  start. They apply on the **next runtime stop → start** (toggle recording off/on) — the
  running pipeline is not hot-rebuilt. No `Receiver.Host` process restart.
- **Boot-only fields** — `listener.bindAddress` / `listener.port` (Kestrel binds once) and the
  `tls` block (read once at startup, ADR-0037) — require a **`Receiver.Host` restart**. The
  Settings UI shows a persistent banner for both.

> Edit settings through the **Settings UI**, not by hand-editing `receiver.config.json` while
> the host runs: a direct file edit bypasses `PUT`, so `_current` stays stale until the next
> boot (the only case that forces a host restart for an otherwise hot-applicable field).

Unknown routes redirect to `/` (operator-friendly: old bookmarks survive a
route rename). The persistent `<Header>` carries the runtime badge (driven by
the `/api/runtime/status/ws` envelope `{ "type": "receiver-runtime-status",
"data": ReceiverRuntimeStatus }`) plus nav links.

The tab list lives in `src/nav.ts` (`NAV_ITEMS`) as the single source for both the
`<Header>` nav render and the browser-tab title: `App` calls the shared
`useDocumentTitle` (`clients/shared/useDocumentTitle.ts`) with
`titleForPath(pathname)`, so the tab title reads `RizoCast Receiver - <Section>`
(e.g. `RizoCast Receiver - Playback`). SourceAdminClient mirrors this with its own
`src/nav.ts` → `RizoCast Source - <Section>`.

## Theme system & palette

The WebClient shares the **dual-theme "broadcast-studio instrument" design system**
with SourceAdminClient (ported 2026-06-06, plan `snappy-mixing-dolphin`). Both
surfaces consume one token source so they read as a single product:

- **Tokens** — `clients/shared/tokens.css` (single source of truth), `@import`ed at
  the top of `clients/WebClient/src/index.css`. Two palettes selected by the
  `data-theme` attribute on `<html>`: **dark** (charcoal bg, accent sky-400
  `#38bdf8`) and **light** (white bg, accent violet-600 `#7c3aed`). Editing token
  values here changes both surfaces — see the spec
  [`docs/superpowers/specs/2026-06-05-theme-system-source-admin-design.md`](../superpowers/specs/2026-06-05-theme-system-source-admin-design.md).
- **Theme selection** — an inline FOUC script in `index.html` applies the stored
  choice (`localStorage` key `rzc-theme`) or the OS preference before first paint;
  `clients/shared/ThemeProvider.tsx` toggles it at runtime. The ☀️/🌙 button lives
  in the header right slot (`.app-header__actions`). The key is shared with the
  Source admin surface.
- **Fonts** — Syne (nav/headings/legends, uppercase + letter-spacing), DM Sans
  (body), JetBrains Mono (readouts/ids/latency), loaded via Google Fonts in
  `index.html`.

Runtime state colours (LED-dot badges, `.badge--*`):

| State          | CSS class               | Colour token        |
| -------------- | ----------------------- | ------------------- |
| `idle`         | `badge--idle`           | `--idle` (grey)     |
| `starting` / `stopping` | `badge--transient` | `--transient` (indigo) |
| `running`      | `badge--running`        | `--running` (green) |
| `failed`       | `badge--failed`         | `--failed` (red) |
| `reconnecting` (WS) | `badge--reconnecting` | `--reconnecting` (orange) |

The header is **navigation-only** — runtime Start/Stop lives on the Playback tab,
not the header. The Playback page frames the dash.js `<video>` in an instrument
**viewport** (`.player-viewport`) with a monospaced status readout strip below
(`.player-status`: runtime state LED · DASH branch state · recording state · live
latency). Changing a token without updating `tokens.css` (the shared source) is a
docs-sync bug per CLAUDE.md §Doc maintenance protocol.

**Playback transport semantics.** `▶ Play` starts **local** dash.js watching of
the already-running stream (pause via the `<video>`'s own controls; switching tabs
unmounts the player but leaves the runtime up). `■ Stop` is a **full runtime stop**
— it `POST /api/runtime/stop` (Stopping walk: stop-branches → teardown-rtsp →
Idle), disconnecting RTSP, finalizing the recording, and stopping LL-DASH; it is
not a playback-only stop. Stop is reachable whenever the runtime is `running`
(while watching or not), and shares the mutation + `handleStopError` with
`RuntimeControls` so both Stop surfaces behave identically. While the stop is in
flight the controls collapse to a disabled `Stopping…`, then the page swaps to the
`RuntimeNotRunning` placeholder as the WS state leaves `running`. Start (idle →
running) is driven from that placeholder (`RuntimeControls`).

## Playback page invariants

- **Classic-live MPD, client-pinned latency (2026-06-21, [ADR-0062](../adr/0062-chunk-mode-1-default-and-classic-live-mpd.md)).**
  The MPD is classic-live (`SegmentTemplate@duration`, NO `availabilityTimeOffset`),
  so dash.js never enters low-latency mode and IGNORES MPD latency hints
  (`suggestedPresentationDelay` / `ServiceDescription/Latency`) — DASH-IF LL docs
  require ATO; dash.js #3649 applies ServiceDescription too late; explicit client
  `liveDelay` wins by spec. The `MpdWriter` therefore **no longer emits** those
  attributes. `streaming.lowLatencyEnabled` is deprecated in v5; do not set it.
- **Live-edge latency is pinned client-side from `DashConfig.LiveDelayMs`.** The
  client sets `delay: { liveDelay: <LiveDelayMs/1000>, useSuggestedPresentationDelay: false }`
  in `buildDashSettings` (`PlaybackPage` primary + `AudioMixer` sub-players) — read
  via `GET /api/config`, so the operator's "Live latency target" knob (Settings)
  reaches the player directly. `liveCatchup`: `enabled` (load-bearing for live-edge
  playback — disabling stalls + reloads the player), `maxDrift = 0.5 s` (seek-to-live
  recovery for stuck players), `playbackRate` ±10 % (`min:-0.1, max:0.1`),
  `mode` default. `abr.throughput` defaults (no LL MOOF_PARSING since the stream is
  not LL-signalled).
- **`crossOrigin="anonymous"`** on `<video>` is mandatory for the Web Audio
  mixer (E3) — without it `AudioContext.createMediaElementSource` taints
  output to silence. Receiver serves DASH same-origin so CORS preflight does
  not actually fire; the attribute is a browser-side flag only.
- **Gesture-gated start.** `player.initialize(videoEl, mpdUrl, true)` is
  called inside the ▶ Play click handler, so dash.js's internal `play()` runs
  within the user-gesture task context and Chrome's autoplay policy permits an
  unmuted start immediately. No `muted`-then-unmute juggling (the canonical
  dash.js reference-player pattern). The shared `AudioContext` for the mixer is
  lazily created under the same click.
- **Re-bind on preset switch** (Phase 2 gate item 6). The `/api/live` query
  key includes `runtime.dash.lastSegmentAt`; when the operator switches Source
  from H.264+AAC to AV1+Opus (or vice versa) and `runtime/restart` cycles, the
  query refetches, a new `mpd` URL arrives, and the useEffect tears down and
  rebuilds the MediaPlayer — no manual reload.

## Audio mixer (multi-track) invariants

- **Mixer shape is MPD-derived — a media-plane fact** (ADR-0057 (i),
  ADR-0043; CLAUDE.md §Control vs media plane). PlaybackPage derives
  `audioChannelCounts: number[]` — one entry per audio AdaptationSet, in MPD
  order — from dash.js `getTracksFor('audio')` once the primary player fires
  `STREAM_INITIALIZED`. Each entry decodes the AdaptationSet's
  `AudioChannelConfiguration` descriptor (`urn:mpeg:dash:23003:3:…:2011`,
  ISO/IEC 23003-3 Table 68 channelConfigurationIndex: 1..6 = literal count,
  7 = 8 ch; missing/unparsable → 2). No `AudioLayout`, no Source config, no
  Receiver sidecar feeds this — the MPD is the only source.
- **Mount condition:** `audioChannelCounts !== null && (tracks > 1 ||
  channels[0] > 1)`. A single mono track bypasses the mixer (nothing to
  control — primary `<video>` plays it directly); a single stereo/multichannel
  track now MOUNTS it for per-channel control (changed vs the old
  `AudioLayout` N=1 short-circuit, which skipped the mixer for all
  single-track shapes). `null` = shape not derived yet → no mixer chrome.
- **Channel counts may differ per track.** E.g. `[4, 2]` — a 4-channel track 0
  plus a stereo track 1 — yields a 4-fader strip and a 2-fader strip. The
  Web Audio graph (splitter/gain/merger) is sized per track from
  `channelCounts[t]`, keyed on the joined shape string so identical
  re-derivations never rebuild it.
- **Tracks 1..N-1** each get a hidden `<audio>` element + dedicated dash.js
  sub-player pinned to its AdaptationSet, then `ChannelSplitter` →
  per-channel `Gain` → `ChannelMerger` → `AudioContext.destination`. Track 0
  stays on the primary `<video>` (via the page-cached
  `MediaElementAudioSourceNode`).
- **Default: only track 0 / channel 0 enabled** (gain 1); every other channel
  starts disabled (effective gain 0). Operator opts channels in via the
  faders — avoids blasting every track/channel simultaneously on first attach.
- **One gesture unlock.** The shared `AudioContext` is created in the ▶ Play
  click handler; the mixer calls `resume()` when (re)building its graph.
  Subsequent fader edits inherit the unlock.
- **Many tracks is operator-discretion.** Multiple dash.js sub-players +
  Web Audio may stress consumer hardware; baseline validation covered small
  shapes. Revisit if heavy Views become common.

## Recordings page invariants

- **`finalizedAt === null`** marks the active recording (filesink still has
  the file handle open). Active row gets `.active` CSS class with green tint.
- **`sizeBytes` for the active row is hidden.** On Windows, `FileInfo.Length`
  reads cached directory metadata — it stays at `0` for the open file until
  filesink closes the handle (master-tracker.md Phase 2 ledger 2026-05-18
  "FIX#2"). UI shows an em-dash instead of a stale zero.
- **Download links** appear only on finalized rows. Windows holds an exclusive
  write lock on the active file; browser fetch would 423 anyway.
- **Polling cadence**: 5 s while `runtime.recording.state === 'running'`,
  off otherwise.

## Settings page invariants

- **No client-side validation** (ADR-0010). react-hook-form drives state
  plumbing; server preflight at `runtime/start` is the validation gate.
- **409 `config_write_locked`** → warning toast "Cannot save while runtime is
  active". Mirrors Source's behaviour during `starting`/`running`/`stopping`.
- **Listener / Auth read-only.** Port changes require a host restart; auth is a
  Phase 2 placeholder. Operator edits via on-disk `receiver.config.json` +
  restart for those fields.
- **Secure transport (TLS) toggle** — Phase 7 W7.6
  ([ADR-0055](../adr/0055-unified-secure-mode-receiver-toggle-and-sourcelink-redesign.md)
  extends [ADR-0054](../adr/0054-https-toggle-admin-app-generated-self-signed-cert.md)).
  Same `Enable HTTPS / WSS` toggle the SourceAdminClient ships (W7.5,
  [source-admin.md §6](source-admin.md)). **Unified secure-mode**: ON ⇒ the
  Receiver serves the WebClient + Receiver API over `https` and the runtime-status
  WS over `wss` on `:5080`, AND connects to Source over `https`/`rtsps`. OFF ⇒
  plaintext `http`/`ws` + `http`/`rtsp` upstream (`tls: null`). One toggle =
  secure everything on the host + upstream — there is no separate "TLS for the
  Source link" switch. ON assumes Source is likewise TLS; a mismatch surfaces
  loudly as `source_unreachable` (fail-fast, no silent downgrade).
  - **Automatic (default)** — flipping ON dials `POST /api/tls/provision`
    ([api.md §TLS — Receiver](../api.md#tls--receiver)); the host generates its
    OWN password-less self-signed PEM cert (SAN = `localhost` + loopback +
    `listener.bindAddress`). The returned `TlsConfig` lands in form state and
    persists on the ordinary config save (the toggle persists nothing itself).
    Readonly **Generated certificate path** + **Regenerate** button.
  - **Advanced (`Provide my own certificate`)** — operator-provided cert
    (`certKind` PFX/PEM + paths + `password`), ADR-0037. Cert-mode
    (auto/advanced) is local UI state, not persisted; the resulting `TlsConfig`
    is.
  - **Boot-only.** Save alone does not switch transport — persistent warning
    "After saving, restart **Receiver.Host** for HTTPS / WSS to take effect"
    (Kestrel finalises its TLS endpoint at `WebApplication.Build`, ADR-0037).
- **Source link form** — structured `host` + advanced `apiPort` / `rtspPort` /
  `mountPoint` + RTSP `credentials`, NOT hand-typed URLs (ADR-0055). **No scheme
  field**: the effective API/RTSP URLs (`{http|https}://host:apiPort`,
  `{rtsp|rtsps}://host:rtspPort{mountPoint}`) are built at the host from the
  secure-mode toggle above. Editing host/ports hot-reloads the proxy without a
  restart; the scheme change does require a restart (it rides the TLS toggle).
- **Form re-seeds via remount.** `SettingsPage` outer component gates on
  `useReceiverConfig().data` being defined and passes the resolved config as
  a prop to the inner `SettingsForm` — this collapses TypeScript's
  `defaultValues: undefined` issue under `exactOptionalPropertyTypes: true`
  AND avoids the Phase 1a H3 race (only one upstream query, no resolver race).

## Source mirror page invariants

- **All data via Receiver proxy.** WebClient never calls Source's `:5444`
  directly — browser-facing surface invariant.
- **`source_unreachable` → banner, not toast.** Sustained state, not a
  transient failure. Banner persists; UI still tries the next polling tick
  (queries have `retry: false` to avoid amplifying latency).
- **"Open Source admin →" link** opens `http://127.0.0.1:5444/admin/` in a
  new tab — that's where operator edits Source config (this page is
  read-only).

## Build / dev

```pwsh
# One-time install
cd clients\WebClient
npm install

# Development (Vite dev server on :5173, proxies API/WS/DASH to :5080)
npm run dev

# Production bundle → src/Receiver.Host/wwwroot/
npm run build
```

`vite.config.ts` `emptyOutDir: true` wipes top-level Vite-managed entries in
`wwwroot/` on build; runtime-created subdirs (`/dash/`, `/recordings/`) are
created by `Program.cs` BEFORE the host services start, so they survive a
Vite build cycle as long as they aren't checked into source (they're not —
`.gitignore` covers `wwwroot/` artifacts).

## See also

- [`api.md`](../api.md) §Receiver — endpoint shapes.
- [`contracts.md`](../contracts.md) §Receiver — DTO shapes.
- [`runtime-states.md`](../runtime-states.md) §Receiver — state machine.
- [ADR-0002](../adr/0002-ll-dash-as-only-browser-transport.md) — LL-DASH single browser transport.
- [ADR-0009](../adr/0009-audio-layout-enum-with-cyclic-fill.md) — AudioLayout NxC + cyclic fill.
- [ADR-0010](../adr/0010-no-config-validation-trust-operator.md) — no config validation.
- [ADR-0025](../adr/0025-cmafmux-with-managed-mpd-writer.md) — `cmafmux` + managed `MpdWriter`.
- [ADR-0029](../adr/0029-ll-dash-setpoint-tuning.md) — LL-DASH setpoint tuning (`liveDelay`/catchup).
- [ADR-0030](../adr/0030-dash-per-session-sharded-storage.md) — per-session sharded DASH storage.
- [ADR-0037](../adr/0037-tls-for-http-ws-rtsp-surfaces.md) — TLS for HTTP/WS/RTSP surfaces.
- [ADR-0055](../adr/0055-unified-secure-mode-receiver-toggle-and-sourcelink-redesign.md) — unified secure-mode toggle + SourceLink redesign.
- [`source-admin.md`](source-admin.md) — sibling Source-side admin UI.
