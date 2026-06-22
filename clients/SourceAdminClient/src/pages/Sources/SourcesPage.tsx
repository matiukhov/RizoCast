/**
 * Sources tab — the Phase 10 split pools (ADR-0057 (a)): videoSources[] + audioSources[].
 *
 * Two-pool page with:
 *  - per-pool "+ Add" button → AddSourcePicker modal → SourceEditor modal → PUT config
 *  - per-source edit button → SourceEditor modal → PUT config
 *  - per-source delete button (with referential-integrity warning when the source is used
 *    by any virtual device)
 *
 * Editor state machines for video and audio pools are independent — opening the audio editor
 * does not close the video editor and vice versa (the UI only ever shows one at a time because
 * AddSourcePicker is a modal, but the state types are separate for clarity).
 *
 * Data sources:
 *  - CONFIG (useSourceConfig / useUpdateSourceConfig) — authoritative for the pool arrays we
 *    read, edit, and PUT back.
 *  - CATALOG (useCaptureCatalog) + MONITORS (useDesktopMonitors) — passed into picker/editors.
 */

import { memo, useCallback, useMemo, useState } from 'react';
import { useUpdateSourceConfig } from '../../api/queries';
import { useStateConfig, useStateCatalog, useStateMonitors } from '../../state/StateProvider';
import type {
  AudioPoolSource,
  CaptureCatalog,
  DesktopMonitor,
  SourceConfig,
  VideoPoolSource,
} from '../../api/contracts';
import { normalizeSourceConfig } from '../../lib/configDefaults';
import { audioSourceKindLabel, videoSourceKindLabel } from '../../lib/poolModel';
import { formatAudioProfile, formatVideoProfile } from '../../lib/format';
import { pushToast } from '../../lib/toast';
import { ConfirmDialog } from '../../components/ConfirmDialog';
import { PreviewImage } from '../../components/PreviewImage';
import { EditIcon, EyeIcon, TrashIcon } from '../../components/icons';
import { AddSourcePicker } from './AddSourcePicker';
import { VideoSourceEditor, AudioSourceEditor } from './SourceEditor';

// ─── Delete-confirmation state (replaces window.confirm) ──────────────────────

/** Pending destructive action surfaced by {@link ConfirmDialog}; closed = no dialog. */
type ConfirmState =
  | { open: false }
  | { open: true; title: string; message: string; warning?: string | undefined; onConfirm: () => void };

// ─── Addressing summaries (same as old read-only stubs — kept for row display) ─

/** One-line addressing summary for a video pool row (kind-specific). Null = nothing to show on the
 *  addressing line (the row name already identifies the device). */
function videoAddressingSummary(s: VideoPoolSource): string | null {
  switch (s.kind) {
    case 'local-capture':
      // Never echo the raw hardware handle: since ADR-0070 deviceId is the device.path (a long opaque
      // USB/COM string), which is an internal binding key, not for humans. The row's name (resolved from
      // the hardware map) already identifies the device; only surface the "not configured" warning.
      return s.deviceId ? null : 'no device selected';
    case 'ipcamera':
      return s.ipCamera?.url ? s.ipCamera.url : 'no URL configured';
    case 'desktop':
      return s.desktop ? `monitor ${s.desktop.monitorIndex} @ ${s.desktop.frameRate} fps` : 'no monitor configured';
    case 'test-video':
      return s.testVideo ? formatVideoProfile(s.testVideo.video) : 'no profile';
  }
}

/**
 * Video profile (resolution / frame rate / pixel format) for a video pool row, per kind. Returns
 * null when the kind has no static profile to show (the addressing line already covers it).
 */
function videoProfileSummary(s: VideoPoolSource): string | null {
  switch (s.kind) {
    case 'test-video':
      return s.testVideo ? formatVideoProfile(s.testVideo.video) : null;
    case 'local-capture':
      // Capture format is operator-selected; null until configured (runnability rejects it).
      return s.videoFormat ? formatVideoProfile(s.videoFormat) : 'format not configured';
    case 'desktop':
      // Desktop captures at native monitor resolution (resolved at runtime) — only fps is fixed here.
      return s.desktop ? `native resolution @ ${s.desktop.frameRate} fps` : null;
    case 'ipcamera':
      // Codec/format come from the camera's RTSP DESCRIBE, never config (control-vs-media plane).
      return 'profile from RTSP stream';
  }
}

