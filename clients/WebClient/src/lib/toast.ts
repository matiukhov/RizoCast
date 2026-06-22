import { useEffect, useState } from 'react';

/**
 * Minimal toast bus + hook. Same pattern as SourceAdminClient/src/lib/toast.ts —
 * a couple of toasts per session (save outcomes, runtime errors) doesn't justify
 * pulling in `react-hot-toast` / `sonner`.
 */

export type ToastKind = 'success' | 'error' | 'info' | 'warning';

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
  const id = nextId++;
  const toast: Toast = hint === undefined ? { id, kind, message } : { id, kind, message, hint };
  toasts = [...toasts, toast];
  emit();
  // Errors stick around for 6s so the operator can copy the message; success/info/warning
  // dismiss after 3s.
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
