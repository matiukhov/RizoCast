import type {
  CaptureCatalog,
  DashStatusResponse,
  DeviceListResponse,
  ErrorResponse,
  LiveSnapshot,
  ReceiverConfig,
  ReceiverRuntimeStatus,
  RecordingFileInfo,
  SourceConfig,
  SourceRuntimeStatus,
  TlsConfig,
} from './contracts';

/**
 * Thin fetch wrapper. Throws ApiError for non-2xx responses so TanStack Query
 * routes the failure through `useQuery.error` / `useMutation.onError` with the
 * parsed body intact — we need `body.code` to dispatch on 409 vs 502 vs 500.
 *
 * Mirrors clients/SourceAdminClient/src/api/client.ts.
 */
export class ApiError extends Error {
  readonly status: number;
  readonly body: ErrorResponse | null;

  constructor(status: number, body: ErrorResponse | null, message: string) {
    super(message);
    this.status = status;
    this.body = body;
  }

  /** Convenience accessor for callers branching on error code (e.g. `source_unreachable`). */
  get code(): string | null {
    return this.body?.code ?? null;
  }
}

async function parseError(resp: Response): Promise<ErrorResponse | null> {
  try {
    const ct = resp.headers.get('content-type') ?? '';
    if (!ct.includes('json')) return null;
    return await resp.json() as ErrorResponse;
  } catch {
    return null;
  }
}

async function apiGet<T>(path: string): Promise<T> {
  const resp = await fetch(path, { method: 'GET' });
  if (!resp.ok) {
    const body = await parseError(resp);
    throw new ApiError(resp.status, body, body?.message ?? `GET ${path} → ${resp.status}`);
  }
  return await resp.json() as T;
}

async function apiPut<TBody>(path: string, body: TBody): Promise<void> {
  const resp = await fetch(path, {
    method: 'PUT',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify(body),
  });
  if (!resp.ok) {
    const err = await parseError(resp);
    throw new ApiError(resp.status, err, err?.message ?? `PUT ${path} → ${resp.status}`);
  }
}

/**
 * POST with an optional JSON body in the response. Mirrors SourceAdminClient's
 * apiPost<T>: returns the parsed body (e.g. the provisioned {@link TlsConfig} from
 * /api/tls/provision, ADR-0054), or undefined for 204 / non-JSON responses. The
 * runtime start/stop/restart wrappers below ignore the result and surface `void`.
 */
async function apiPost<T = void>(path: string): Promise<T | undefined> {
  const resp = await fetch(path, { method: 'POST' });
  if (!resp.ok) {
    const err = await parseError(resp);
    throw new ApiError(resp.status, err, err?.message ?? `POST ${path} → ${resp.status}`);
  }
  if (resp.status === 204) return undefined;
  const ct = resp.headers.get('content-type') ?? '';
  if (!ct.includes('json')) return undefined;
  return await resp.json() as T;
}

/**
 * POST with a JSON request body and no meaningful response payload. Used for the
 * device-name start (POST /api/runtime/start carries `{ deviceName }` — ADR-0044).
 * Mirrors apiPut's error handling: non-2xx throws ApiError with the parsed body so
 * callers can dispatch on `body.code` (device_not_found / device_not_runnable / …).
 */
async function apiPostJson<TBody>(path: string, body: TBody): Promise<void> {
  const resp = await fetch(path, {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify(body),
  });
  if (!resp.ok) {
    const err = await parseError(resp);
    throw new ApiError(resp.status, err, err?.message ?? `POST ${path} → ${resp.status}`);
  }
}

// ─── Receiver-direct ─────────────────────────────────────────────────────

export const getReceiverConfig = (): Promise<ReceiverConfig> => apiGet('/api/config');
export const putReceiverConfig = (cfg: ReceiverConfig): Promise<void> => apiPut('/api/config', cfg);
export const getReceiverRuntimeStatus = (): Promise<ReceiverRuntimeStatus> => apiGet('/api/runtime/status');
export const postRuntimeStart = (deviceName: string): Promise<void> =>
  apiPostJson('/api/runtime/start', { deviceName });
export const postRuntimeStop = async (): Promise<void> => { await apiPost('/api/runtime/stop'); };
// Restart carries the same `{ deviceName }` body contract as start (Receiver returns
// 400 device_name_required on a blank name — ADR-0044); mirror postRuntimeStart so the
// client surface stays honest even though no UI wires this yet.
export const postRuntimeRestart = (deviceName: string): Promise<void> =>
  apiPostJson('/api/runtime/restart', { deviceName });
// Provisions a password-less self-signed TLS PEM cert server-side and returns the
// resulting TlsConfig block (W7.5/ADR-0054). The Settings TLS section drops it into
// form state so the normal Save persists it. apiPost<TlsConfig> → TlsConfig|undefined
// (endpoint always returns the block on 200).
export const postProvisionTls = (): Promise<TlsConfig | undefined> => apiPost<TlsConfig>('/api/tls/provision');
export const getLiveSnapshot = (): Promise<LiveSnapshot> => apiGet('/api/live');
export const getDashStatus = (): Promise<DashStatusResponse> => apiGet('/api/dash/status');
export const getRecordings = (): Promise<RecordingFileInfo[]> => apiGet('/api/recordings');

// ─── Source mirror (via Receiver proxy) ──────────────────────────────────
// All four endpoints emit ApiError with code === 'source_unreachable' when the
// Source HTTP surface is unreachable from the Receiver — UI shows a banner
// rather than a toast (different UX from a transient failure).

export const getSourceConfig = (): Promise<SourceConfig> => apiGet('/api/source/config');
export const getSourceCatalog = (): Promise<CaptureCatalog> => apiGet('/api/source/capture/catalog');
export const getSourceRuntimeStatus = (): Promise<SourceRuntimeStatus> => apiGet('/api/source/runtime/status');
export const getSourceDevices = (): Promise<DeviceListResponse> => apiGet('/api/source/devices');
