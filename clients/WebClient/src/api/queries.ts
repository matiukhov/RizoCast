import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  ApiError,
  getDashStatus,
  getLiveSnapshot,
  getReceiverConfig,
  getRecordings,
  getSourceCatalog,
  getSourceConfig,
  getSourceDevices,
  getSourceRuntimeStatus,
  postProvisionTls,
  postRuntimeStart,
  postRuntimeStop,
  putReceiverConfig,
} from './client';
import type {
  CaptureCatalog,
  DashStatusResponse,
  DeviceListResponse,
  LiveSnapshot,
  ReceiverConfig,
  ReceiverRuntimeStateValue,
  ReceiverBranchStateValue,
  RecordingFileInfo,
  SourceConfig,
  SourceRuntimeStatus,
  TlsConfig,
} from './contracts';

/**
 * Query-key factory — keep all keys here so invalidation sites can't typo them.
 * Same pattern as SourceAdminClient/src/api/queries.ts §QK.
 */
export const QK = {
  config: ['config'] as const,
  live: ['live'] as const,
  dash: ['dash', 'status'] as const,
  recordings: ['recordings'] as const,
  sourceConfig: ['source', 'config'] as const,
  sourceCatalog: ['source', 'catalog'] as const,
  sourceRuntime: ['source', 'runtime'] as const,
  sourceDevices: ['source', 'devices'] as const,
};

/**
 * Receiver config (form upstream). Aggressive refetching wastes a roundtrip —
 * config changes only via this UI's PUT or a host restart, both of which are
 * invalidated explicitly.
 */
export function useReceiverConfig() {
  return useQuery<ReceiverConfig>({
    queryKey: QK.config,
    queryFn: getReceiverConfig,
    staleTime: 60_000,
  });
}

export function useUpdateReceiverConfig() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (next: ReceiverConfig) => putReceiverConfig(next),
    onSuccess: () => {
      // Force refetch — host may have normalized fields (trimmed whitespace,
      // resolved relative paths) and we want the form to reflect persisted state.
      qc.invalidateQueries({ queryKey: QK.config });
    },
  });
}

/**
 * Provisions a password-less self-signed TLS PEM cert server-side and returns the resulting
 * {@link TlsConfig} block (W7.5 / ADR-0054, mirror of SourceAdminClient's useProvisionTls). The
 * caller (Settings → Secure transport) drops the returned block into form state via setValue so
 * the normal Save persists it; secure transport is boot-only (read once at host startup — ADR-0037),
 * so a Receiver restart is required for it to take effect. No query invalidation: the result lives
 * in form state, not the cached config query. apiPost<TlsConfig> returns TlsConfig|undefined — the
 * endpoint always returns the block on 200.
 */
export function useProvisionTls() {
  return useMutation<TlsConfig | undefined, ApiError>({
    mutationFn: () => postProvisionTls(),
  });
}

/**
 * POST /api/runtime/start — kicks the Receiver orchestrator through its 8
 * pipeline steps (validate-config → connect-source → start-source-runtime →
 * rtsp-discover → derive-media-facts → start-branches → verify-branches →
 * running). 202 on accept; failures surface as ApiError with the standard
 * `{ code, message }` body so callers can dispatch on `502 source_unreachable`
 * vs `409 runtime_already_running` vs `400 dash_root_missing`/`recording_root_missing`.
 *
 * NOTE: no `onSuccess` invalidation here — the WS feed on `useReceiverRuntimeStatus`
 * pushes state transitions live (Idle → Starting → Running) so a manual refetch
 * would just race the WS frame. `useLiveSnapshot` re-fires automatically when
 * `runtime.dash.lastSegmentAt` flips non-null.
 */
export function useStartRuntime() {
  return useMutation<void, ApiError, string>({
    mutationFn: (deviceName: string) => postRuntimeStart(deviceName),
  });
}

/**
 * POST /api/runtime/stop — runs Stopping (2 steps: stop-branches → teardown-rtsp)
 * and lands Idle. Source is notified via natural RTSP TCP close in teardown-rtsp,
 * never via an explicit proxy POST (would kick Source's preview MJPEG as collateral
 * — see docs/runtime-states.md §Stopping walk). From Failed it's a direct shortcut
 * (clears lastError without walking Stopping). Errors are rare in practice — the
 * orchestrator swallows secondary failures and forces the transition through.
 */
export function useStopRuntime() {
  return useMutation<void, ApiError>({
    mutationFn: () => postRuntimeStop(),
  });
}

