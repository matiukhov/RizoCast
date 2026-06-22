import { createContext, useContext, useEffect, useState } from 'react';
import type { ReactNode } from 'react';
import type { ReceiverRuntimeStatus } from '../api/contracts';

/**
 * WebSocket subscriber for the Receiver's runtime-status stream, exposed to the
 * whole SPA through a single shared connection.
 *
 * <para>
 * <b>One socket per tab.</b> The state lives in <see cref="ReceiverRuntimeStatusProvider"/>
 * (mounted once around <c>&lt;App/&gt;</c> in <c>main.tsx</c>) and is read by every
 * consumer via <see cref="useReceiverRuntimeStatus"/>. Earlier each component called the
 * hook independently and every call opened its OWN socket (Header + RuntimeControls +
 * PlaybackPage + RecordingsPage = 4 sockets), so when the host died one consumer's badge
 * flipped to "reconnecting…" while another kept rendering the last "running" snapshot —
 * the UI reacted inconsistently. A single context guarantees every surface sees the same
 * connection state at the same instant.
 * </para>
 *
 * <para>
 * Wire envelope shape — written by
 * <c>src/RizoCast.Receiver/Runtime/ReceiverRuntimeStatusBroadcaster.cs</c> (SendAsync):
 *   <c>{ "type": "receiver-runtime-status", "data": ReceiverRuntimeStatus }</c>.
 * Source's WS uses <c>"runtime-status"</c> as the discriminator — different on purpose
 * (per the broadcaster's docstring) so cross-process debug observers can tell them
 * apart on a single socket aggregator.
 * </para>
 *
 * <para>
 * Reconnect backoff matches SourceAdminClient/src/hooks/useRuntimeStatus.ts:
 * 0 → 1 s → 2 s → 4 s → 10 s cap. Operator sits in front of the UI; a longer dead
 * zone feels broken.
 * </para>
 */
export type RuntimeConnState = 'connecting' | 'open' | 'closed';

export interface ReceiverRuntimeStatusView {
  status: ReceiverRuntimeStatus | null;
  connection: RuntimeConnState;
}

const BACKOFF_MS = [0, 1_000, 2_000, 4_000, 10_000];

interface Envelope {
  type: string;
  data: ReceiverRuntimeStatus;
}

function wsUrl(): string {
  const protocol = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
  return `${protocol}//${window.location.host}/api/runtime/status/ws`;
}

// `null` sentinel means "no provider above me" — useReceiverRuntimeStatus throws on it
// so a missing provider is a loud mount-time error, not a silent stuck-on-connecting UI.
const ReceiverRuntimeStatusContext = createContext<ReceiverRuntimeStatusView | null>(null);

/**
 * Owns the single runtime-status WebSocket for the SPA and publishes the latest
 * <c>{ status, connection }</c> to every descendant. Mount once, above any consumer
 * (and above the global disconnect banner in <c>App.tsx</c>).
 *
 * <para>
 * On socket <c>close</c>/<c>error</c> the connection flips to <c>'closed'</c> and the
 * reconnect timer starts, but the last <c>status</c> snapshot is intentionally retained
 * (a stale "running" badge is less jarring than blanking it mid-glance). Consumers that
 * must act on the drop — e.g. PlaybackPage stopping the dash.js player — read
 * <c>connection</c>, NOT <c>status</c>, precisely because <c>status</c> goes stale here.
 * </para>
 */
export function ReceiverRuntimeStatusProvider({ children }: { children: ReactNode }): React.JSX.Element {
  const [status, setStatus] = useState<ReceiverRuntimeStatus | null>(null);
  const [connection, setConnection] = useState<RuntimeConnState>('connecting');

  useEffect(() => {
    let cancelled = false;
    let attempt = 0;
    let socket: WebSocket | null = null;
    let reconnectTimer: number | null = null;

    const connect = () => {
      if (cancelled) return;
      // 'connecting' is reserved for the FIRST handshake only. Once we've been
      // live and the socket dropped, every reconnect attempt keeps the state at
      // 'closed' — otherwise consumers flicker between 'closed' (during the
      // backoff wait) and 'connecting' (during the in-flight attempt). On the
      // Playback page that flicker briefly re-mounted the now-dead <video>
      // player every reconnect cycle ("the player stays hanging"). A stable
      // 'closed' keeps the disconnect placeholder pinned until the host returns.
      setConnection((prev) => (prev === 'closed' ? 'closed' : 'connecting'));
      try {
        socket = new WebSocket(wsUrl());
      } catch {
        // Construction failures (invalid URL, scheme block) are rare but we
        // still need to schedule a retry so the UI doesn't stick on "connecting".
        scheduleReconnect();
        return;
      }
      socket.addEventListener('open', () => {
        if (cancelled) return;
        attempt = 0;
        setConnection('open');
      });
      socket.addEventListener('message', (ev) => {
        if (cancelled) return;
        try {
          const env = JSON.parse(ev.data as string) as Envelope;
          // Discriminator filter — defensive against future broadcaster reshuffles
          // that might multiplex other envelope types over the same socket.
          if (env.type === 'receiver-runtime-status') setStatus(env.data);
        } catch {
          // Malformed frame — leave previous snapshot in place rather than
          // blanking the badge. Server should never send these.
        }
      });
      // A failed connection to a dead host fires BOTH 'error' AND 'close'. Without this
      // one-shot guard each failed socket would scheduleReconnect() TWICE, so the number
      // of concurrent reconnect chains (and their sockets/timers) DOUBLES every cycle —
      // an exponential blowup that pinned Chrome at multi-GB within minutes when a tab sat
      // reconnecting against a stopped host (dump 2026-06-01: 365k retained
      // /api/runtime/status sockets). `settled` is per-connect: only the first of
      // error/close schedules the single retry. (useCaptureFeed already does this by only
      // reconnecting on close — kept consistent here.)
      let settled = false;
      const onCloseOrError = () => {
        if (cancelled || settled) return;
        settled = true;
        setConnection('closed');
        scheduleReconnect();
      };
      socket.addEventListener('close', onCloseOrError);
      socket.addEventListener('error', onCloseOrError);
    };

    const scheduleReconnect = () => {
      if (cancelled) return;
      const delay = BACKOFF_MS[Math.min(attempt, BACKOFF_MS.length - 1)] ?? 10_000;
      attempt++;
      reconnectTimer = window.setTimeout(connect, delay);
    };

    connect();

    return () => {
      cancelled = true;
      if (reconnectTimer !== null) window.clearTimeout(reconnectTimer);
      // Code 1000 (normal closure) — keeps the broadcaster's logs quiet.
      socket?.close(1000);
    };
  }, []);

  return (
    <ReceiverRuntimeStatusContext.Provider value={{ status, connection }}>
      {children}
    </ReceiverRuntimeStatusContext.Provider>
  );
}

/**
 * Reads the shared runtime-status view. Throws if used outside
 * <see cref="ReceiverRuntimeStatusProvider"/> — a programming error, surfaced loudly
 * rather than degrading to a perpetual "connecting" with no socket behind it.
 */
export function useReceiverRuntimeStatus(): ReceiverRuntimeStatusView {
  const ctx = useContext(ReceiverRuntimeStatusContext);
  if (ctx === null) {
    throw new Error('useReceiverRuntimeStatus must be used within <ReceiverRuntimeStatusProvider>');
  }
  return ctx;
}