/** One-line addressing summary for an audio pool row. Null = nothing to show (name identifies it). */
function audioAddressingSummary(s: AudioPoolSource): string | null {
  switch (s.kind) {
    case 'mic':
      // Show the audio profile, NOT the raw endpoint handle (ADR-0070 deviceId is the opaque WASAPI/ASIO
      // endpoint id — an internal binding key). The row name already identifies the device.
      return s.deviceId ? (s.audioFormat ? formatAudioProfile(s.audioFormat) : null) : 'no device selected';
    case 'test-audio':
      return s.testAudio ? `${s.testAudio.channelCount} channel routing tones` : 'no profile';
  }
}

// ─── Editor state machine (one per pool) ──────────────────────────────────────

/**
 * Pool editor state:
 *  - closed: no editor visible.
 *  - picking: AddSourcePicker is open (user selects hardware).
 *  - adding: AddSourcePicker handed us a draft; SourceEditor is open for the new source.
 *  - editing: SourceEditor is open for an existing source (index into the pool array).
 */
type VideoEditorState =
  | { mode: 'closed' }
  | { mode: 'picking' }
  | { mode: 'adding'; draft: VideoPoolSource }
  | { mode: 'editing'; id: string; draft: VideoPoolSource };

type AudioEditorState =
  | { mode: 'closed' }
  | { mode: 'picking' }
  | { mode: 'adding'; draft: AudioPoolSource }
  | { mode: 'editing'; id: string; draft: AudioPoolSource };

// ─── Loader shell ─────────────────────────────────────────────────────────────

/** Loader shell — gates on the config state before rendering the editable view. */
export function SourcesPage(): React.JSX.Element {
  const config = useStateConfig();

  if (config === null) {
    return <section className="page"><p className="page__hint">Connecting…</p></section>;
  }
  return (
    <section className="page">
      <SourcesView initial={config} />
    </section>
  );
}

// ─── Main view ────────────────────────────────────────────────────────────────

