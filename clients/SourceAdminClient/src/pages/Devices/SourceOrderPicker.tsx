/**
 * Ordered-list picker for a device's `videoSourceIds` or `audioSourceIds`.
 *
 * WHY: ADR-0057 (e) removed the explicit quadrant assignment — the LIST INDEX is now the quadrant.
 * So the operator reorders sources in a list rather than placing them in quadrant cells.
 * Up/down reorder + remove preserve the index=quadrant contract; "Add" appends to the tail.
 *
 * The up/down buttons are optional (<c>reorder</c>): the video picker hides them because reordering
 * is done by drag-and-drop on the Video output template instead; audio (no template) keeps them.
 */

import { useCallback } from 'react';
import { TrashIcon } from '../../components/icons';

export interface SourceOrderPickerProps {
  /** Currently selected source ids in order. Index == quadrant for video. */
  selectedIds: string[];
  /** All available sources in the relevant pool (video or audio). `detail` is an optional extra shown
   *  after the kind in the chip (e.g. a mic's channel count "2ch"). */
  availableSources: Array<{ id: string; name: string; kind: string; detail?: string | undefined }>;
  /**
   * Maximum entries allowed. 4 for video (2×2 grid limit), unlimited for audio (omit/undefined).
   * Exceeded limit renders a warning but does NOT block editing — ADR-0010: fail-fast is at runtime.
   */
  maxCount?: number;
  /** Show the up/down reorder buttons. Default true; the video picker passes false (drag-and-drop
   *  on the Video output template reorders instead). */
  reorder?: boolean;
  /** Show the built-in "Add source…" dropdown. Default true; the video picker passes false and
   *  provides its own Select / Add buttons in the DeviceEditor. */
  showAdd?: boolean;
  /** Show the "At least one source is required." empty-list error. Default true. The DeviceEditor
   *  passes false on a lane once the OTHER lane has a source — the device-level floor is "≥1 of
   *  {video, audio}" (ADR-0058), so one populated lane satisfies it and neither lane is individually
   *  required. */
  showEmptyError?: boolean;
  onChange: (nextIds: string[]) => void;
}

/**
 * Renders an ordered list of selected sources with per-entry controls (move-up, move-down, remove)
 * and an "Add" dropdown that lists only the pool sources not yet selected.
 *
 * Pure presenter + local-event handler — no draft state of its own; parent owns the selectedIds array.
 */
export function SourceOrderPicker({
  selectedIds,
  availableSources,
  maxCount,
  reorder = true,
  showAdd = true,
  showEmptyError = true,
  onChange,
}: SourceOrderPickerProps): React.JSX.Element {
  // Move an entry one step up in order (decreasing index = moving toward quadrant 0).
  const moveUp = useCallback(
    (index: number) => {
      if (index <= 0) return;
      const next = [...selectedIds];
      const tmp = next[index - 1] as string;
      next[index - 1] = next[index] as string;
      next[index] = tmp;
      onChange(next);
    },
    [selectedIds, onChange],
  );

  // Move an entry one step down in order.
  const moveDown = useCallback(
    (index: number) => {
      if (index >= selectedIds.length - 1) return;
      const next = [...selectedIds];
      const tmp = next[index + 1] as string;
      next[index + 1] = next[index] as string;
      next[index] = tmp;
      onChange(next);
    },
    [selectedIds, onChange],
  );

  const remove = useCallback(
    (index: number) => {
      onChange(selectedIds.filter((_, i) => i !== index));
    },
    [selectedIds, onChange],
  );

  // Append a newly selected id to the tail of the list.
  const handleAdd = useCallback(
    (e: React.ChangeEvent<HTMLSelectElement>) => {
      const id = e.currentTarget.value;
      if (!id) return;
      onChange([...selectedIds, id]);
      // Reset the select back to the placeholder after appending so it doesn't show a stale selection.
      e.currentTarget.value = '';
    },
    [selectedIds, onChange],
  );

  // Only show unselected sources in the Add dropdown to avoid duplicate ids in the list.
  const selectedSet = new Set(selectedIds);
  const addableOptions = availableSources.filter((s) => !selectedSet.has(s.id));

  const atMax = maxCount !== undefined && selectedIds.length >= maxCount;
  const overMax = maxCount !== undefined && selectedIds.length > maxCount;

  return (
    <div className="source-order-picker">
      {selectedIds.length === 0 ? (
        <p className="field__hint source-order-picker__empty">No sources selected.</p>
      ) : (
        <ol className="source-order-picker__list">
          {selectedIds.map((id, index) => {
            const src = availableSources.find((s) => s.id === id);
            const label = src?.name ?? id;
            const kind = src?.kind ?? '?';
            const detail = src?.detail;
            return (
              <li key={id} className="source-order-picker__item">
                <span className="source-order-picker__index">{index + 1}.</span>
                <span className="source-order-picker__name">{label}</span>
                {/* Kind chip + optional second detail chip (mic channel count / video profile). */}
                <span className="pool-chip source-order-picker__kind">{kind}</span>
                {detail && <span className="pool-chip source-order-picker__detail">{detail}</span>}
                <div className="source-order-picker__controls">
                  {reorder && (
                    <>
                      <button
                        type="button"
                        className="btn-icon"
                        aria-label="Move up"
                        disabled={index === 0}
                        onClick={() => moveUp(index)}
                      >
                        ↑
                      </button>
                      <button
                        type="button"
                        className="btn-icon"
                        aria-label="Move down"
                        disabled={index === selectedIds.length - 1}
                        onClick={() => moveDown(index)}
                      >
                        ↓
                      </button>
                    </>
                  )}
                  <button
                    type="button"
                    className="btn-icon btn-icon--danger"
                    aria-label="Remove"
                    title="Remove"
                    onClick={() => remove(index)}
                  >
                    <TrashIcon />
                  </button>
                </div>
              </li>
            );
          })}
        </ol>
      )}

      {/* Validation warnings — informational only; ADR-0010: host enforces at runtime, not here. */}
      {selectedIds.length === 0 && showEmptyError && (
        <p className="field__error">At least one source is required.</p>
      )}
      {overMax && maxCount !== undefined && (
        <p className="field__error">Maximum {maxCount} sources allowed (currently {selectedIds.length}).</p>
      )}

      {/* Add dropdown: hidden when pool is exhausted, at the limit, or showAdd is off (video picker
          supplies its own Select / Add buttons). */}
      {showAdd && !atMax && addableOptions.length > 0 && (
        <div className="source-order-picker__add">
          <select
            className="source-order-picker__add-select"
            defaultValue=""
            onChange={handleAdd}
            aria-label="Add source"
          >
            <option value="" disabled>
              Add source…
            </option>
            {addableOptions.map((s) => (
              <option key={s.id} value={s.id}>
                {s.name} ({s.kind})
              </option>
            ))}
          </select>
        </div>
      )}
      {showAdd && atMax && !overMax && (
        <p className="field__hint">Maximum {maxCount} sources reached.</p>
      )}
    </div>
  );
}
