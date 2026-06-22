# Receiver ↔ device-mount ingest — Detailed Plan

> Authoritative how-to for the post-Phase-10 follow-on workstream «Receiver targets a `/devices/<name>` mount».
> Status and progress — in this phase log (closed phases — `CHANGELOG.md`).
> Execute via `rizocast-phase-implementation` (on top of superpowers:subagent-driven-development / executing-plans).
> Created: 2026-06-13. Design spec: [2026-06-13-receiver-device-mount-ingest-design.md](../superpowers/specs/2026-06-13-receiver-device-mount-ingest-design.md).

## Engineering charter

> Each block is executed as a Superpowers AI Engineer. Applicable rules are copied into the block header.
- **Resource efficiency.** This workstream does NOT touch the media plane (no GStreamer, no buffers). Resource discipline reduces to HTTP: typed proxy through the existing resilience pipeline (fail-fast, `MaxRetryAttempts=1`, ADR-0003), without new `HttpClient` instances — the DI-registered `SourceApiProxyClient` is reused.
- **Streaming correctness.** Audio shape is a MEDIA-PLANE fact, read ONLY from DASH MPD AdaptationSets via dash.js (`getTracksFor('audio')` + `AudioChannelConfiguration`), NEVER from Source config / device list / proxy (CLAUDE.md §Control vs media plane). The device list (`GET /api/source/devices`) is control plane (selection metadata: name/mount/runnable), not a source of media facts.
- **React performance.** The device picker and its auto-select effect must not cause a re-mount of the player/mixer. The picker is a controlled `<select>` via RHF `watch`+`setValue`; the query is a `staleTime`-cached `useQuery` with `retry:false` (Source may be unreachable). The auto-select effect is guarded on `mountPath !== current` to avoid looping on react-query's stable identity.
- **Commentary contract.** Every non-trivial condition (auto-select fill semantics, the `shouldDirty` choice, the control-vs-media-plane boundary, disabled-option for non-runnable) is commented with WHY + a reference to ADR-0044/0055/0057 or this plan (CLAUDE.md §Code commentary conventions).

## Assumptions / closed open questions

All design-spec OQs were closed with the operator 2026-06-13 (single-device-at-a-time; dropdown via proxied `/api/devices`; default mount = auto-fill first runnable; recording/DASH ingest unchanged). **Additionally — research findings of this plan (2026-06-13) that change scope relative to the spec:**

