import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import type {
  CaptureCatalog, CaptureCatalogMonitors, CaptureStatus, ConfigUpdate, DeviceLevelsMessage,
  DeviceLevelsResponse, DeviceListResponse, DeviceRuntimeEntry, HardwareDetectionStatus, RuntimeStatus, SourceConfig,
  SourceListResponse, StateSnapshot,
} from '../api/contracts';

export type ConnState = 'connecting' | 'open' | 'closed';
const BACKOFF_MS = [0, 1_000, 2_000, 4_000, 10_000];

interface DataSnap {
  config: SourceConfig | null; sources: SourceListResponse | null; devices: DeviceListResponse | null;
  catalog: CaptureCatalog | null; monitors: CaptureCatalogMonitors | null; detection: HardwareDetectionStatus | null;
  runtime: RuntimeStatus | null; capture: CaptureStatus | null;
}

const SlicesCtx = createContext<({ connection: ConnState; everConnected: boolean; adminConnections: number; deviceRuntime: Record<string, { active: boolean; viewers: number }> } & DataSnap) | null>(null);
const LevelsCtx = createContext<{
  levelsByDevice: Record<string, DeviceLevelsResponse>;
  subscribeLevels: (n: string) => void;
  unsubscribeLevels: (n: string) => void;
} | null>(null);

/** Owns the single `/api/state/ws`. Holds every read slice; a (re)connect snapshot replaces all
 *  slices atomically (this is the "re-read everything on reconnect" requirement). ADR-0065. */
export function StateProvider({ children }: { children: ReactNode }): React.JSX.Element {
  const [connection, setConnection] = useState<ConnState>('connecting');
  // True once the socket has opened at least once. Lets the disconnect banner word itself as
  // "Connecting…" on first load vs "Disconnected — reconnecting…" after a real drop, while staying
  // the SAME persistent element across the whole non-open period (no flicker / layout jump).
  const [everConnected, setEverConnected] = useState(false);
  const [snap, setSnap] = useState<DataSnap>({
    config: null, sources: null, devices: null, catalog: null, monitors: null, detection: null, runtime: null, capture: null,
  });
  const [adminConnections, setAdminConnections] = useState(0);
  const [deviceRuntime, setDeviceRuntime] = useState<Record<string, { active: boolean; viewers: number }>>({});
  const [levelsByDevice, setLevels] = useState<Record<string, DeviceLevelsResponse>>({});

  const wsRef = useRef<WebSocket | null>(null);
  const subsRef = useRef<Map<string, number>>(new Map()); // deviceName -> refcount

  const send = (obj: unknown): void => {
    const ws = wsRef.current;
    if (ws && ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify(obj));
  };

  // Converts the DeviceRuntimeEntry array from the WS into a name-keyed map for O(1) device-row lookup.
  const toRuntimeMap = (list: DeviceRuntimeEntry[]): Record<string, { active: boolean; viewers: number }> =>
    Object.fromEntries(list.map((e) => [e.name, { active: e.active, viewers: e.viewers }]));

  const subscribeLevels = useCallback((name: string) => {
    const n = (subsRef.current.get(name) ?? 0) + 1;
    subsRef.current.set(name, n);
    if (n === 1) send({ type: 'subscribe-levels', data: { deviceName: name } });
  }, []);
  const unsubscribeLevels = useCallback((name: string) => {
    const n = (subsRef.current.get(name) ?? 0) - 1;
    if (n <= 0) {
      subsRef.current.delete(name);
      send({ type: 'unsubscribe-levels', data: { deviceName: name } });
      setLevels((m) => { const { [name]: _drop, ...rest } = m; return rest; });
    } else {
      subsRef.current.set(name, n);
    }
  }, []);

  useEffect(() => {
    let cancelled = false;
    let attempt = 0;
    let reconnectTimer: number | null = null;
    let socket: WebSocket | null = null;

    const connect = (): void => {
      if (cancelled) return;
      setConnection('connecting');
      const proto = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
      const ws = new WebSocket(`${proto}//${window.location.host}/api/state/ws`);
      socket = ws;
      wsRef.current = ws;

      ws.onopen = () => {
        if (cancelled) return;
        attempt = 0;
        setConnection('open');
        setEverConnected(true);
        // Re-assert any live levels subscriptions after a reconnect.
        for (const name of subsRef.current.keys()) ws.send(JSON.stringify({ type: 'subscribe-levels', data: { deviceName: name } }));
      };
      ws.onmessage = (ev) => {
        if (cancelled || typeof ev.data !== 'string') return;
        try {
          const msg = JSON.parse(ev.data) as { type: string; data: unknown };
          switch (msg.type) {
            case 'snapshot': { const s = msg.data as StateSnapshot; setSnap({ ...s }); setAdminConnections(s.adminConnections); setDeviceRuntime(toRuntimeMap(s.deviceRuntime ?? [])); break; }
            case 'config': { const u = msg.data as ConfigUpdate; setSnap((p) => ({ ...p, config: u.config, sources: u.sources, devices: u.devices })); break; }
            case 'catalog': setSnap((p) => ({ ...p, catalog: msg.data as CaptureCatalog })); break;
            case 'monitors': setSnap((p) => ({ ...p, monitors: msg.data as CaptureCatalogMonitors })); break;
            case 'detection': setSnap((p) => ({ ...p, detection: msg.data as HardwareDetectionStatus })); break;
            case 'runtime': setSnap((p) => ({ ...p, runtime: msg.data as RuntimeStatus })); break;
            case 'capture': setSnap((p) => ({ ...p, capture: msg.data as CaptureStatus })); break;
            case 'levels': { const l = msg.data as DeviceLevelsMessage; setLevels((m) => ({ ...m, [l.deviceName]: l.levels })); break; }
            case 'admin-connections': setAdminConnections((msg.data as { count: number }).count); break;
            case 'device-runtime': setDeviceRuntime(toRuntimeMap(msg.data as DeviceRuntimeEntry[])); break;
            // Unknown types ignored — forward-compatible.
          }
        } catch { /* malformed frame — next one likely fine */ }
      };
      ws.onerror = () => { /* close handles reconnect */ };
      ws.onclose = () => {
        if (cancelled) return;
        setConnection('closed');
        const delay = BACKOFF_MS[Math.min(attempt, BACKOFF_MS.length - 1)] ?? 10_000;
        attempt += 1;
        reconnectTimer = window.setTimeout(connect, delay);
      };
    };

    connect();
    return () => {
      cancelled = true;
      if (reconnectTimer !== null) window.clearTimeout(reconnectTimer);
      try { socket?.close(1000, 'app unmount'); } catch { /* already closed */ }
    };
  }, []);

  // `...snap` MUST come first: the snapshot message is stored via setSnap({ ...s }) where `s` is the full
  // StateSnapshot, so at runtime `snap` ALSO carries `deviceRuntime` (the raw DeviceRuntimeEntry[] array) and
  // `adminConnections` even though DataSnap's type omits them. Spreading snap last would shadow the dedicated
  // live-state values below — `deviceRuntime` would become the snapshot ARRAY (indexed by device name → always
  // undefined → every device stuck "idle / 0 viewers"), and adminConnections would freeze at its snapshot value.
  // Spreading snap first lets the explicit keyed-map + live count override those stale copies (host-smoke 2026-06-20).
  const slices = useMemo(() => ({ ...snap, connection, everConnected, adminConnections, deviceRuntime }), [connection, everConnected, adminConnections, deviceRuntime, snap]);
  const levels = useMemo(() => ({ levelsByDevice, subscribeLevels, unsubscribeLevels }), [levelsByDevice, subscribeLevels, unsubscribeLevels]);
  return <SlicesCtx.Provider value={slices}><LevelsCtx.Provider value={levels}>{children}</LevelsCtx.Provider></SlicesCtx.Provider>;
}