function SourcesView({ initial }: { initial: SourceConfig }): React.JSX.Element {
  const normalized = useMemo(() => normalizeSourceConfig(initial), [initial]);
  const update = useUpdateSourceConfig();
  const catalog: CaptureCatalog | null = useStateCatalog();
  const monitors: DesktopMonitor[] | null = useStateMonitors()?.devices ?? null;

  const [videoEditor, setVideoEditor] = useState<VideoEditorState>({ mode: 'closed' });
  const [audioEditor, setAudioEditor] = useState<AudioEditorState>({ mode: 'closed' });
  const [confirm, setConfirm] = useState<ConfirmState>({ open: false });
  // Raw per-source preview (ADR-0069): the video source whose MJPEG modal is open, by id, or null.
  // Addressed by id (not the source object) so a config refetch mid-preview re-resolves the name.
  const [previewSourceId, setPreviewSourceId] = useState<string | null>(null);

  const { videoSources, audioSources, devices } = normalized;

  // How many DISTINCT devices reference each source id (a device reusing a source in two quadrants
  // counts once). Keyed by exact source id — two same-named "Test video" sources are counted apart.
  const videoUsage = useMemo(() => {
    const m = new Map<string, number>();
    for (const d of devices) {
      for (const id of new Set(d.videoSourceIds)) m.set(id, (m.get(id) ?? 0) + 1);
    }
    return m;
  }, [devices]);
  const audioUsage = useMemo(() => {
    const m = new Map<string, number>();
    for (const d of devices) {
      for (const id of new Set(d.audioSourceIds)) m.set(id, (m.get(id) ?? 0) + 1);
    }
    return m;
  }, [devices]);

  // ── Persist helpers ─────────────────────────────────────────────────────────

  const persistSources = useCallback(
    (nextVideo: VideoPoolSource[], nextAudio: AudioPoolSource[], successMsg: string) => {
      update.mutate({ ...normalized, videoSources: nextVideo, audioSources: nextAudio }, {
        onSuccess: () => pushToast('success', successMsg),
        onError: () => pushToast('error', 'Save failed', 'Check data/logs/logs-*.log'),
      });
    },
    [normalized, update],
  );

  // ── Video pool actions ───────────────────────────────────────────────────────

  const onVideoPick = useCallback((source: VideoPoolSource | AudioPoolSource) => {
    // onPick from AddSourcePicker always yields VideoPoolSource when pool='video'.
    setVideoEditor({ mode: 'adding', draft: source as VideoPoolSource });
  }, []);

  const onVideoCommit = useCallback((source: VideoPoolSource) => {
    const next = videoEditor.mode === 'editing'
      ? videoSources.map((s) => (s.id === videoEditor.id ? source : s))
      : [...videoSources, source];
    persistSources(next, audioSources, videoEditor.mode === 'editing' ? 'Video source updated' : 'Video source added');
    setVideoEditor({ mode: 'closed' });
  }, [videoEditor, videoSources, audioSources, persistSources]);

  const onVideoDelete = useCallback((target: VideoPoolSource) => {
    // Warn if the source is referenced by any virtual device (referential integrity soft-guard).
    const refsInDevices = devices.filter((d) => d.videoSourceIds.includes(target.id));
    const warning = refsInDevices.length > 0
      ? `It is in ${refsInDevices.length} device(s): ${refsInDevices.map((d) => `"${d.name}"`).join(', ')}. It will be removed from them (they may need another source).`
      : undefined;
    setConfirm({
      open: true,
      title: 'Delete video source',
      message: `Delete source "${target.name}"?`,
      warning,
      onConfirm: () => {
        // Cascade by EXACT id: drop this source from the pool AND remove only its own id from every
        // device — never other sources (two same-named "Test video" sources have distinct ids).
        const nextVideo = videoSources.filter((s) => s.id !== target.id);
        const nextDevices = devices.map((d) =>
          d.videoSourceIds.includes(target.id)
            ? { ...d, videoSourceIds: d.videoSourceIds.filter((id) => id !== target.id) }
            : d,
        );
        update.mutate(
          { ...normalized, videoSources: nextVideo, audioSources, devices: nextDevices },
          {
            onSuccess: () => pushToast('success', 'Video source deleted'),
            onError: () => pushToast('error', 'Save failed', 'Check data/logs/logs-*.log'),
          },
        );
        setConfirm({ open: false });
      },
    });
  }, [videoSources, audioSources, devices, normalized, update]);

  // ── Audio pool actions ───────────────────────────────────────────────────────

  const onAudioPick = useCallback((source: VideoPoolSource | AudioPoolSource) => {
    setAudioEditor({ mode: 'adding', draft: source as AudioPoolSource });
  }, []);

  const onAudioCommit = useCallback((source: AudioPoolSource) => {
    const next = audioEditor.mode === 'editing'
      ? audioSources.map((s) => (s.id === audioEditor.id ? source : s))
      : [...audioSources, source];
    persistSources(videoSources, next, audioEditor.mode === 'editing' ? 'Audio source updated' : 'Audio source added');
    setAudioEditor({ mode: 'closed' });
  }, [audioEditor, videoSources, audioSources, persistSources]);

  const onAudioDelete = useCallback((target: AudioPoolSource) => {
    const refsInDevices = devices.filter((d) => d.audioSourceIds.includes(target.id));
    const warning = refsInDevices.length > 0
      ? `It is in ${refsInDevices.length} device(s): ${refsInDevices.map((d) => `"${d.name}"`).join(', ')}. It will be removed from them.`
      : undefined;
    setConfirm({
      open: true,
      title: 'Delete audio source',
      message: `Delete source "${target.name}"?`,
      warning,
      onConfirm: () => {
        // Cascade by EXACT id (see onVideoDelete): drop from the pool + remove only this id from devices.
        const nextAudio = audioSources.filter((s) => s.id !== target.id);
        const nextDevices = devices.map((d) =>
          d.audioSourceIds.includes(target.id)
            ? { ...d, audioSourceIds: d.audioSourceIds.filter((id) => id !== target.id) }
            : d,
        );
        update.mutate(
          { ...normalized, videoSources, audioSources: nextAudio, devices: nextDevices },
          {
            onSuccess: () => pushToast('success', 'Audio source deleted'),
            onError: () => pushToast('error', 'Save failed', 'Check data/logs/logs-*.log'),
          },
        );
        setConfirm({ open: false });
      },
    });
  }, [videoSources, audioSources, devices, normalized, update]);

  // ── Render ───────────────────────────────────────────────────────────────────

  return (
    <>
      {/* ── Video pool ── */}
      <div className="pool-toolbar">
        <h2 className="pool-toolbar__title">Video sources</h2>
        <button
          type="button"
          className="btn btn--primary"
          onClick={() => setVideoEditor({ mode: 'picking' })}
        >
          + Create video source
        </button>
      </div>

      {videoSources.length === 0 ? (
        <p className="page__hint pool-empty">No video sources in the pool yet.</p>
      ) : (
        <ul className="pool-list">
          {videoSources.map((s) => (
            <VideoSourceRow
              key={s.id}
              source={s}
              usage={videoUsage.get(s.id) ?? 0}
              onPreview={() => setPreviewSourceId(s.id)}
              onEdit={() => setVideoEditor({ mode: 'editing', id: s.id, draft: s })}
              onDelete={() => onVideoDelete(s)}
            />
          ))}
        </ul>
      )}

      {/* ── Audio pool ── */}
      <div className="pool-toolbar">
        <h2 className="pool-toolbar__title">Audio sources</h2>
        <button
          type="button"
          className="btn btn--primary"
          onClick={() => setAudioEditor({ mode: 'picking' })}
        >
          + Create audio source
        </button>
      </div>

      {audioSources.length === 0 ? (
        <p className="page__hint pool-empty">No audio sources in the pool yet.</p>
      ) : (
        <ul className="pool-list">
          {audioSources.map((s) => (
            <AudioSourceRow
              key={s.id}
              source={s}
              usage={audioUsage.get(s.id) ?? 0}
              onEdit={() => setAudioEditor({ mode: 'editing', id: s.id, draft: s })}
              onDelete={() => onAudioDelete(s)}
            />
          ))}
        </ul>
      )}

      {/* ── Video pool modals ── */}
      {videoEditor.mode === 'picking' && (
        <AddSourcePicker
          pool="video"
          videoSources={videoSources}
          audioSources={audioSources}
          catalog={catalog}
          monitors={monitors}
          onPick={onVideoPick}
          onCancel={() => setVideoEditor({ mode: 'closed' })}
        />
      )}
      {(videoEditor.mode === 'adding' || videoEditor.mode === 'editing') && (
        <VideoSourceEditor
          source={videoEditor.draft}
          catalog={catalog}
          monitors={monitors}
          onCommit={onVideoCommit}
          onCancel={() => setVideoEditor({ mode: 'closed' })}
        />
      )}

      {/* ── Audio pool modals ── */}
      {audioEditor.mode === 'picking' && (
        <AddSourcePicker
          pool="audio"
          videoSources={videoSources}
          audioSources={audioSources}
          catalog={catalog}
          monitors={monitors}
          onPick={onAudioPick}
          onCancel={() => setAudioEditor({ mode: 'closed' })}
        />
      )}
      {(audioEditor.mode === 'adding' || audioEditor.mode === 'editing') && (
        <AudioSourceEditor
          source={audioEditor.draft}
          catalog={catalog}
          onCommit={onAudioCommit}
          onCancel={() => setAudioEditor({ mode: 'closed' })}
        />
      )}

      {/* ── Delete confirmation (shared, replaces window.confirm) ── */}
      {confirm.open && (
        <ConfirmDialog
          title={confirm.title}
          message={confirm.message}
          warning={confirm.warning}
          onConfirm={confirm.onConfirm}
          onCancel={() => setConfirm({ open: false })}
        />
      )}

      {/* ── Raw per-source preview modal (ADR-0069) ──
          Closing it (× / backdrop) unmounts PreviewImage → its MJPEG teardown cancels the Chrome
          socket and releases the source acquire (15 s grace). Re-resolve by id every render so a
          source renamed/deleted in another tab closes the modal instead of previewing a stale name. */}
      {previewSourceId !== null && (() => {
        const previewSource = videoSources.find((s) => s.id === previewSourceId);
        if (previewSource === undefined) return null;
        return (
          <div className="editor-backdrop" role="presentation" onClick={() => setPreviewSourceId(null)}>
            <div
              className="editor-panel editor-panel--wide"
              role="dialog"
              aria-modal="true"
              aria-label={`Preview: ${previewSource.name}`}
              onClick={(e) => e.stopPropagation()}
            >
              <div className="editor-panel__head">
                <h2 className="editor-panel__title">Preview · {previewSource.name}</h2>
                <button type="button" className="editor-panel__close" aria-label="Close" onClick={() => setPreviewSourceId(null)}>
                  ×
                </button>
              </div>
              <div className="editor-panel__body">
                {/* Raw source signal — before device composition/processing (no blur/overlay). */}
                <PreviewImage endpoint={`/api/sources/${previewSourceId}/preview`} label={previewSource.name} />
              </div>
            </div>
          </div>
        );
      })()}
    </>
  );
}

