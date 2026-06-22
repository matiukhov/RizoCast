/**
 * Modal picker that creates a new VideoPoolSource or AudioPoolSource and hands it to the caller
 * (who then opens the SourceEditor so the operator can review/adjust before committing).
 *
 * Pool selection is fixed by the `pool` prop — one picker instance covers one pool at a time.
 * Hardware devices already present in the pool are hidden (de-dup by deviceId / monitorIndex —
 * ADR-0057 (g): the operator cannot add the same camera/mic/monitor twice).
 *
 * Identity rules (ADR-0057 (g)): ids are auto-generated (`vs-`/`as-` + 4 hex via generateSourceId);
 * names come from the hardware map (displayName / derived from URL hostname / "Test video/audio N").
 * The operator never types either.
 */

import { memo, useCallback, useState } from 'react';
import type { AudioFormat, AudioPoolSource, CaptureCatalog, DesktopMonitor, VideoFormat, VideoPoolSource } from '../../api/contracts';
import { generateSourceId, newVideoPoolSource, newAudioPoolSource } from '../../lib/poolModel';
import { DESKTOP_DEFAULT, IP_CAMERA_DEFAULT, TEST_AUDIO_DEFAULT } from '../../lib/configDefaults';
import { resolveTestProfile } from '../../lib/testProfiles';

interface AddSourcePickerProps {
  pool: 'video' | 'audio';
  /** Existing video sources — used to de-dup cameras and monitors already in the pool. */
  videoSources: VideoPoolSource[];
  /** Existing audio sources — used to de-dup mics already in the pool. */
  audioSources: AudioPoolSource[];
  /** Hardware catalog; null = still loading. */
  catalog: CaptureCatalog | null;
  /** Desktop monitor list; null = still loading. Only relevant when pool='video'. */
  monitors: DesktopMonitor[] | null;
  /** Called with the freshly constructed source; parent opens SourceEditor on it. */
  onPick: (source: VideoPoolSource | AudioPoolSource) => void;
  onCancel: () => void;
}

/**
 * Hardware-scoped modal add-picker. Lists available hardware items for the target pool,
 * filters out already-added devices, and builds the new source object with auto-generated
 * id and hardware-map name before calling onPick.
 *
 * IP camera option uses an inline URL input rather than a catalog entry (cameras are not
 * enumerable — the operator types the RTSP URL once, and the hostname becomes the name).
 */
export const AddSourcePicker = memo(function AddSourcePicker({
  pool,
  videoSources,
  audioSources,
  catalog,
  monitors,
  onPick,
  onCancel,
}: AddSourcePickerProps): React.JSX.Element {
  const allIds = [...videoSources.map((s) => s.id), ...audioSources.map((s) => s.id)];

  return (
    <div className="editor-backdrop" role="dialog" aria-modal="true" aria-label="Create source">
      <div className="editor-panel">
        <div className="editor-panel__head">
          <h3 className="editor-panel__title">
            {pool === 'video' ? 'Create video source' : 'Create audio source'}
          </h3>
          <button type="button" className="editor-panel__close" aria-label="Cancel" onClick={onCancel}>
            ✕
          </button>
        </div>
        <div className="editor-panel__body">
          <p className="field__hint picker-hint">
            {pool === 'video'
              ? 'Pick a camera, screen, IP camera or test pattern — you can adjust it next.'
              : 'Pick a microphone or test audio — you can adjust it next.'}
          </p>
          {pool === 'video' ? (
            <VideoPicker
              videoSources={videoSources}
              catalog={catalog}
              monitors={monitors}
              allIds={allIds}
              onPick={onPick}
            />
          ) : (
            <AudioPicker
              audioSources={audioSources}
              catalog={catalog}
              allIds={allIds}
              onPick={onPick}
            />
          )}
        </div>
        <div className="editor-panel__foot">
          <button type="button" className="btn" onClick={onCancel}>
            Cancel
          </button>
        </div>
      </div>
    </div>
  );
});

// ─── Video picker ─────────────────────────────────────────────────────────────

interface VideoPickerProps {
  videoSources: VideoPoolSource[];
  catalog: CaptureCatalog | null;
  monitors: DesktopMonitor[] | null;
  allIds: string[];
  onPick: (source: VideoPoolSource) => void;
}

