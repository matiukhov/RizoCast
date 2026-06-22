/**
 * Devices tab — the Phase 10 virtual devices (ADR-0044). Lists every {@link VirtualDevice} with
 * its layout, derived mount URL `/devices/<name>`, and its live/idle runtime status. Non-runnable
 * devices surface their `missingFields` from `GET /api/devices` (the runtime gate, ADR-0010).
 * Create / edit / delete go through the full-document `PUT /api/config` (there is no per-device
 * write path); the editor is the distinctive {@link DeviceEditor} holding its own draft so a
 * keystroke in it never re-renders this list.
 *
 * W10.10 J2: each device card has an expandable preview+levels panel that mounts
 * {@link DevicePreviewImage} (MJPEG, device-scoped URL, explicit teardown on collapse) and
 * {@link DeviceLevelsPoll} (5 Hz setInterval — NOT TanStack Query, rate too high for cache).
 * Expanded state is local (`expandedPreviews: Set<string>`) — the <img> MUST NOT remount on
 * DeviceEditor draft changes, so the expanded flag lives here, not inside the editor.
 *
 * Two data sources: the CONFIG (authoritative for the device objects we edit + PUT) and the
 * DEVICES projection (authoritative for `runnable`/`missingFields`/`mountPath`, keyed by name).
 */

import { useCallback, useMemo, useState } from 'react';
import { useUpdateSourceConfig } from '../../api/queries';
import { useDeviceRuntimeMap, useStateConfig, useStateDevices } from '../../state/StateProvider';
import type { AudioPoolSource, DeviceListEntry, SourceConfig, VideoPoolSource, VirtualDevice } from '../../api/contracts';
import { normalizeSourceConfig } from '../../lib/configDefaults';
import { computedLayout, layoutLabel } from '../../lib/poolModel';
import { LevelsMeter } from '../Preview/LevelsMeter';
import { DeviceEditor } from './DeviceEditor';
import { DeviceLevelsPoll } from './DeviceLevelsPoll';
import { DevicePreviewImage } from './DevicePreviewImage';
import { pushToast } from '../../lib/toast';
import { copyText } from '../../lib/clipboard';
import { ConfirmDialog } from '../../components/ConfirmDialog';
import { ClipboardIcon, EditIcon, TrashIcon } from '../../components/icons';

/** Total audio channel count across all of a device's audio sources (0 when it carries no audio).
 *  Resolves each source's channel count against the pool and sums them — the device card surfaces the
 *  aggregate channel count (operator preference), not source/track counts. */
function deviceAudioChannels(device: VirtualDevice, audioSources: AudioPoolSource[]): number {
  return device.audioSourceIds.reduce((total, id) => {
    const s = audioSources.find((x) => x.id === id);
    if (!s) return total;
    if (s.kind === 'mic') return total + (s.audioFormat?.channelCount ?? 1);
    if (s.kind === 'test-audio') return total + (s.testAudio?.channelCount ?? 2);
    return total;
  }, 0);
}

/** Copy-to-clipboard button for a device's RTSP mount URL (per-card transient "copied" state). */
function MountCopyButton({ url }: { url: string }): React.JSX.Element {
  const [copied, setCopied] = useState(false);
  const onCopy = (): void => {
    void copyText(url).then((ok) => {
      if (ok) { setCopied(true); window.setTimeout(() => setCopied(false), 1500); }
      else pushToast('error', 'Copy failed', 'Copy the URL manually');
    });
  };
  return (
    <button
      type="button"
      className="btn-icon"
      onClick={onCopy}
      title={copied ? 'Copied' : 'Copy mount URL'}
      aria-label={copied ? 'Copied' : 'Copy mount URL'}
    >
      <ClipboardIcon checked={copied} />
    </button>
  );
}

/** Pending delete surfaced by {@link ConfirmDialog}; closed = no dialog. */
type ConfirmState = { open: false } | { open: true; message: string; onConfirm: () => void };

