/**
 * Per-tab sliding save bar, shared across Capture / Encoding / Network pages.
 *
 * Slides in over the viewport bottom when the form is dirty. Two visual states:
 *  - countdown active: "Auto-saving in Ns…" + immediate Save + Cancel
 *  - countdown paused (dirty but no active countdown): "Unsaved changes" + Save
 *
 * The bar is aria-hidden while clean so screen readers do not announce the
 * off-screen submit button.
 */

interface SaveBarProps {
  isDirty: boolean;
  isPending: boolean;
  /** null = countdown not running (form dirty but countdown paused). */
  countdown: number | null;
  /** Fire an immediate save (bypasses the countdown). */
  onSaveNow: () => void;
  /** Arm the 15-second countdown — shown when no countdown is active. */
  onStartCountdown: () => void;
  /** Revert the form to its last-saved state. */
  onCancel: () => void;
}

export function SaveBar({
  isDirty,
  isPending,
  countdown,
  onSaveNow,
  onStartCountdown,
  onCancel,
}: SaveBarProps): React.JSX.Element {
  return (
    <div
      className={`save-bar ${isDirty ? 'save-bar--visible' : ''}`}
      aria-hidden={!isDirty}
    >
      <div className="save-bar__inner">
        {countdown !== null ? (
          <>
            <span className="save-bar__status">Auto-saving in {countdown}s…</span>
            <button
              type="button"
              className="btn btn--primary"
              disabled={isPending}
              onClick={onSaveNow}
            >
              {isPending ? 'Saving…' : 'Save'}
            </button>
            <button
              type="button"
              className="btn btn--danger"
              onClick={onCancel}
            >
              Cancel
            </button>
          </>
        ) : (
          <>
            <span className="save-bar__status">Unsaved changes</span>
            <button
              type="button"
              className="btn btn--primary"
              disabled={isPending}
              onClick={onStartCountdown}
            >
              {isPending ? 'Saving…' : 'Save'}
            </button>
          </>
        )}
      </div>
    </div>
  );
}