function useSlicesCtx(): { connection: ConnState; everConnected: boolean; adminConnections: number; deviceRuntime: Record<string, { active: boolean; viewers: number }> } & DataSnap {
  const v = useContext(SlicesCtx);
  if (v === null) throw new Error('useState* must be used inside <StateProvider>');
  return v;
}

function useLevelsCtx(): { levelsByDevice: Record<string, DeviceLevelsResponse>; subscribeLevels: (n: string) => void; unsubscribeLevels: (n: string) => void } {
  const v = useContext(LevelsCtx);
  if (v === null) throw new Error('useDeviceLevels must be used inside <StateProvider>');
  return v;
}

export const useConnection = (): ConnState => useSlicesCtx().connection;
/** True once the state WS has opened at least once (distinguishes first-load from a reconnect). */
export const useEverConnected = (): boolean => useSlicesCtx().everConnected;
export const useStateConfig = (): SourceConfig | null => useSlicesCtx().config;
export const useStateSources = (): SourceListResponse | null => useSlicesCtx().sources;
export const useStateDevices = (): DeviceListResponse | null => useSlicesCtx().devices;
export const useStateCatalog = (): CaptureCatalog | null => useSlicesCtx().catalog;
export const useStateMonitors = (): CaptureCatalogMonitors | null => useSlicesCtx().monitors;
export const useStateDetection = (): HardwareDetectionStatus | null => useSlicesCtx().detection;
export const useRuntimeStatus = (): { status: RuntimeStatus | null; connection: ConnState } => {
  const { runtime, connection } = useSlicesCtx();
  return { status: runtime, connection };
};
export const useCaptureStatus = (): CaptureStatus | null => useSlicesCtx().capture;
export const useAdminConnections = (): number => useSlicesCtx().adminConnections;
/** Per-device RTSP runtime map keyed by device name. Sparse: absent = not yet seen from WS. */
export const useDeviceRuntimeMap = (): Record<string, { active: boolean; viewers: number }> => useSlicesCtx().deviceRuntime;

/** Subscribe to a device's levels for the component's lifetime; returns the latest reading or null. */
export function useDeviceLevels(deviceName: string): DeviceLevelsResponse | null {
  const { levelsByDevice, subscribeLevels, unsubscribeLevels } = useLevelsCtx();
  useEffect(() => {
    subscribeLevels(deviceName);
    return () => unsubscribeLevels(deviceName);
  }, [deviceName, subscribeLevels, unsubscribeLevels]);
  return levelsByDevice[deviceName] ?? null;
}