/** Loader shell — gates on config (the editor needs the pool sources to build a device). */
export function DevicesPage(): React.JSX.Element {
  const config = useStateConfig();

  if (config === null) {
    return <section className="page"><p className="page__hint">Connecting…</p></section>;
  }
  return (
    <section className="page">
      <DevicesView initial={config} />
    </section>
  );
}

type EditorState = { mode: 'closed' } | { mode: 'add' } | { mode: 'edit'; id: string };

function DevicesView({ initial }: { initial: SourceConfig }): React.JSX.Element {
  const normalized = useMemo(() => normalizeSourceConfig(initial), [initial]);
  const update = useUpdateSourceConfig();
  // Server-derived runnability/mount, keyed by device name (the mount segment is the name).
  const devicesState = useStateDevices();
  const deviceRuntime = useDeviceRuntimeMap();
  const [editor, setEditor] = useState<EditorState>({ mode: 'closed' });
  const [confirm, setConfirm] = useState<ConfirmState>({ open: false });

  // Name of the device whose preview/levels MODAL is open (null = none). Closing the modal unmounts
  // DevicePreviewImage — its MJPEG teardown on unmount is critical (Chrome keeps the HTTP socket alive
  // otherwise; see DevicePreviewImage.tsx WHY comment).
  const [previewName, setPreviewName] = useState<string | null>(null);

  const devices = normalized.devices;
  // RTSP mount URL parts (scheme follows TLS; 0.0.0.0 shown as "host"). One device per /devices/<name>.
  const rtspScheme = normalized.tls != null ? 'rtsps' : 'rtsp';
  const rtspPort = normalized.rtsp.port;
  const rtspHost = normalized.listener.bindAddress === '0.0.0.0' ? 'host' : normalized.listener.bindAddress;

  const entryByName = useMemo(() => {
    const map = new Map<string, DeviceListEntry>();
    for (const e of devicesState?.devices ?? []) map.set(e.device.name, e);
    return map;
  }, [devicesState]);

  const persistDevices = useCallback(
    (next: VirtualDevice[], successMsg: string) => {
      update.mutate({ ...normalized, devices: next }, {
        onSuccess: () => pushToast('success', successMsg),
        onError: () => pushToast('error', 'Save failed', 'Check data/logs/logs-*.log'),
      });
    },
    [normalized, update],
  );

  // Create a NEW video pool source from inside the device editor (mirrors the Sources tab add-flow):
  // append it to videoSources and PUT the full config. The device draft (which already holds the new
  // id) is saved separately on the editor's own Save — pool sources and devices are independent arrays.
  const onCreateVideoSource = useCallback(
    (src: VideoPoolSource) => {
      update.mutate(
        { ...normalized, videoSources: [...normalized.videoSources, src] },
        {
          onSuccess: () => pushToast('success', 'Video source added to pool'),
          onError: () => pushToast('error', 'Save failed', 'Check data/logs/logs-*.log'),
        },
      );
    },
    [normalized, update],
  );

  // Audio counterpart of onCreateVideoSource — append a new audio pool source + PUT.
  const onCreateAudioSource = useCallback(
    (src: AudioPoolSource) => {
      update.mutate(
        { ...normalized, audioSources: [...normalized.audioSources, src] },
        {
          onSuccess: () => pushToast('success', 'Audio source added to pool'),
          onError: () => pushToast('error', 'Save failed', 'Check data/logs/logs-*.log'),
        },
      );
    },
    [normalized, update],
  );

  const onCommit = useCallback(
    (device: VirtualDevice) => {
      const next = editor.mode === 'edit'
        ? devices.map((d) => (d.id === editor.id ? device : d)) // map by id; a rename still hits the right slot
        : (() => {
            const dup = devices.findIndex((d) => d.id === device.id);
            return dup >= 0 ? devices.map((d, i) => (i === dup ? device : d)) : [...devices, device];
          })();
      persistDevices(next, editor.mode === 'edit' ? 'Device updated' : 'Device created');
      setEditor({ mode: 'closed' });
    },
    [devices, editor, persistDevices],
  );

  const onDelete = useCallback(
    (target: VirtualDevice) => {
      setConfirm({
        open: true,
        message: `Delete device "${target.name}" (mount /devices/${target.name})?`,
        onConfirm: () => {
          // Close the preview modal if it was showing the deleted device (closes its MJPEG socket first).
          setPreviewName((cur) => (cur === target.name ? null : cur));
          persistDevices(devices.filter((d) => d.id !== target.id), 'Device deleted');
          setConfirm({ open: false });
        },
      });
    },
    [devices, persistDevices],
  );

  const takenNames = useMemo(() => devices.map((d) => d.name), [devices]);
  const editingDevice = editor.mode === 'edit' ? devices.find((d) => d.id === editor.id) ?? null : null;

  return (
    <>
      <div className="pool-toolbar">
        <h2 className="pool-toolbar__title">Virtual devices</h2>
        <button type="button" className="btn btn--primary" onClick={() => setEditor({ mode: 'add' })}>
          + Create device
        </button>
      </div>

      {devices.length === 0 ? (
        <p className="page__hint pool-empty">
          No devices yet. A device composes 1–4 pool sources into a grid and publishes it at its own
          RTSP mount <code>/devices/&lt;name&gt;</code>.
        </p>
      ) : (
        <ul className="pool-list">
          {devices.map((d) => {
            const entry = entryByName.get(d.name);
            const mountPath = entry?.mountPath ?? `/devices/${d.name}`;
            const mountUrl = `${rtspScheme}://${rtspHost}:${rtspPort}${mountPath}`;
            const audioChannels = deviceAudioChannels(d, normalized.audioSources);
            const rt = deviceRuntime[d.name];
            return (
              <li key={d.id} className="pool-row device-card">
                <div className="pool-row__main">
                  {/* Header: name (headline) + mount URL inline to its right (quieter, secondary), then
                      runtime status pushed to the far right. */}
                  <div className="device-card__head">
                    <span className="device-row__name">{d.name}</span>
                    <code className="device-row__mount">{mountUrl}</code>
                    <MountCopyButton url={mountUrl} />
                    <div className="device-card__status">
                      <span
                        className={`device-runtime device-runtime--${rt?.active ? 'live' : 'idle'}`}
                        title={rt?.active ? 'Streaming' : 'Idle'}
                      >
                        <span className="device-runtime__dot" />
                        <span className="device-runtime__state">{rt?.active ? 'live' : 'idle'}</span>
                        <span className="device-runtime__viewers">{rt?.viewers ?? 0} {(rt?.viewers ?? 0) === 1 ? 'viewer' : 'viewers'}</span>
                      </span>
                    </div>
                  </div>
                  {/* Spec rows: a labelled VIDEO / AUDIO pair so output config never blends into the
                      identity/status lines. Video row is omitted for an audio-only device (ADR-0058),
                      which has no compositor/encode lane. */}
                  <dl className="device-card__specs">
                    {d.videoSourceIds.length > 0 && (
                      <div className="device-spec">
                        <dt className="device-spec__label">Video</dt>
                        <dd className="device-spec__value">
                          {layoutLabel(computedLayout(d.videoSourceIds.length))}
                          {' · '}{d.output.width}×{d.output.height} @ {d.video.frameRateFps} fps
                          {' · '}{d.video.codec === 'av1' ? 'AV1' : 'H.264'}
                          {' · '}{d.video.bitrateKbps} kbps
                        </dd>
                      </div>
                    )}
                    <div className="device-spec">
                      <dt className="device-spec__label">Audio</dt>
                      <dd className="device-spec__value">
                        {audioChannels === 0 ? (
                          <span className="device-spec__muted">None</span>
                        ) : (
                          <>
                            {audioChannels}ch
                            {' · '}{d.audio.codec === 'opus' ? 'Opus' : 'AAC'}
                            {' · '}{d.audio.bitrateKbps} kbps
                            {/* Opus output is always 48 kHz (ADR-0051/0068) regardless of the stored value. */}
                            {' · '}{((d.audio.codec === 'opus' ? 48000 : d.audio.sampleRate) / 1000).toLocaleString(undefined, { maximumFractionDigits: 3 })} kHz
                          </>
                        )}
                      </dd>
                    </div>
                  </dl>
                  {entry !== undefined && !entry.runnable && entry.missingFields.length > 0 && (
                    <div className="pool-row__missing" title={entry.missingFields.join(', ')}>
                      {entry.missingFields.slice(0, 3).join(' · ')}
                      {entry.missingFields.length > 3 ? ` · +${entry.missingFields.length - 3} more` : ''}
                    </div>
                  )}
                </div>
                <div className="pool-row__actions">
                  {/* Preview opens a modal (DevicePreviewImage + DeviceLevelsPoll); closing it unmounts
                      them — the MJPEG teardown there is the critical path for releasing the server's
                      preview lifecycle handle. */}
                  <button
                    type="button"
                    className="btn"
                    onClick={() => setPreviewName(d.name)}
                    title="Open preview & levels"
                  >
                    Preview
                  </button>
                  <button type="button" className="btn-icon" aria-label={`Edit ${d.name}`} title="Edit" onClick={() => setEditor({ mode: 'edit', id: d.id })}>
                    <EditIcon />
                  </button>
                  <button type="button" className="btn-icon btn-icon--danger" aria-label={`Delete ${d.name}`} title="Delete" onClick={() => onDelete(d)}>
                    <TrashIcon />
                  </button>
                </div>
              </li>
            );
          })}
        </ul>
      )}

      {editor.mode !== 'closed' && (
        <DeviceEditor
          initial={editingDevice}
          config={normalized}
          takenNames={takenNames.filter((n) => n !== editingDevice?.name)}
          onCommit={onCommit}
          onCreateVideoSource={onCreateVideoSource}
          onCreateAudioSource={onCreateAudioSource}
          onCancel={() => setEditor({ mode: 'closed' })}
        />
      )}

      {confirm.open && (
        <ConfirmDialog
          title="Delete device"
          message={confirm.message}
          onConfirm={confirm.onConfirm}
          onCancel={() => setConfirm({ open: false })}
        />
      )}

      {/* Preview + levels modal. Closing it (× / backdrop) unmounts DevicePreviewImage → its MJPEG
          teardown cancels the Chrome socket and releases the server's preview lifecycle handle.
          For an audio-only device (0 video, ADR-0058) the modal is levels-only — DevicePreviewImage
          is NOT mounted (the server has no MJPEG branch / preview endpoint returns 409
          device_video_absent), so there is no socket to open or tear down. */}
      {previewName !== null && (() => {
        // Resolve the device by name every render: if it vanished (renamed/deleted in another tab → a
        // config refetch dropped the old name) render nothing so the modal closes rather than guessing
        // audio-only from a missing entry and showing the wrong (image-less) panel for a video device.
        const previewDevice = devices.find((d) => d.name === previewName);
        if (previewDevice === undefined) return null;
        const audioOnly = previewDevice.videoSourceIds.length === 0;
        return (
        <div className="editor-backdrop" role="presentation" onClick={() => setPreviewName(null)}>
          <div
            className="editor-panel editor-panel--wide"
            role="dialog"
            aria-modal="true"
            aria-label={`Preview: ${previewName}`}
            onClick={(e) => e.stopPropagation()}
          >
            <div className="editor-panel__head">
              <h2 className="editor-panel__title">Preview · {previewName}</h2>
              <button type="button" className="editor-panel__close" aria-label="Close" onClick={() => setPreviewName(null)}>
                ×
              </button>
            </div>
            <div className="editor-panel__body">
              {audioOnly ? (
                <p className="field__hint" style={{ textAlign: 'center' }}>Audio-only — no video preview.</p>
              ) : (
                <DevicePreviewImage deviceName={previewName} />
              )}
              <DeviceLevelsPoll
                deviceName={previewName}
                render={(levels) => <LevelsMeter levels={levels} />}
              />
            </div>
          </div>
        </div>
        );
      })()}
    </>
  );
}