/**
 * Options for the video pool: local cameras, desktop monitors, IP camera (URL input),
 * and test video. Cameras/monitors already in the pool are filtered out.
 */
const VideoPicker = memo(function VideoPicker({
  videoSources,
  catalog,
  monitors,
  allIds,
  onPick,
}: VideoPickerProps): React.JSX.Element {
  const [ipUrl, setIpUrl] = useState('');
  const [showIpInput, setShowIpInput] = useState(false);

  // deviceIds already in the video pool — used to hide duplicate cameras.
  const usedDeviceIds = new Set(videoSources.filter((s) => s.kind === 'local-capture').map((s) => s.deviceId ?? ''));
  // monitorIndexes already in the video pool — used to hide duplicate monitors.
  const usedMonitorIndexes = new Set(
    videoSources.filter((s) => s.kind === 'desktop').map((s) => s.desktop?.monitorIndex ?? -999),
  );

  const availableCameras = (catalog?.video.devices ?? []).filter((d) => !usedDeviceIds.has(d.id));
  const availableMonitors = (monitors ?? []).filter((m) => !usedMonitorIndexes.has(m.index));

  const nextTestN = useCallback((): number => {
    // Find the lowest N not yet claimed by a "Test video N" source.
    const used = new Set(
      videoSources
        .filter((s) => s.kind === 'test-video')
        .map((s) => {
          const m = s.name.match(/^Test video (\d+)$/);
          return m ? Number(m[1]) : null;
        })
        .filter((n): n is number => n !== null),
    );
    let n = 1;
    while (used.has(n)) n++;
    return n;
  }, [videoSources]);

  const pickCamera = useCallback((deviceId: string, displayName: string, firstFormat: VideoFormat | null) => {
    const id = generateSourceId('vs', allIds);
    const src = newVideoPoolSource('local-capture', id, displayName);
    onPick({
      ...src,
      deviceId,
      videoFormat: firstFormat ? { ...firstFormat } : null,
    });
  }, [allIds, onPick]);

  const pickMonitor = useCallback((monitor: DesktopMonitor) => {
    const id = generateSourceId('vs', allIds);
    const src = newVideoPoolSource('desktop', id, monitor.displayName);
    onPick({
      ...src,
      desktop: { ...DESKTOP_DEFAULT, monitorIndex: monitor.index },
    });
  }, [allIds, onPick]);

  const pickIpCamera = useCallback(() => {
    const trimmed = ipUrl.trim();
    if (!trimmed) return;
    let name: string;
    try {
      name = new URL(trimmed).hostname;
    } catch {
      name = trimmed;
    }
    const id = generateSourceId('vs', allIds);
    const src = newVideoPoolSource('ipcamera', id, name);
    onPick({
      ...src,
      ipCamera: { ...IP_CAMERA_DEFAULT, url: trimmed },
    });
  }, [ipUrl, allIds, onPick]);

  const pickTestVideo = useCallback(() => {
    const n = nextTestN();
    const id = generateSourceId('vs', allIds);
    const src = newVideoPoolSource('test-video', id, `Test video ${n}`);
    onPick({
      ...src,
      testVideo: { video: resolveTestProfile('720p30') },
    });
  }, [allIds, nextTestN, onPick]);

  const loading = catalog === null || monitors === null;

  if (loading) {
    return <p className="page__hint">Loading…</p>;
  }

  return (
    <ul className="picker-list">
      {availableCameras.map((d) => (
        <li key={d.id} className="picker-item">
          <button
            type="button"
            className="picker-item__btn"
            onClick={() => pickCamera(d.id, d.displayName, d.formats[0] ?? null)}
          >
            <span className="picker-item__label">{d.displayName}</span>
            <span className="pool-chip">Local capture</span>
          </button>
        </li>
      ))}

      {availableMonitors.map((m) => (
        <li key={m.index} className="picker-item">
          <button
            type="button"
            className="picker-item__btn"
            onClick={() => pickMonitor(m)}
          >
            <span className="picker-item__label">
              {m.displayName}
              {' '}
              <span className="picker-item__hint">
                {m.width}×{m.height}{m.primary ? ' · primary' : ''}
              </span>
            </span>
            <span className="pool-chip">Desktop / screen</span>
          </button>
        </li>
      ))}

      <li className="picker-item">
        {showIpInput ? (
          <div className="picker-item__inline">
            <input
              type="text"
              className="picker-item__url"
              value={ipUrl}
              placeholder="rtsp://192.168.1.10:554/stream"
              autoFocus
              onChange={(e) => setIpUrl(e.target.value)}
              onKeyDown={(e) => { if (e.key === 'Enter') pickIpCamera(); if (e.key === 'Escape') setShowIpInput(false); }}
            />
            <button type="button" className="btn btn--primary" onClick={pickIpCamera} disabled={!ipUrl.trim()}>
              Add
            </button>
            <button type="button" className="btn" onClick={() => setShowIpInput(false)}>
              Cancel
            </button>
          </div>
        ) : (
          <button type="button" className="picker-item__btn" onClick={() => setShowIpInput(true)}>
            <span className="picker-item__label">IP camera…</span>
            <span className="pool-chip">IP camera (RTSP)</span>
          </button>
        )}
      </li>

      <li className="picker-item">
        <button type="button" className="picker-item__btn" onClick={pickTestVideo}>
          <span className="picker-item__label">Test video source</span>
          <span className="pool-chip">Test video</span>
        </button>
      </li>
    </ul>
  );
});

