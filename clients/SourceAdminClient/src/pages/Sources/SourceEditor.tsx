/**
 * Kind-aware modal editors for VideoPoolSource and AudioPoolSource (ADR-0057 (a)).
 *
 * Two exported components:
 *  - VideoSourceEditor: editor for a VideoPoolSource of any kind.
 *  - AudioSourceEditor: editor for an AudioPoolSource of any kind.
 *
 * Each holds its own draft state (useState + patch()) so keystrokes in the editor never
 * re-render the parent SourcesPage list (React performance charter). The kind is fixed at
 * creation time (AddSourcePicker) — there is no kind radio here. The id is never shown
 * (internal auto-generated identifier — ADR-0057 (g)). The name is shown read-only as the
 * panel title (resolved from the hardware map at add time, not operator-typed).
 *
 * onCommit is called only on explicit Save; onCancel discards the draft.
 */

import { memo, useCallback, useState } from 'react';
import type { AudioPoolSource, CaptureCatalog, DesktopMonitor, VideoPoolSource } from '../../api/contracts';
import {
  videoSourceKindLabel,
  audioSourceKindLabel,
  checkVideoSourceRunnable,
  checkAudioSourceRunnable,
} from '../../lib/poolModel';
import { VideoAddressingFields, AudioAddressingFields } from './SourceAddressingFields';

// ─── Video source editor ───────────────────────────────────────────────────────

interface VideoSourceEditorProps {
  /** Draft source passed from AddSourcePicker (new) or the pool list (existing). */
  source: VideoPoolSource;
  catalog: CaptureCatalog | null;
  monitors: DesktopMonitor[] | null;
  onCommit: (source: VideoPoolSource) => void;
  onCancel: () => void;
}

/**
 * Modal editor for a single VideoPoolSource. The draft is owned here; the parent receives
 * the committed value via onCommit. Kind is display-only — it was fixed by the add-picker.
 */
export const VideoSourceEditor = memo(function VideoSourceEditor({
  source,
  catalog,
  monitors,
  onCommit,
  onCancel,
}: VideoSourceEditorProps): React.JSX.Element {
  const [draft, setDraft] = useState<VideoPoolSource>(() => source);
  const patch = useCallback((p: Partial<VideoPoolSource>) => setDraft((d) => ({ ...d, ...p })), []);

  // Save guard (Path 2/3): mirror the server runnability gate so a non-runnable source can never be
  // persisted (e.g. local-capture without a format, ipcamera with an empty URL). ADR-0010 means the
  // host does not validate config writes, so this is the only place a save-time block can live.
  const missing = checkVideoSourceRunnable(draft);
  const canSave = missing.length === 0;

  return (
    <div className="editor-backdrop" role="dialog" aria-modal="true" aria-label={`Edit ${draft.name}`}>
      <div className="editor-panel editor-panel--wide">
        <div className="editor-panel__head">
          <h3 className="editor-panel__title">{draft.name}</h3>
          <span className="pool-chip">{videoSourceKindLabel(draft.kind)}</span>
          <button
            type="button"
            className="editor-panel__close"
            aria-label="Cancel"
            onClick={onCancel}
          >
            ✕
          </button>
        </div>
        <div className="editor-panel__body">
          <VideoAddressingFields
            source={draft}
            catalog={catalog}
            monitors={monitors}
            onChange={patch}
          />
        </div>
        <div className="editor-panel__foot">
          {!canSave && (
            <span className="editor-panel__error" role="alert">Incomplete: {missing.join(', ')}</span>
          )}
          <button type="button" className="btn" onClick={onCancel}>Cancel</button>
          <button
            type="button"
            className="btn btn--primary"
            disabled={!canSave}
            onClick={() => { if (canSave) onCommit(draft); }}
          >
            Save
          </button>
        </div>
      </div>
    </div>
  );
});

// ─── Audio source editor ───────────────────────────────────────────────────────

interface AudioSourceEditorProps {
  /** Draft source passed from AddSourcePicker (new) or the pool list (existing). */
  source: AudioPoolSource;
  catalog: CaptureCatalog | null;
  onCommit: (source: AudioPoolSource) => void;
  onCancel: () => void;
}

/**
 * Modal editor for a single AudioPoolSource. Symmetric to VideoSourceEditor — draft
 * owned here, kind fixed, no id shown.
 */
export const AudioSourceEditor = memo(function AudioSourceEditor({
  source,
  catalog,
  onCommit,
  onCancel,
}: AudioSourceEditorProps): React.JSX.Element {
  const [draft, setDraft] = useState<AudioPoolSource>(() => source);
  const patch = useCallback((p: Partial<AudioPoolSource>) => setDraft((d) => ({ ...d, ...p })), []);

  // Save guard (Path 2): mirror the server audio runnability gate — a mic without a format (or a
  // test-audio with no channels) can never be persisted (ADR-0010 — no host-side config validation).
  const missing = checkAudioSourceRunnable(draft);
  const canSave = missing.length === 0;

  return (
    <div className="editor-backdrop" role="dialog" aria-modal="true" aria-label={`Edit ${draft.name}`}>
      <div className="editor-panel editor-panel--wide">
        <div className="editor-panel__head">
          <h3 className="editor-panel__title">{draft.name}</h3>
          <span className="pool-chip pool-chip--audio">{audioSourceKindLabel(draft.kind)}</span>
          <button
            type="button"
            className="editor-panel__close"
            aria-label="Cancel"
            onClick={onCancel}
          >
            ✕
          </button>
        </div>
        <div className="editor-panel__body">
          <AudioAddressingFields
            source={draft}
            catalog={catalog}
            onChange={patch}
          />
        </div>
        <div className="editor-panel__foot">
          {!canSave && (
            <span className="editor-panel__error" role="alert">Incomplete: {missing.join(', ')}</span>
          )}
          <button type="button" className="btn" onClick={onCancel}>Cancel</button>
          <button
            type="button"
            className="btn btn--primary"
            disabled={!canSave}
            onClick={() => { if (canSave) onCommit(draft); }}
          >
            Save
          </button>
        </div>
      </div>
    </div>
  );
});
