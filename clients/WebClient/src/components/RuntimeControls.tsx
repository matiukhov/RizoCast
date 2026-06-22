import { useStartRuntime, useStopRuntime } from '../api/queries';
import { ApiError } from '../api/client';
import { useReceiverRuntimeStatus } from '../hooks/useReceiverRuntimeStatus';
import { pushToast } from '../lib/toast';
import type { ReceiverRuntimeStateValue } from '../api/contracts';

/**
 * Receiver runtime control surface — Start / Stop buttons that drive
 * `POST /api/runtime/{start,stop}` and reflect live state from the WS feed
 * (no local optimistic state — the badge in the Header and the gating in
 * <see cref="PlaybackPage"/> read the same `useReceiverRuntimeStatus` hook,
 * so a single source of truth keeps the UI coherent during the 0.5-2 s
 * orchestrator walk).
 *
 * <para>
 * <b>State → control mapping</b> (matches `ReceiverRuntimeOrchestrator.AllowedTransitions`):
 * <list type="bullet">
 *   <item><c>idle</c> / <c>failed</c> → [Start] enabled. Failed is a valid
 *   Start origin per the table (Failed → Starting direct transition; clears
 *   lastError on Running). No separate "Reset" — Start is the only forward
 *   path operators ever take from failed.</item>
 *   <item><c>starting</c> → [Starting…] disabled. The WS feed will push the
 *   pipeline-step breadcrumbs (`pipelineStep` on the status), surfaced as a
 *   subtitle in the full variant.</item>
 *   <item><c>running</c> → [Stop] enabled.</item>
 *   <item><c>stopping</c> → [Stopping…] disabled.</item>
 * </list>
 * </para>
 *
 * <para>
 * <b>Placement.</b> Rendered only inside PlaybackPage's RuntimeNotRunning
 * placeholder (larger button + pipelineStep subtitle + lastError surface).
 * The header is intentionally navigation-only — the operator drives the runtime
 * from the Playback tab, so there is a single Start/Stop surface in the app.
 * </para>
 *
 * <para>
 * <b>Error UX.</b> Start failures dispatch on `ApiError.code`:
 * <c>source_unreachable</c> → warning toast pointing the operator at the
 * Source admin URL; <c>runtime_already_running</c> → silent (the WS will
 * settle it); <c>dash_root_missing</c> / <c>recording_root_missing</c> →
 * error toast linking to Settings. Stop rarely fails (orchestrator forces
 * Idle from any reachable state); we surface the message verbatim if it does.
 * </para>
 */
export function RuntimeControls({
  deviceName,
  startDisabledReason,
}: {
  deviceName: string | null;
  startDisabledReason: string | null;
}): React.JSX.Element {
  const { status, connection } = useReceiverRuntimeStatus();
  const state: ReceiverRuntimeStateValue = status?.state ?? 'idle';
  const pipelineStep = status?.pipelineStep ?? null;
  const lastError = status?.lastError ?? null;

  const startMut = useStartRuntime();
  const stopMut = useStopRuntime();
  // Either mutation in flight blocks both buttons — protects against a
  // double-click that would slam two competing transitions onto the
  // orchestrator (which would 409 the second one anyway, but no point making
  // the operator see a transient error).
  const busy = startMut.isPending || stopMut.isPending;

  // While the runtime-status WS is down the snapshot is frozen — `state` keeps
  // its last value (typically 'running'), which would otherwise render a
  // live-looking "■ Stop" the operator cannot action (the POST would hit a dead
  // host) and which contradicts the disconnect placeholder/banner. We don't know
  // the real runtime state until the WS reconnects, so render nothing here; the
  // Header badge already shows "reconnecting…", and the control returns with an
  // accurate state the instant the socket reopens. (The full variant only ever
  // mounts while connected — PlaybackPage swaps to ReceiverDisconnected when the
  // WS drops — so this guard effectively governs the compact Header button.)
  if (connection !== 'open') {
    return <div className="runtime-controls" aria-hidden="true" />;
  }

  const onStart = () => {
    if (deviceName === null) return; // gated by startDisabledReason; defensive.
    startMut.mutate(deviceName, {
      onError: (err) => handleStartError(err),
    });
  };
  const onStop = () => {
    stopMut.mutate(undefined, {
      onError: (err) => handleStopError(err),
    });
  };

  const isStarting = state === 'starting';
  const isStopping = state === 'stopping';
  const isRunning = state === 'running';
  const isIdleOrFailed = state === 'idle' || state === 'failed';

  // Spinner visibility covers both the orchestrator-side transient states AND
  // the brief click→WS-update window (`busy` is the mutation in flight). Without
  // the `busy` term the operator clicks and sees nothing for ~100–200 ms until
  // the first WS push moves state to `starting` — confusing under network
  // glitches. The spinner sits next to the disabled button so it's visible all
  // the way through until branches come up and state flips to `running`.
  const showSpinner = isStarting || isStopping || busy;

  // Larger button + pipelineStep subtitle (so operator sees where the
  // orchestrator is during the ~1 s walk: `connect-source` is the slowest
  // step on a healthy Source, `rtsp-discover` next) + lastError surface
  // pinned visible when in Failed state.
  return (
    <div className="runtime-controls runtime-controls--full">
      <div className="runtime-controls__row">
        {isRunning || isStopping ? (
          <button
            type="button"
            className="btn btn--lg btn--stop"
            onClick={onStop}
            disabled={busy || isStopping}
          >
            {isStopping ? 'Stopping…' : '■ Stop Receiver'}
          </button>
        ) : (
          <button
            type="button"
            className="btn btn--lg btn--start"
            onClick={onStart}
            disabled={busy || isStarting || !isIdleOrFailed || startDisabledReason !== null}
            aria-describedby={startDisabledReason !== null ? 'start-disabled-hint' : undefined}
          >
            {isStarting ? 'Starting…' : '▶ Start'}
          </button>
        )}
        {showSpinner && <span className="spinner" aria-hidden="true" />}
      </div>
      {/* Why Start is blocked (no device selected / non-runnable / none on Source).
          Only while Start is the actionable button (idle/failed) — irrelevant while
          running/stopping. The reason string is computed in PlaybackPage. */}
      {isIdleOrFailed && startDisabledReason !== null && (
        <div id="start-disabled-hint" className="runtime-controls__hint dim">{startDisabledReason}</div>
      )}
      {(isStarting || isStopping) && pipelineStep !== null && (
        <div className="runtime-controls__step dim">
          step: <code>{pipelineStep}</code>
        </div>
      )}
      {state === 'failed' && lastError !== null && (
        <div className="banner banner--error">
          <strong>{lastError.code}</strong>: {lastError.message}
          {/* ReceiverLastError.pipelineStep is `optional + nullable` so use a
              truthy check rather than `!== null` (which would let undefined slip
              through). Pipeline step strings ('connect-source', etc.) are
              always truthy. */}
          {lastError.pipelineStep && (
            <> <span className="dim">(at <code>{lastError.pipelineStep}</code>)</span></>
          )}
        </div>
      )}
    </div>
  );
}