// ─── Row components (memo-wrapped to prevent re-renders from parent state changes) ─

interface VideoSourceRowProps {
  source: VideoPoolSource;
  /** Number of distinct devices referencing this source (0 = unused). */
  usage: number;
  onPreview: () => void;
  onEdit: () => void;
  onDelete: () => void;
}

/** Memo-wrapped video pool row — stable unless the source object, usage, or handlers change. */
const VideoSourceRow = memo(function VideoSourceRow({
  source,
  usage,
  onPreview,
  onEdit,
  onDelete,
}: VideoSourceRowProps): React.JSX.Element {
  return (
    <li className="pool-row">
      <div className="pool-row__main">
        <div className="pool-row__heading">
          <span className="pool-row__name">{source.name}</span>
          <span className="pool-chip">{videoSourceKindLabel(source.kind)}</span>
          <span className="pool-row__usage">{usage > 0 ? `in ${usage} device${usage === 1 ? '' : 's'}` : 'unused'}</span>
        </div>
        {videoAddressingSummary(source) !== null && (
          <div className="pool-row__addr">{videoAddressingSummary(source)}</div>
        )}
        {/* Video profile (resolution/fps/format) — task J: surfaced per kind below the addressing line. */}
        {videoProfileSummary(source) !== null && (
          <div className="pool-row__profile">{videoProfileSummary(source)}</div>
        )}
      </div>
      <div className="pool-row__actions">
        {/* Raw MJPEG preview of this source's signal (ADR-0069) — works whether or not a device
            already mounts it (shared fan-out). The server gates runnability (404/409); a misconfigured
            source surfaces the stall banner inside the modal. */}
        <button type="button" className="btn-icon" aria-label={`Preview ${source.name}`} title="Preview" onClick={onPreview}>
          <EyeIcon />
        </button>
        <button type="button" className="btn-icon" aria-label={`Edit ${source.name}`} title="Edit" onClick={onEdit}>
          <EditIcon />
        </button>
        <button type="button" className="btn-icon btn-icon--danger" aria-label={`Delete ${source.name}`} title="Delete" onClick={onDelete}>
          <TrashIcon />
        </button>
      </div>
    </li>
  );
});

