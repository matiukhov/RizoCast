import type { ErrorResponse } from './contracts';

/**
 * Thin fetch wrapper. Throws ApiError for non-2xx responses so TanStack Query
 * can route the failure through `useQuery.error` / `useMutation.onError` with
 * the parsed body intact (we need `body.code` to dispatch on 409 vs 500 vs 501).
 */
export class ApiError extends Error {
  readonly status: number;
  readonly body: ErrorResponse | null;

  constructor(status: number, body: ErrorResponse | null, message: string) {
    super(message);
    this.status = status;
    this.body = body;
  }
}

async function parseError(resp: Response): Promise<ErrorResponse | null> {
  // Servers return application/problem+json or application/json; both
  // deserialize identically. We swallow JSON-parse failures (empty body,
  // upstream truncation) and surface them as `body: null` so callers can
  // still react to status.
  try {
    const ct = resp.headers.get('content-type') ?? '';
    if (!ct.includes('json')) return null;
    return await resp.json() as ErrorResponse;
  } catch {
    return null;
  }
}

export async function apiGet<T>(path: string): Promise<T> {
  const resp = await fetch(path, { method: 'GET' });
  if (!resp.ok) {
    const body = await parseError(resp);
    throw new ApiError(resp.status, body, body?.message ?? `GET ${path} → ${resp.status}`);
  }
  return await resp.json() as T;
}

export async function apiPut<TBody>(path: string, body: TBody): Promise<void> {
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

export async function apiPost<T = void>(path: string): Promise<T | undefined> {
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
