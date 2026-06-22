/**
 * Reusable destructive-action confirmation modal — replaces native `window.confirm` for any
 * delete the operator triggers (sources, devices, …). Native confirm() is blocking, unstyled,
 * and untestable; this modal matches the editor chrome (editor-backdrop/editor-panel), supports
 * an optional warning body (e.g. referential-integrity notes), and is keyboard-friendly
 * (Esc cancels, the confirm button is auto-focused).
 *
 * Controlled component: the parent owns the open/target state and supplies onConfirm/onCancel.
 */

import { useEffect, useRef } from 'react';

export interface ConfirmDialogProps {
  /** Short title, e.g. "Delete source". */
  title: string;
  /** Primary line — the question, e.g. `Delete "main-cam"?`. */
  message: string;
  /** Optional second line (referential-integrity warning, consequences). Rendered emphasised. */
  warning?: string | undefined;
  /** Confirm button label. Defaults to "Delete". */
  confirmLabel?: string;
  onConfirm: () => void;
  onCancel: () => void;
}

/** Destructive confirmation modal. Esc / backdrop click cancels; confirm button is auto-focused. */
export function ConfirmDialog({
  title,
  message,
  warning,
  confirmLabel = 'Delete',
  onConfirm,
  onCancel,
}: ConfirmDialogProps): React.JSX.Element {
  const confirmRef = useRef<HTMLButtonElement>(null);

  // Auto-focus the confirm button so Enter confirms and the dialog is reachable without a mouse;
  // Esc cancels from anywhere in the dialog.
  useEffect(() => {
    confirmRef.current?.focus();
    const onKey = (e: KeyboardEvent): void => {
      if (e.key === 'Escape') onCancel();
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [onCancel]);

  return (
    <div
      className="editor-backdrop"
      // Backdrop click cancels; clicks inside the panel are stopped below.
      onClick={onCancel}
      role="presentation"
    >
      <div
        className="editor-panel"
        style={{ maxWidth: 460 }}
        role="alertdialog"
        aria-modal="true"
        aria-label={title}
        onClick={(e) => e.stopPropagation()}
      >
        <div className="editor-panel__head">
          <h2 className="editor-panel__title">{title}</h2>
          <button type="button" className="editor-panel__close" aria-label="Close" onClick={onCancel}>
            ×
          </button>
        </div>
        <div className="editor-panel__body">
          <p style={{ margin: 0 }}>{message}</p>
          {warning && <p className="field__error" style={{ marginTop: 10 }}>{warning}</p>}
        </div>
        <div className="editor-panel__foot">
          <button type="button" className="btn" onClick={onCancel}>
            Cancel
          </button>
          <button ref={confirmRef} type="button" className="btn btn--danger" onClick={onConfirm}>
            {confirmLabel}
          </button>
        </div>
      </div>
    </div>
  );
}