/**
 * Map common Receiver runtime errors to operator-actionable toasts. Codes are
 * stable per <see href="../../../../docs/error-catalog.md"/>; new codes added
 * here keep the verbose branch list narrow (the default branch surfaces the
 * raw message which is fine for one-off failures).
 */
function handleStartError(err: unknown): void {
  if (!(err instanceof ApiError)) {
    pushToast('error', 'Start failed', String(err));
    return;
  }
  const code = err.code ?? `HTTP ${err.status}`;
  switch (code) {
    case 'source_unreachable':
      // 502 — Source HTTP surface not reachable. Distinct from `rtsp_*`
      // failures which surface later in the walk; this one comes from the
      // very first connect-source step so it's the most common operator hit.
      pushToast(
        'warning',
        'Source is not reachable',
        'Start the Source.Host process and confirm /admin reachable, then retry.',
      );
      return;
    case 'runtime_already_running':
      // 409 — race between two operator clicks (e.g. two browser tabs). The
      // WS feed will settle the badge; no point alarming the operator.
      return;
    case 'dash_root_missing':
    case 'recording_root_missing':
      pushToast(
        'error',
        err.body?.message ?? 'Output directory missing',
        'Fix the path in Settings → Receiver, then retry Start.',
      );
      return;
    case 'config_write_locked':
      // Shouldn't happen on a Start path (Start doesn't write config); guard
      // for completeness so the toast still surfaces if the orchestrator
      // evolves.
      pushToast('warning', 'Cannot start while config is locked', err.body?.message);
      return;
    case 'device_not_found':
      // 404 — the selected device was renamed/removed on Source between the
      // device-list load and this Start. Operator re-picks from the refreshed list.
      pushToast('warning', 'Device not found on Source', 'Pick an existing device and retry.');
      return;
    case 'device_not_runnable':
      // 409 — device exists but has an unresolved cell source / bad quadrant. The
      // verbatim message carries the missingFields reasons.
      pushToast('error', 'Device is not runnable', err.body?.message ?? 'Check the device sources on Source.');
      return;
    case 'device_name_required':
      // 400 — blank deviceName reached the server. Shouldn't happen (Start is gated
      // client-side); guard so a hand-rolled request still surfaces a clear toast.
      pushToast('warning', 'No device selected', 'Choose a virtual device before starting.');
      return;
    default:
      pushToast('error', `Start failed (${code})`, err.body?.message ?? err.message);
  }
}

/**
 * Map a runtime Stop failure to a toast. Exported so the PlaybackPage Stop
 * button (which performs the same full runtime stop — RTSP/recording/DASH
 * teardown) reuses the exact same error handling instead of duplicating it.
 */
export function handleStopError(err: unknown): void {
  if (!(err instanceof ApiError)) {
    pushToast('error', 'Stop failed', String(err));
    return;
  }
  // 409 runtime_not_running on Stop is benign (already idle from another
  // tab's click). Anything else is unexpected — surface verbatim.
  if (err.code === 'runtime_not_running') return;
  pushToast('error', `Stop failed (${err.code ?? err.status})`, err.body?.message ?? err.message);
}