// ─── Audio picker ─────────────────────────────────────────────────────────────

interface AudioPickerProps {
  audioSources: AudioPoolSource[];
  catalog: CaptureCatalog | null;
  allIds: string[];
  onPick: (source: AudioPoolSource) => void;
}

/**
 * Options for the audio pool: local microphones and test audio. Mics already in the pool are
 * filtered out by deviceId.
 */
const AudioPicker = memo(function AudioPicker({
  audioSources,
  catalog,
  allIds,
  onPick,
}: AudioPickerProps): React.JSX.Element {
  const usedMicIds = new Set(audioSources.filter((s) => s.kind === 'mic').map((s) => s.deviceId ?? ''));
  const availableMics = (catalog?.audio.devices ?? []).filter((d) => !usedMicIds.has(d.id));

  const nextTestN = useCallback((): number => {
    const used = new Set(
      audioSources
        .filter((s) => s.kind === 'test-audio')
        .map((s) => {
          const m = s.name.match(/^Test audio (\d+)$/);
          return m ? Number(m[1]) : null;
        })
        .filter((n): n is number => n !== null),
    );
    let n = 1;
    while (used.has(n)) n++;
    return n;
  }, [audioSources]);

  const pickMic = useCallback((deviceId: string, displayName: string, firstFormat: AudioFormat | null) => {
    const id = generateSourceId('as', allIds);
    const src = newAudioPoolSource('mic', id, displayName);
    onPick({
      ...src,
      deviceId,
      audioFormat: firstFormat ? { ...firstFormat } : null,
    });
  }, [allIds, onPick]);

  const pickTestAudio = useCallback(() => {
    const n = nextTestN();
    const id = generateSourceId('as', allIds);
    const src = newAudioPoolSource('test-audio', id, `Test audio ${n}`);
    onPick({ ...src, testAudio: { ...TEST_AUDIO_DEFAULT } });
  }, [allIds, nextTestN, onPick]);

  if (catalog === null) {
    return <p className="page__hint">Loading…</p>;
  }

  return (
    <ul className="picker-list">
      {availableMics.map((d) => (
        <li key={d.id} className="picker-item">
          <button
            type="button"
            className="picker-item__btn"
            onClick={() => pickMic(d.id, d.displayName, d.formats[0] ?? null)}
          >
            <span className="picker-item__label">{d.displayName}</span>
            <span className="pool-chip pool-chip--audio">Microphone</span>
          </button>
        </li>
      ))}

      <li className="picker-item">
        <button type="button" className="picker-item__btn" onClick={pickTestAudio}>
          <span className="picker-item__label">Test audio source</span>
          <span className="pool-chip pool-chip--audio">Test audio</span>
        </button>
      </li>
    </ul>
  );
});
