/**
 * Shared save-bar logic for per-tab form pages (Capture / Encoding / Network).
 *
 * Encapsulates:
 *  - 15-second auto-save countdown, debounced on every field change.
 *  - Countdown ticker (fires the PUT when it reaches 0).
 *  - Auto-save on unmount (operator navigates away while changes are pending).
 *
 * The caller passes a `subscribe` function so the hook can debounce on any
 * field change without importing RHF types directly. Wrap react-hook-form's
 * `watch` callback form:
 *   const subscribe = useCallback((cb: () => void) => watch(cb), [watch]);
 */

import { useCallback, useEffect, useRef, useState } from 'react';
import type { SourceConfig } from '../api/contracts';
import { useUpdateSourceConfig } from '../api/queries';
import { pushToast } from '../lib/toast';

const SAVE_COUNTDOWN_SEC = 15;

/** Function that subscribes to "any field changed" and returns an unsubscribe handle. */
type SubscribeFn = (onAnyChange: () => void) => { unsubscribe: () => void };

export function useSaveBar(
  getValues: () => SourceConfig,
  isDirty: boolean,
  reset: (values: SourceConfig) => void,
  normalizedInitial: SourceConfig,
  subscribe: SubscribeFn,
): {
  countdown: number | null;
  setCountdown: React.Dispatch<React.SetStateAction<number | null>>;
  isPending: boolean;
  doSave: () => void;
  onCancel: () => void;
} {
  const update = useUpdateSourceConfig();
  const [countdown, setCountdown] = useState<number | null>(null);

  // Ref holds the latest doSave closure so the countdown effect and the unmount
  // handler always call the current version without creating stale captures.
  const doSaveRef = useRef<() => void>(() => {});
  doSaveRef.current = () => {
    update.mutate(getValues(), {
      onSuccess: () => { pushToast('success', 'Saved'); },
      onError: () => { pushToast('error', 'Save failed', 'Check data/logs/logs-*.log'); },
    });
  };

  // Ref for subscribe so the dirty-arm effect doesn't re-subscribe on every
  // re-render that changes the identity of the subscribe wrapper.
  const subscribeRef = useRef(subscribe);
  useEffect(() => { subscribeRef.current = subscribe; });

  // Arm the countdown when the form becomes dirty; debounce it (reset to 15 s)
  // on every subsequent field change via the RHF watch subscription.
  // Clear the countdown (and unsubscribe) when the form becomes clean again
  // (post-save reset clears isDirty, which tears down this effect).
  useEffect(() => {
    if (!isDirty) {
      setCountdown(null);
      return;
    }
    setCountdown(SAVE_COUNTDOWN_SEC);
    const sub = subscribeRef.current(() => setCountdown(SAVE_COUNTDOWN_SEC));
    return () => sub.unsubscribe();
  }, [isDirty]);

  // Countdown ticker: decrements once per second, fires the PUT at 0.
  useEffect(() => {
    if (countdown === null) return;
    if (countdown === 0) {
      setCountdown(null);
      doSaveRef.current();
      return;
    }
    const id = window.setTimeout(
      () => setCountdown((c) => (c !== null ? c - 1 : null)),
      1000,
    );
    return () => window.clearTimeout(id);
  }, [countdown]);

  // Auto-save when the operator navigates away while changes are pending.
  const isDirtyRef = useRef(isDirty);
  useEffect(() => { isDirtyRef.current = isDirty; }, [isDirty]);
  useEffect(() => {
    return () => {
      if (isDirtyRef.current) doSaveRef.current();
    };
  }, []);

  const doSave = useCallback(() => doSaveRef.current(), []);
  const onCancel = useCallback(() => reset(normalizedInitial), [reset, normalizedInitial]);

  return { countdown, setCountdown, isPending: update.isPending, doSave, onCancel };
}