- **The W1 backend mostly ALREADY exists.** `DeviceListResponse`/`DeviceListEntry` are declared in [`src/RizoCast.Contracts/Source/SourcePoolApi.cs`](../../src/RizoCast.Contracts/Source/SourcePoolApi.cs) (with `MountPath`, `ComputedLayout`, `Runnable`, `MissingFields`) AND registered in [`RizoCastJsonContext`](../../src/RizoCast.Contracts/Json/RizoCastJsonContext.cs:37). Source `GET /api/devices` already serves them ([`src/RizoCast.Source/Api/DeviceEndpoints.cs:100-107`](../../src/RizoCast.Source/Api/DeviceEndpoints.cs)), passive (reads config, no runtime needed). ⇒ W1 in the spec («DeviceListResponse/DeviceListEntry registration») reduces to: **Receiver proxy route + typed client method (C#) + TS mirror + WebClient query hook**. No new C# DTOs.
- **W3 (AudioMixer per-track) is ALREADY implemented — verify-only (operator decision 2026-06-13).** [`PlaybackPage.tsx`](../../clients/WebClient/src/pages/Playback/PlaybackPage.tsx) derives per-track channel counts from the MPD (`channelCountFromAudioTrack` + `getTracksFor('audio')`, `STREAM_INITIALIZED`/`MANIFEST_LOADED` events); [`AudioMixer.tsx`](../../clients/WebClient/src/pages/Playback/AudioMixer.tsx) renders N audio tracks (sub-players via hidden `<audio>` + dash.js capabilities-filter/initial-track-selection + per-channel enable/gain + labels `Track N (C ch)` + A/V-sync). All with references to ADR-0057 (i)/ADR-0043 — built in Phase 10 W10.9 rework. The spec premise «AudioMixer does not yet visualize N tracks» is in fact incorrect. **There are no live VU meters (AnalyserNode) anywhere in the project — the operator confirmed that «levels» in the spec = the existing mixer, new VU meters are NOT needed.** ⇒ W3 = verification of the existing mixer against a multi-mic device-mount, without UI code.
- **Scope relative to the spec:** the spec has 4 waves (W1 backend+TS, W2 picker, W3 AudioMixer-impl, W4 gate). Actual scope: **W1 (proxy+TS+hook), W2 (picker+default), W3 (host-smoke + mixer-verify + docs/gate)** — the spec's W3 and W4 are merged because AudioMixer-impl disappeared. 3 waves.
- **The picker works while Source is idle.** `GET /api/devices` is passive ⇒ the dropdown populates even when the Source runtime is not running (the operator configures the mount before start). Source unreachable ⇒ `source_unreachable` (502); the picker shows the saved mount as the sole option + a hint, and does not lose the value.
- **Auto-fill = persisted by explicit Save.** Auto-select sets `shouldDirty:true` ONLY when the saved mount is empty/does not resolve → the save-bar highlights «unsaved changes» and the operator saves the resolved mount. If the saved mount is valid — the picker respects it and does not set dirty (no spurious save-bar on opening Settings).

## File structure

**Backend (C#):**
- `src/RizoCast.Receiver/Api/SourceProxyEndpoints.cs` — +route `GET /devices` + handler `GetDevices` (W1/A1).
- `src/RizoCast.Receiver/SourceProxy/SourceApiProxyClient.cs` — +method `GetDevicesAsync` (W1/A1).
- `src/RizoCast.Receiver/Config/ReceiverConfigDefaults.cs` — `MountPoint = "/live"` → `""` + XML-doc edit (W2/B1).
- _Not touched:_ `SourcePoolApi.cs`, `RizoCastJsonContext.cs` (DTO + registration already exist — verify only).

**Frontend (WebClient TS):**
- `clients/WebClient/src/api/contracts.ts` — +TS mirror `DeviceListEntry`/`DeviceListResponse`/`ViewLayoutToken` (W1/A2).
- `clients/WebClient/src/api/client.ts` — +`getSourceDevices` (W1/A2).
- `clients/WebClient/src/api/queries.ts` — +`QK.sourceDevices` + `useSourceDevices` hook (W1/A2).
- `clients/WebClient/src/pages/Settings/SettingsPage.tsx` — free-text mount input → device `<select>` + auto-select effect (W2/B2).
- _Not touched:_ `PlaybackPage.tsx`, `AudioMixer.tsx` (per-track already implemented — W3 verify only).

**Docs:**
- `docs/api.md` — +proxy-row `GET /api/source/devices` in the source-proxy table (W3/C1).
- `docs/contracts.md`, `CLAUDE.md`, `docs/master-tracker.md`, memory `receiver-cannot-ingest-device-mounts` — sync on close (W3/C1+gate).

---

## Wave W1: Receiver Source-proxy device discovery

**Acceptance:** `GET /api/source/devices` on a running Receiver proxies Source `GET /api/devices` and returns `DeviceListResponse` (`devices[].device.name` / `.mountPath` / `.runnable` / `.missingFields`); Source unreachable → 502 `source_unreachable`. `dotnet build` 0/0 + `npm run build` (tsc) 0/0. WebClient `useSourceDevices()` returns a typed list.
**Blocks:** A1 (C# proxy) ∥ A2 (WebClient TS) — independent (different languages/projects), dispatch in parallel.

### Block A1: Receiver proxy route + typed client method

- **Files:** Modify `src/RizoCast.Receiver/Api/SourceProxyEndpoints.cs` (route map ~line 43 + new handler next to `GetCatalog`); Modify `src/RizoCast.Receiver/SourceProxy/SourceApiProxyClient.cs` (new method next to `GetCatalogAsync` ~line 117).
- **Inputs:** `DeviceListResponse` in Contracts + `RizoCastJsonContext.Default.DeviceListResponse` (both already exist — verify before starting: `RizoCastJsonContext.cs:37`).
- **Engineering constraints:** typed marshalling end-to-end (re-serialize the DTO with the same source-gen ctx, not byte-passthrough); reuse the existing resilience pipeline (`GetTypedAsync`); failure-mapping identical to the neighboring GET handlers (502 on unreachable, ForwardStatus on 4xx); commentary — control-plane rationale.
- **Reference:**
  - In-repo authoritative pattern — `SourceProxyEndpoints.GetCatalog` ([`SourceProxyEndpoints.cs:102-117`](../../src/RizoCast.Receiver/Api/SourceProxyEndpoints.cs)) + `SourceApiProxyClient.GetCatalogAsync` ([`SourceApiProxyClient.cs:116-118`](../../src/RizoCast.Receiver/SourceProxy/SourceApiProxyClient.cs)). The new device-route is an exact copy of the catalog-route (both: passive GET, typed DTO, same failure-contract).
    ```csharp
    // existing GetCatalogAsync — the exact shape GetDevicesAsync mirrors:
    public Task<CaptureCatalog> GetCatalogAsync(CancellationToken cancellationToken) =>
        GetTypedAsync("api/capture/catalog", RizoCastJsonContext.Default.CaptureCatalog, cancellationToken);
    ```
    `GetTypedAsync` already encapsulates resilience + `NoteReachable` + network→`SourceUnreachableException` mapping; the new method only changes the URI + typeInfo.
- **Implementation steps:**
  1. In `SourceApiProxyClient.cs`, after `GetCatalogAsync` (~line 118), add:
     ```csharp
     /// <summary>
     /// GET Source's <c>/api/devices</c>. Returns the configured virtual devices with their
     /// derived mount path (<c>/devices/&lt;name&gt;</c>, ADR-0044) + runnability verdict so the
     /// WebClient Settings picker can list mounts without a direct cross-origin call. Control-plane
     /// selection metadata — NOT media facts (CLAUDE.md §Control vs media plane). Passive on Source
     /// (reads config; no runtime required).
     /// </summary>
     public Task<DeviceListResponse> GetDevicesAsync(CancellationToken cancellationToken) =>
         GetTypedAsync("api/devices", RizoCastJsonContext.Default.DeviceListResponse, cancellationToken);
     ```
  2. In `SourceProxyEndpoints.cs`, in `MapSourceProxy` (after `source.MapGet("/capture/catalog", GetCatalog);`, line 39), add:
     ```csharp
     source.MapGet("/devices", GetDevices);
     ```
  3. In `SourceProxyEndpoints.cs`, after the `GetCatalog` handler (~line 117), add:
     ```csharp
     /// <summary>
     /// GET <c>/api/source/devices</c> → Source <c>GET /api/devices</c>. Forwards the virtual-device
     /// list (name + derived <c>/devices/&lt;name&gt;</c> mount + runnability) for the WebClient
     /// Settings mount-picker. Same failure-contract as the other proxied GETs: 502
     /// <see cref="ErrorCodes.SourceUnreachable"/> on network/5xx, verbatim 4xx via
     /// <see cref="ForwardStatus"/>. Control-plane (selection metadata), not media facts.
     /// </summary>
     private static async Task<IResult> GetDevices(SourceApiProxyClient proxy, CancellationToken ct)
     {
         try
         {
             var devices = await proxy.GetDevicesAsync(ct).ConfigureAwait(false);
             return Results.Json(devices, RizoCastJsonContext.Default.DeviceListResponse);
         }
         catch (SourceUnreachableException ex)
         {
             return ErrorResults.Json(ErrorCodes.SourceUnreachable, ex.Message, StatusCodes.Status502BadGateway);
         }
         catch (HttpRequestException ex)
         {
             return ForwardStatus(ex);
         }
     }
     ```
  4. Verify both files already import `RizoCast.Contracts.Source` (yes — `SourceProxyEndpoints.cs:9`, `SourceApiProxyClient.cs:14`) — `DeviceListResponse` resolves without a new using.
- **Verification:**
  1. `dotnet build src/RizoCast.Receiver/RizoCast.Receiver.csproj` → 0 warnings / 0 errors.
  2. `pwsh tests/run-source-tests.ps1 -Suite default` → green (Source-side untouched; sanity regression that Contracts/JSON-ctx are not broken).
  3. Host-smoke: start Source.Host + Receiver.Host; `curl http://127.0.0.1:5080/api/source/devices` → JSON with `{"devices":[...]}` mirrors `curl http://127.0.0.1:5444/api/devices`. Stop Source → repeat proxy-GET → 502 `{"code":"source_unreachable"}`.
- **Acceptance:** proxied `GET /api/source/devices` is byte-equivalent to Source `GET /api/devices` (typed round-trip); unreachable → 502 `source_unreachable`.
- **Risk:** none material (a copy of the proven catalog-route). Mitigation: exact correspondence to the neighboring handler.

### Block A2: WebClient TS contract + client getter + query hook

- **Files:** Modify `clients/WebClient/src/api/contracts.ts` (+types next to `VirtualDevice`, ~line 378); Modify `clients/WebClient/src/api/client.ts` (+getter in the Source-mirror section ~line 110); Modify `clients/WebClient/src/api/queries.ts` (+QK + hook next to `useSourceCatalogMirror` ~line 216).
- **Inputs:** A1 does not block (the TS mirror is written independently; runtime verification of the proxy endpoint — in host-smoke). The `VirtualDevice` TS type already exists (`contracts.ts:367`).
- **Engineering constraints:** the TS mirror is manual discipline (header rule in contracts.ts: drift is caught structurally); `useQuery` with `retry:false` (Source unreachable is a known failure, retries only amplify latency, as with the neighboring source-mirror hooks) + `staleTime` (the device list changes rarely, via Source config). The hook must NOT poll aggressively.
- **Reference:**
  - In-repo pattern — source-mirror hooks ([`queries.ts:207-231`](../../clients/WebClient/src/api/queries.ts)) + getters ([`client.ts:108-110`](../../clients/WebClient/src/api/client.ts)).
    ```ts
    export function useSourceCatalogMirror() {
      return useQuery<CaptureCatalog>({ queryKey: QK.sourceCatalog, queryFn: getSourceCatalog, retry: false });
    }
    ```
  - TanStack Query v5 — `enabled`/`staleTime`/`retry` (context7 `/tanstack/query`, fetched 2026-06-13): `useQuery({ queryKey, queryFn, retry: false, staleTime })`. The device list is not dependent — `enabled` is not needed (always load; unreachable → error state, the picker degrades gracefully).
  - `ViewLayout` wire-tokens — from [`SourcePoolApi.cs:48-52`](../../src/RizoCast.Contracts/Source/SourcePoolApi.cs) (`ComputedLayout` `[JsonConverter]` emits `"1-up"`/`"2-up"`/`"2x2"`).
- **Implementation steps:**
  1. In `contracts.ts`, after the `VirtualDevice` interface (~line 378), add:
     ```ts
     /** Computed device layout wire-token (ADR-0057 (e)); emitted by C# ViewLayout [JsonConverter]. */
     export type ViewLayoutToken = '1-up' | '2-up' | '2x2';

     /**
      * One device's wire entry from GET /api/source/devices (proxied Source GET /api/devices).
      * Mirror of C# RizoCast.Contracts.Source.DeviceListEntry. `mountPath` (/devices/<name>, ADR-0044)
      * + `runnable`/`missingFields` are DERIVED (never stored in config) — control-plane selection
      * metadata for the Settings mount-picker, NOT media facts.
      */
     export interface DeviceListEntry {
       device: VirtualDevice;
       mountPath: string;
       computedLayout: ViewLayoutToken;
       runnable: boolean;
       missingFields: string[];
     }

     /** Mirror of C# RizoCast.Contracts.Source.DeviceListResponse. */
     export interface DeviceListResponse {
       devices: DeviceListEntry[];
     }
     ```
  2. In `client.ts`, in the Source-mirror section (after `getSourceRuntimeStatus`, line 110), add an import of `DeviceListResponse` (into the existing type-import block line 1-12) and a getter:
     ```ts
     export const getSourceDevices = (): Promise<DeviceListResponse> => apiGet('/api/source/devices');
     ```
  3. In `queries.ts`:
     - In the type-import block (line 16-27) add `DeviceListResponse`; in the `./client` import (line 2-15) add `getSourceDevices`.
     - In `QK` (line 33-41) add: `sourceDevices: ['source', 'devices'] as const,`.
     - After `useSourceCatalogMirror` (~line 222) add:
       ```ts
       /**
        * Source virtual-device list (via Receiver proxy) — feeds the Settings mount-picker.
        * retry:false (a known-unreachable Source shouldn't amplify latency, same as the other
        * source-mirror queries); staleTime 10 s because the device set only changes via Source's
        * config save (not per-frame). The picker degrades gracefully on error — keeps the saved
        * mount as the sole option (see SettingsPage). Control-plane metadata, ADR-0044.
        */
       export function useSourceDevices() {
         return useQuery<DeviceListResponse>({
           queryKey: QK.sourceDevices,
           queryFn: getSourceDevices,
           retry: false,
           staleTime: 10_000,
         });
       }
       ```
- **Verification:**
  1. `cd clients/WebClient && npm run build` → tsc + vite 0 errors (structural mirror compiles; `VirtualDevice` resolves).
  2. `npm run lint` (if present in the project) → clean.
- **Acceptance:** `useSourceDevices()` imports and types; `getSourceDevices()` hits `/api/source/devices`; types `DeviceListResponse`/`DeviceListEntry` are exported from contracts.ts.
- **Risk:** TS mirror drift from C# `DeviceListEntry`. Mitigation: fields verified 1:1 against `SourcePoolApi.cs:39-63` in this plan (device/mountPath/computedLayout/runnable/missingFields).

---

## Wave W2: WebClient Settings device picker + default-mount fix

**Acceptance:** Settings → Source link → Mount point = `<select>` with a device list (label `name (/devices/<name>)`, non-runnable = disabled); selection writes `source.mountPoint = "/devices/<name>"`. An empty/non-resolving mount auto-selects the first runnable device (the save-bar highlights unsaved). `ReceiverConfigDefaults` mount = `""`. `npm run build` (tsc+vite) 0/0; `dotnet build` (Receiver) 0/0.
**Blocks:** B1 (C# default) ∥ B2 (WebClient picker) — independent, dispatch in parallel.

### Block B1: ReceiverConfigDefaults mount → empty

- **Files:** Modify `src/RizoCast.Receiver/Config/ReceiverConfigDefaults.cs` (line 52 `MountPoint` + XML-doc line 8-16 edit).
- **Inputs:** none.
- **Engineering constraints:** no backward-compat / no migration (CLAUDE.md §No backward-compatibility) — simply change the seed value; existing on-disk configs are not migrated (trust-operator, ADR-0010). Commentary — WHY empty + where it is filled from.
- **Reference:**
  - In-repo — the current seed ([`ReceiverConfigDefaults.cs:40-57`](../../src/RizoCast.Receiver/Config/ReceiverConfigDefaults.cs)). The Source side already noted that `/live` is no longer the primary media surface ([`SourceConfigDefaults.cs:77-80`](../../src/RizoCast.Source/Config/SourceConfigDefaults.cs)).
- **Implementation steps:**
  1. Replace line 52 `MountPoint = "/live",` with:
     ```csharp
     // Empty by default — Phase 10 retired the single /live media mount (ADR-0044): each
     // virtual device serves at /devices/<name>. The WebClient Settings picker auto-fills
     // this with the first runnable device on open (the operator then Saves). An empty mount
     // at runtime/start fails fast with source_unreachable (no silent connect to a missing
     // mount) — ADR-0010 trust-operator, not a save-time validation.
     MountPoint = "",
     ```
  2. Fix the class XML-doc (line 12-13): remove `+ /live mount` from the default description, replace with «mount left empty — the WebClient picker auto-selects the first runnable `/devices/<name>` device (ADR-0044)».
- **Verification:**
  1. `dotnet build src/RizoCast.Receiver/RizoCast.Receiver.csproj` → 0/0.
  2. Host-smoke: delete `receiver.config.json`, start Receiver.Host → the fresh config on disk has `"mountPoint": ""`.
- **Acceptance:** first-run `receiver.config.json` contains `source.mountPoint == ""`; XML-doc is in sync.
- **Risk:** existing configs with `/live` will continue to point at a non-existent mount → `source_unreachable` at start. Mitigation: expected (no migration policy); the picker in B2 lets the operator fix it in one click; documented in the W3 docs-sync.

### Block B2: SettingsPage mount-point dropdown + auto-select

- **Files:** Modify `clients/WebClient/src/pages/Settings/SettingsPage.tsx` (replace the mount-point `<input>` line 224-227; +`useSourceDevices` import line 1-10; +auto-select effect in `SettingsForm`).
- **Inputs:** A2 (`useSourceDevices` hook + `DeviceListResponse` type). B-blocks dispatch in parallel, but B2 imports A2 — **A2 must be merged before B2 review** (intra-wave order: W1 closes before W2; B2 is safe because A2 is in the previous wave).
- **Engineering constraints:** controlled `<select>` via RHF `watch`+`setValue` (NOT `register` — disabled-per-option + programmatic auto-fill are needed); the auto-select effect is guarded on `!== current` (no loop on react-query's stable identity, no re-render of the player — that is a different page, but the discipline is the same); `shouldDirty:true` ONLY on a genuine fill (empty/non-resolving), otherwise no spurious save-bar; degrade gracefully on Source unreachable (the saved mount as the sole option).
- **Reference:**
  - react-hook-form `setValue(name, value, { shouldDirty })` (context7 `/react-hook-form/documentation`, fetched 2026-06-13):
    ```js
    setValue("yourDetails.firstName", "John", { shouldDirty: true });
    // shouldDirty: compute dirty against defaultValues (drives isDirty → save-bar).
    // value cannot be undefined. Target the specific field name (perf).
    ```
    Our `source.mountPoint` is already in `defaultValues` (comes from `useReceiverConfig`), so `watch('source.mountPoint')` tracks it and `handleSubmit` includes it without `register`.
  - In-repo — `SettingsForm` already uses `watch`/`setValue` for the TLS block ([`SettingsPage.tsx:103,146,160`](../../clients/WebClient/src/pages/Settings/SettingsPage.tsx)); the same idiom.
  - TanStack `useQuery` error/loading states (context7 `/tanstack/query`) — `devicesQuery.data?.devices ?? []` + `isError` for fallback rendering.
- **Implementation steps:**
  1. In the import block (line 1-10) add `useSourceDevices` from `'../../api/queries'`.
  2. In `SettingsForm`, after the existing `watch` (line 103-105), add:
     ```tsx
     // Device list for the mount picker (control-plane, ADR-0044) — proxied Source GET /api/devices.
     // retry:false + staleTime via useSourceDevices; passive on Source so it populates even when the
     // Source runtime is idle. Source unreachable → empty list → the picker keeps the saved mount.
     const devicesQuery = useSourceDevices();
     // Track the current mount so the controlled <select> + auto-select effect stay in sync. The
     // field lives in defaultValues (from useReceiverConfig), so watch tracks it and handleSubmit
     // includes it without register() — we drive it via setValue (needs disabled-per-option + fill).
     const mountPoint = watch('source.mountPoint');
     ```
  3. After the same block add the auto-select effect:
     ```tsx
     // Auto-fill the mount with the first RUNNABLE device when the saved value is empty or no longer
     // resolves to a listed device (Phase 10 retired the /live default — ADR-0044). shouldDirty:true
     // ONLY on a genuine fill so the save-bar nudges the operator to persist the resolved mount; a
     // valid saved choice is respected and stays clean (no spurious "unsaved changes" on page open).
     // Guard on mountPath !== current to avoid a setValue loop on react-query's stable data identity.
     useEffect(() => {
       const list = devicesQuery.data?.devices ?? [];
       if (list.length === 0) return; // Source unreachable / no devices — keep saved mount.
       const resolves = list.some((d) => d.mountPath === mountPoint);
       if (mountPoint && resolves) return; // operator's saved choice stands.
       const firstRunnable = list.find((d) => d.runnable) ?? list[0];
       if (firstRunnable && firstRunnable.mountPath !== mountPoint) {
         setValue('source.mountPoint', firstRunnable.mountPath, { shouldDirty: true });
       }
     }, [devicesQuery.data, mountPoint, setValue]);
     ```
  4. Replace the mount-point `<label>` (line 224-227) with a controlled `<select>`:
     ```tsx
     <label>
       Mount point (device)
       {/* Dropdown over proxied /api/devices (ADR-0044) — replaces the retired free-text /live mount.
           Controlled via watch+setValue (not register) so non-runnable devices render disabled and
           the auto-select effect can fill the value. Value = /devices/<name>. */}
       <select
         value={mountPoint ?? ''}
         onChange={(e) => setValue('source.mountPoint', e.target.value, { shouldDirty: true })}
       >
         {(devicesQuery.data?.devices ?? []).length > 0 ? (
           devicesQuery.data!.devices.map((d) => (
             <option key={d.device.name} value={d.mountPath} disabled={!d.runnable}>
               {d.device.name} ({d.mountPath}){d.runnable ? '' : ' — not runnable'}
             </option>
           ))
         ) : (
           // Source unreachable or no devices configured — preserve the saved mount as the sole
           // option so a Save doesn't clobber it; the hint tells the operator why the list is empty.
           <option value={mountPoint ?? ''}>
             {mountPoint || '— no devices available —'}
           </option>
         )}
       </select>
     </label>
     {devicesQuery.isError && (
       <small className="dim">
         Source device list unavailable (Source unreachable). Showing the saved mount.
       </small>
     )}
     ```
- **Verification:**
  1. `cd clients/WebClient && npm run build` → tsc+vite 0/0.
  2. Browser (Playwright MCP acceptable): open Settings → Source link → Advanced. With Source running (≥1 device) — the dropdown lists devices; non-runnable disabled; selection → save-bar «unsaved changes»; Save → reload → selection persisted. With Source stopped — the dropdown shows the saved mount + a hint, does not crash.
  3. Auto-select: set `mountPoint:""` in config, open Settings → the picker is pre-filled with the first runnable + the save-bar is active.
- **Acceptance:** the picker lists device-mounts; non-runnable disabled; an empty/non-resolving mount auto-selects the first runnable with a dirty-flag; a valid saved mount is respected without dirty.
- **Risk:** auto-select loop on unstable `devicesQuery.data` identity. Mitigation: react-query holds referential stability between refetches with equal data + guard `mountPath !== current`.

---

## Wave W3: End-to-end host-smoke + AudioMixer verification + docs/gate

**Acceptance (distinct from gate):** docs in sync (api.md proxy-row + contracts.md note + CLAUDE.md gap-resolution); `dotnet build` + `npm run build` 0/0 on the final bundle. **Gate (operator host-smoke, separate):** Receiver targets `/devices/<multi-mic-device>` → recording ffprobe `probe_score=100` (video + N audio tracks) + LL-DASH plays in the browser with N audio AdaptationSets, the existing AudioMixer shows N tracks per-track.
**Blocks:** C1 (docs) — code-complete gating; then operator gate (manual, not dispatchable).

### Block C1: Docs sync

- **Files:** Modify `docs/api.md` (source-proxy table ~line 369-376); Modify `docs/contracts.md` (note about DeviceListResponse on the Receiver-proxy surface); Modify `CLAUDE.md` (gap «Receiver↔device-mount recording follow-on» → resolved on close); Modify `docs/master-tracker.md` (workstream ledger on close).
- **Inputs:** W1+W2 merged.
- **Engineering constraints:** docs are a contract (CLAUDE.md §Doc maintenance protocol); api.md + endpoint in sync in one PR; the commit message explains «why now».
- **Reference:**
  - In-repo — the source-proxy table ([`api.md:369-376`](../api.md)) lists each proxied verb with its Source target + response type.
    ```
    | `GET /api/source/capture/catalog` | `GET /api/capture/catalog` | `CaptureCatalog` |
    ```
- **Implementation steps:**
  1. In the `api.md` source-proxy table (after the catalog-row, line 372) add:
     ```
     | `GET /api/source/devices` | `GET /api/devices` | `DeviceListResponse` |
     ```
  2. In `api.md` next to the table — one line: the device picker in the Receiver WebClient Settings consumes this proxy (control-plane selection, ADR-0044); media facts still only from the MPD.
  3. In `contracts.md` — note that `DeviceListResponse`/`DeviceListEntry` (already documented as Source DTOs) now cross the Receiver-proxy surface; TS mirror in `clients/WebClient/src/api/contracts.ts`.
  4. **On close (after the operator gate, not earlier):** in `CLAUDE.md` repository-status + §Architectural invariants — replace «Receiver↔device-mount recording = follow-on workstream / Receiver ingest predates multi-mount» with «Receiver targets a single `/devices/<name>` mount (device picker + multi-track recording/DASH verified <date>)»; update memory `receiver-cannot-ingest-device-mounts` (gap closed).
- **Verification:**
  1. `dotnet build` (solution) + `cd clients/WebClient && npm run build` → 0/0.
  2. Manual: the api.md proxy-table contains the device-row; links resolve.
- **Acceptance:** api.md/contracts.md in sync with the code; CLAUDE.md/memory gap-resolution prepared for close (applied at the operator-ratified gate).
- **Risk:** premature edit of CLAUDE «gap resolved» before the gate. Mitigation: step 4 is explicitly gated on the operator host-smoke pass.

### Block C2 (operator gate — manual, not dispatchable): end-to-end host-smoke

> Not code. Formulates what the operator verifies by hand on real hardware — goes into the gate report.

- **Setup:** Source config with a device that has ≥2 audio sources (multi-mic, e.g. `videoSources:[cam]`, `audioSources:[mic-a, mic-b]`, `devices:[{name:"studio", videoSourceIds:[cam], audioSourceIds:[mic-a,mic-b], ...}]`). Receiver Settings → picker → select `studio` (`/devices/studio`) → Save → `runtime/start`.
- **Verify (gate criteria — Phase 10 criterion 3 Receiver-half):**
  1. **Recording multi-track.** Receiver recording finalizes; `ffprobe` → `probe_score=100`, 1 video stream (H.264/AV1) + **N audio streams** (= the number of the device's audio sources), no gaps. (Confirms the recording mux is N-audio-capable against a device-mount — spec assumption.)
  2. **LL-DASH multi-audio.** WebClient Playback → Play → video plays; the MPD contains 1 video + N audio AdaptationSets; the existing **AudioMixer shows N tracks** (`Track 1..N (C ch)`), per-channel enable/gain work, A/V in lip-sync. (Verify-only of the existing mixer — W3 operator decision.)
  3. **Audio-only device (opt., ADR-0058).** A device with 0 video + ≥1 audio → Receiver ingests an audio-only mount; recording = audio-only ffprobe-clean; Playback shows levels-only (mixer without video track 0 — graceful).
  4. **Default-mount UX.** Fresh `receiver.config.json` (mount `""`) → Settings picker pre-filled with the first runnable → Save → start works (no `/live` connect-fail).
  5. **Source unreachable degrade.** Source stopped → Settings picker does not crash (saved mount + hint); `runtime/start` → `source_unreachable` (loud, not silent).
- **Acceptance:** operator ratifies criteria 1+2 (+3 if audio-only is in scope) → workstream closed; then C1 step 4 (CLAUDE/memory gap-resolution) + master-tracker close-entry are applied.

---

## Self-Review notes (planner)

- **Spec coverage:** all 5 points of design-spec §Architecture are covered — (1) proxy device discovery=A1/A2; (2) Settings picker=B2; (3) default mount=B1; (4) AudioMixer per-track=W3 verify-only (operator decision, already implemented); (5) recording+DASH unchanged=C2 verify. The spec's out-of-scope (multi-device parallel, Source-side, transcoding) is not touched.
- **Type consistency:** `DeviceListResponse.devices[].device.name`/`.mountPath`/`.runnable`/`.missingFields`/`.computedLayout` — identical to C# `DeviceListEntry` (`SourcePoolApi.cs:39-63`) and the TS mirror (A2) and the consumption in B2. `useSourceDevices` / `getSourceDevices` / `QK.sourceDevices` are consistent between queries.ts↔client.ts.
- **Charter coverage:** the control-vs-media-plane invariant is explicit in the charter + A1/A2/W3 (device list=control, audio shape=MPD). There are no buffer/PTS/encode blocks (no media plane) — streaming-correctness reduces to «do not read media facts from the proxy».
- **No unit tests** (operator directive `no-unit-tests-source-feature-work`) — each block carries a Verification ladder (build 0/0 + IT regression + host-smoke/browser), not TDD.