/**
 * Bootstrap snapshot for the playback page. Re-fetched when the runtime state
 * transitions (key includes `runtime.state`) and when the DASH branch first
 * emits a segment (key includes `runtime.dash.lastSegmentAt`).
 *
 * <para>
 * <b>Why `refetchInterval` is conditional on `dash.available`.</b> The server
 * write order is: dash branch reaches Running BEFORE the first video init.mp4
 * + manifest.mpd hit disk (cmafmux needs first sample from rtspsrc + parser,
 * which for AV1 takes a few hundred ms after caps negotiation). The
 * orchestrator publishes `state=Running` immediately, which triggers the WS
 * frame that fires this query for the first time — at that exact instant
 * `/api/live` returns `dash.available=false` because the MPD isn't on disk
 * yet. Without periodic re-poll the WebClient is stuck on that stale snapshot
 * forever, because the query key only re-fires on `runtime.dash.lastSegmentAt`
 * change — and that field is currently never updated by the orchestrator
 * (`PublishBranchesRunning` copies the previous value verbatim; media-plane
 * fragment-write events do not flow back into `ReceiverRuntimeState`). The
 * 2.5 s interval polls until the manifest lands on disk, then stops (steady-
 * state `available=true` means no further re-polls).
 * </para>
 *
 * <para>
 * <b>Long-term proper fix (deferred):</b> plumb a `PublishDashLastSegment`
 * method from `MpdWriter.NotifyFragmentWritten` through `MediaPlaneBridge`
 * into `ReceiverRuntimeState`, then this query can rely on push-based
 * `lastSegmentAt` updates and drop the polling. Captured in master-tracker
 * blockers log 2026-05-20.
 * </para>
 */
export function useLiveSnapshot(
  state: ReceiverRuntimeStateValue | undefined,
  dashState: ReceiverBranchStateValue | undefined,
  lastSegmentAt: string | null | undefined,
  dashAvailable: boolean | undefined = undefined,
) {
  return useQuery<LiveSnapshot>({
    queryKey: [...QK.live, state ?? null, dashState ?? null, lastSegmentAt ?? null],
    queryFn: getLiveSnapshot,
    // Gate on running runtime + running dash branch — otherwise /api/live's
    // dash block is `{available:false, mpd:null}` and we'd waste polls.
    enabled: state === 'running' && dashState === 'running',
    // Poll every 2.5 s while we don't yet have an MPD on disk. Once
    // dash.available flips true (or query is disabled because runtime stopped)
    // refetchInterval=false disables the cadence — no steady-state overhead.
    refetchInterval: (query) => {
      if (state !== 'running' || dashState !== 'running') return false;
      const current = query.state.data;
      // If we already know dash.available=true, stop polling — the query
      // result is steady-state correct until the runtime transitions out of
      // Running (which re-keys the query naturally) or until
      // dash.lastSegmentAt is push-updated (which also re-keys).
      const available = dashAvailable ?? current?.dash.available ?? false;
      return available ? false : 2500;
    },
  });
}

/**
 * Optional companion query: detailed DASH state (last segment ts, etc) when
 * the playback page wants a longer-window staleness indicator. Polls only
 * while the outer runtime is running.
 */
export function useDashStatus(state: ReceiverRuntimeStateValue | undefined) {
  return useQuery<DashStatusResponse>({
    queryKey: QK.dash,
    queryFn: getDashStatus,
    refetchInterval: state === 'running' ? 2_000 : false,
    enabled: state === 'running',
  });
}

/**
 * Recordings list. Polls every 5 s only while the recording branch is running
 * (size and timestamps update live for the active file). Idle state is a one-shot
 * load — operator-triggered refresh by tab nav or manual reload.
 */
export function useRecordings(recordingState: ReceiverBranchStateValue | undefined) {
  return useQuery<RecordingFileInfo[]>({
    queryKey: QK.recordings,
    queryFn: getRecordings,
    refetchInterval: recordingState === 'running' ? 5_000 : false,
  });
}

/**
 * Source mirror queries — all three share the same failure contract
 * (`ApiError.code === 'source_unreachable'` → SourceStatusPage shows a banner
 * instead of a toast). retry=false because retrying a known-unreachable host
 * would just amplify the failure latency on the UI side.
 */
export function useSourceConfigMirror() {
  return useQuery<SourceConfig>({
    queryKey: QK.sourceConfig,
    queryFn: getSourceConfig,
    retry: false,
    refetchInterval: 5_000,
  });
}

export function useSourceCatalogMirror() {
  return useQuery<CaptureCatalog>({
    queryKey: QK.sourceCatalog,
    queryFn: getSourceCatalog,
    retry: false,
  });
}

/**
 * Source virtual-device list (proxied `GET /api/source/devices`) — feeds the
 * Playback device bar (<see cref="PlaybackDeviceBar"/>) and PlaybackPage's
 * Start-gating (a non-empty, runnable selection is the precondition for Start).
 * Control-plane metadata only, ADR-0044 (no media facts here).
 * retry:false (a known-unreachable Source shouldn't amplify latency, same as the
 * other source-mirror queries); staleTime 10 s because the device set only changes
 * via Source's config save, not per-frame. The PlaybackDeviceBar picks the first
 * device by default and the selection is ephemeral — it drives the Start body for
 * the current session only and is never persisted.
 */
export function useSourceDevices() {
  return useQuery<DeviceListResponse>({
    queryKey: QK.sourceDevices,
    queryFn: getSourceDevices,
    retry: false,
    staleTime: 10_000,
  });
}

export function useSourceRuntimeMirror() {
  return useQuery<SourceRuntimeStatus>({
    queryKey: QK.sourceRuntime,
    queryFn: getSourceRuntimeStatus,
    retry: false,
    refetchInterval: 2_000,
  });
}

export { ApiError };
