import { useMutation } from '@tanstack/react-query';
import { ApiError, apiPost, apiPut } from './client';
import type {
  SourceConfig,
  TlsConfig,
} from './contracts';

export function useUpdateSourceConfig() {
  return useMutation({
    mutationFn: (next: SourceConfig) => apiPut('/api/config', next),
  });
}

/**
 * Provisions a password-less self-signed TLS PEM cert server-side and returns the resulting
 * {@link TlsConfig} block (W7.5 E1–E3, ADR-0054). The caller (Settings TLS section) drops the
 * returned block into form state via setValue so the normal Save persists it; TLS is boot-only
 * (read once at host startup — ADR-0037), so a Source restart is required for it to take effect.
 * No query invalidation: the result lives in form state, not the cached config query.
 * apiPost<TlsConfig> returns TlsConfig|undefined — the endpoint always returns the block on 200.
 */
export function useProvisionTls() {
  return useMutation({
    mutationFn: () => apiPost<TlsConfig>('/api/tls/provision'),
  });
}

export function useReprobe() {
  return useMutation({
    mutationFn: () => apiPost('/api/capture/reprobe'),
  });
}

export function useRebuild() {
  return useMutation({
    mutationFn: () => apiPost('/api/capture/hardware-detection/rebuild'),
  });
}

export { ApiError };
