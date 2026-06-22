import { useEffect, useState } from 'react';

/**
 * Minimal toast system: an event-bus + a hook that mirrors the bus into React
 * state. Why not a dedicated library: Phase 1a renders at most ~3 toasts (save
 * outcomes, hardware-detection errors); pulling in `react-hot-toast` or `sonner`
 * for that handful of events would dwarf the actual UI bundle.
 */

export type ToastKind = 'success' | 'error' | 'info';

export interface Toast {
  id: number;
  kind: ToastKind;
  message: string;
  hint?: string;
}

type Listener = (next: Toast[]) => void;
let toasts: Toast[] = [];
let nextId = 1;
const listeners = new Set<Listener>();

function emit() {
  for (const l of listeners) l(toasts);
}

export function pushToast(kind: ToastKind, message: string, hint?: string): void {
  // Auto-dismiss success/info after 3s; errors stick around for 6s because the
  // operator may want to copy the message into the logs hint follow-up.
  const id = nextId++;
  const toast: Toast = hint === undefined ? { id, kind, message } : { id, kind, message, hint };
  toasts = [...toasts, toast];
  emit();
  const ttl = kind === 'error' ? 6_000 : 3_000;
  window.setTimeout(() => dismissToast(id), ttl);
}

export function dismissToast(id: number): void {
  toasts = toasts.filter((t) => t.id !== id);
  emit();
}

export function useToasts(): Toast[] {
  const [snapshot, setSnapshot] = useState<Toast[]>(toasts);
  useEffect(() => {
    listeners.add(setSnapshot);
    return () => { listeners.delete(setSnapshot); };
  }, []);
  return snapshot;
}
