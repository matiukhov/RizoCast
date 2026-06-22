/**
 * Pure formatting helpers — pulled into a module so the components can stay
 * focused on layout. No React deps.
 */

const KIB = 1024;

/**
 * Format a byte count for the Recordings table. Returns short strings ("1.4 MB",
 * "523 KB", "0 B") — exact precision is irrelevant to the operator.
 */
export function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes < 0) return '—';
  if (bytes < KIB) return `${bytes} B`;
  const units = ['KB', 'MB', 'GB', 'TB'];
  let value = bytes / KIB;
  let unitIdx = 0;
  while (value >= KIB && unitIdx < units.length - 1) {
    value /= KIB;
    unitIdx += 1;
  }
  return `${value.toFixed(value >= 10 ? 0 : 1)} ${units[unitIdx]}`;
}

/**
 * Render an ISO timestamp as locale-friendly "MM/DD/YYYY HH:mm:ss" via the
 * platform Date formatter. Returns "—" for null/invalid input.
 */
export function formatLocalDateTime(iso: string | null | undefined): string {
  if (iso === null || iso === undefined || iso === '') return '—';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '—';
  return d.toLocaleString();
}

/** Render an ISO timestamp as locale-friendly "HH:mm:ss" only (no date). */
export function formatLocalTime(iso: string | null | undefined): string {
  if (iso === null || iso === undefined || iso === '') return '—';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '—';
  return d.toLocaleTimeString();
}
