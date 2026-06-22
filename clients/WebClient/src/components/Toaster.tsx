import { dismissToast, useToasts } from '../lib/toast';

/**
 * Fixed top-right stack of toasts driven by the `lib/toast` event bus.
 * Click anywhere on a toast to dismiss it; auto-expiry happens in pushToast.
 */
export function Toaster(): React.JSX.Element {
  const toasts = useToasts();
  return (
    <div className="toaster" aria-live="polite">
      {toasts.map((t) => (
        <button
          key={t.id}
          type="button"
          className={`toast toast--${t.kind}`}
          onClick={() => dismissToast(t.id)}
        >
          <div className="toast__message">{t.message}</div>
          {t.hint !== undefined && <div className="toast__hint">{t.hint}</div>}
        </button>
      ))}
    </div>
  );
}