interface AudioSourceRowProps {
  source: AudioPoolSource;
  /** Number of distinct devices referencing this source (0 = unused). */
  usage: number;
  onEdit: () => void;
  onDelete: () => void;
}

/** Memo-wrapped audio pool row — symmetric to VideoSourceRow. */
const AudioSourceRow = memo(function AudioSourceRow({
  source,
  usage,
  onEdit,
  onDelete,
}: AudioSourceRowProps): React.JSX.Element {
  return (
    <li className="pool-row">
      <div className="pool-row__main">
        <div className="pool-row__heading">
          <span className="pool-row__name">{source.name}</span>
          <span className="pool-chip pool-chip--audio">
            {audioSourceKindLabel(source.kind)}
            {source.kind === 'mic' && source.audioFormat?.channelCount ? ` · ${source.audioFormat.channelCount}ch` : ''}
          </span>
          <span className="pool-row__usage">{usage > 0 ? `in ${usage} device${usage === 1 ? '' : 's'}` : 'unused'}</span>
        </div>
        {audioAddressingSummary(source) !== null && (
          <div className="pool-row__addr">{audioAddressingSummary(source)}</div>
        )}
      </div>
      <div className="pool-row__actions">
        <button type="button" className="btn-icon" aria-label={`Edit ${source.name}`} title="Edit" onClick={onEdit}>
          <EditIcon />
        </button>
        <button type="button" className="btn-icon btn-icon--danger" aria-label={`Delete ${source.name}`} title="Delete" onClick={onDelete}>
          <TrashIcon />
        </button>
      </div>
    </li>
  );
});
