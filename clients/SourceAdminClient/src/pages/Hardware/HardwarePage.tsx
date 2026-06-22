import { useCallback, useMemo, useState } from 'react';
import {
  ApiError,
  useRebuild,
  useReprobe,
  useUpdateSourceConfig,
} from '../../api/queries';
import { useStateConfig, useStateCatalog, useStateDetection } from '../../state/StateProvider';
import type { CaptureCatalog, EncoderConfig, EncoderEntry } from '../../api/contracts';
import { normalizeSourceConfig } from '../../lib/configDefaults';
import { formatAudioProfile, formatEncoderLabel, formatVideoProfile } from '../../lib/format';
import { pushToast } from '../../lib/toast';
import { PreviewImage } from '../../components/PreviewImage';
import { EyeIcon } from '../../components/icons';

/**
 * One encoder entry inside a codec card's "Entries" list. The currently-selected driver shows an
 * "In use" badge; every other AVAILABLE entry shows a "Use" button that switches the node-global
 * driver for that codec (ADR-0057 (f), full-document PUT — moved here from the former Encoding tab).
 * Unavailable entries cannot be selected (the button is disabled with the probe reason).
 */
function EncoderRow({
  entry,
  inUse,
  saving,
  onUse,
}: {
  entry: EncoderEntry;
  inUse: boolean;
  saving: boolean;
  onUse: () => void;
}): React.JSX.Element {
  return (
    <li
      className={entry.available ? 'codec-item' : 'codec-item codec-item--unavailable'}
      title={entry.unavailableReason ?? undefined}
    >
      <span className="codec-item__label">{formatEncoderLabel(entry)}</span>
      <span className="codec-item__action">
        {!entry.available && (
          <span className="codec-item__reason">{entry.unavailableReason ?? 'unavailable'}</span>
        )}
        {inUse ? (
          <span className="pool-chip pool-chip--ok">In use</span>
        ) : (
          <button
            type="button"
            className="btn codec-item__use"
            disabled={!entry.available || saving}
            onClick={onUse}
            title={entry.available ? 'Use this driver for the codec' : 'Unavailable — cannot select'}
          >
            Use
          </button>
        )}
      </span>
    </li>
  );
}

// Aggregate availability count for a codec group: "N available / M total".
// Operators want a quick scan of which drivers are usable before expanding.
function availabilityLine(entries: ReadonlyArray<{ available: boolean }>): string {
  const total = entries.length;
  const available = entries.filter((e) => e.available).length;
  return `${available} / ${total} available`;
}

/**
 * One codec card: name, a subtitle showing availability + the CURRENT driver, and an expandable
 * "Entries" list of every probed driver with a Use button (ADR-0057 (f)).
 */
function CodecCard({
  label,
  codecKey,
  entries,
  selected,
  saving,
  onUse,
}: {
  label: string;
  codecKey: keyof EncoderConfig;
  entries: EncoderEntry[];
  selected: string;
  saving: boolean;
  onUse: (key: keyof EncoderConfig, element: string) => void;
}): React.JSX.Element {
  const selectedEntry = entries.find((e) => e.element === selected);
  // Prefer the full label (driver · hardware (vendor)) when the element is in the probed map; fall
  // back to the bare element name for a stale/hand-edited selection no longer in the catalog.
  const driverText =
    selected === '' ? 'no driver selected' : selectedEntry ? formatEncoderLabel(selectedEntry) : selected;
  return (
    <li className="device-item">
      <div className="device-item__name">{label}</div>
      <div className="device-item__id">
        {availabilityLine(entries)} · driver:{' '}
        <span className={`hw-driver${selected === '' ? ' hw-driver--none' : ''}`}>{driverText}</span>
      </div>
      <details>
        <summary>Entries</summary>
        <ul>
          {entries.map((e) => (
            <EncoderRow
              key={e.element}
              entry={e}
              inUse={e.element === selected}
              saving={saving}
              onUse={() => onUse(codecKey, e.element)}
            />
          ))}
        </ul>
      </details>
    </li>
  );
}

// Codec cards, in display order. Each maps a codec to its EncoderConfig key + codec-map bucket.
const CODEC_CARDS: ReadonlyArray<{
  label: string;
  key: keyof EncoderConfig;
  getBucket: (m: CaptureCatalog['codecMap']) => EncoderEntry[];
}> = [
  { label: 'Video · AV1', key: 'av1', getBucket: (m) => m.video.av1 },
  { label: 'Video · H.264', key: 'h264', getBucket: (m) => m.video.h264 },
  { label: 'Audio · Opus', key: 'opus', getBucket: (m) => m.audio.opus },
  { label: 'Audio · AAC', key: 'aac', getBucket: (m) => m.audio.aac },
];

function CodecMap({
  catalog,
  encoder,
  saving,
  onUse,
}: {
  catalog: CaptureCatalog;
  encoder: EncoderConfig;
  saving: boolean;
  onUse: (key: keyof EncoderConfig, element: string) => void;
}): React.JSX.Element {
  const { codecMap } = catalog;
  // RTP payloaders are deliberately NOT surfaced — internal pipeline plumbing (one fixed element per
  // codec, no operator choice). The card shows only the selectable encoder drivers per codec.
  return (
    <div className="device-section">
      <h2>Codec map</h2>
      <p className="page__hint">
        Pick the GStreamer encoder driver for each codec — "Use" switches it node-wide immediately.
        Bitrate, fps, GOP, and the audio output sample rate are configured per virtual device
        (Devices tab); Opus audio is always 48 kHz.
      </p>
      <ul className="device-list">
        {CODEC_CARDS.map(({ label, key, getBucket }) => (
          <CodecCard
            key={key}
            label={label}
            codecKey={key}
            entries={getBucket(codecMap)}
            selected={encoder[key].element}
            saving={saving}
            onUse={onUse}
          />
        ))}
      </ul>
    </div>
  );
}

export function HardwarePage(): React.JSX.Element {
  const catalog = useStateCatalog();
  const detection = useStateDetection();
  const reprobe = useReprobe();
  const rebuild = useRebuild();

  // Config is needed for the per-codec driver selection (the encoder block); the Use buttons PUT the
  // full document back (ADR-0010 — no per-codec write path).
  const config = useStateConfig();
  const update = useUpdateSourceConfig();
  const normalized = useMemo(() => (config ? normalizeSourceConfig(config) : null), [config]);

  // Raw catalog-device preview (ADR-0069): the video device whose MJPEG modal is open, by catalog id,
  // or null. Previews the bare hardware BEFORE it is a pool source (verify a camera before adding it).
  const [previewDeviceId, setPreviewDeviceId] = useState<string | null>(null);
  const previewDevice = catalog?.video.devices.find((d) => d.id === previewDeviceId) ?? null;

  const onUse = useCallback(
    (key: keyof EncoderConfig, element: string) => {
      if (normalized === null) return;
      update.mutate(
        { ...normalized, encoder: { ...normalized.encoder, [key]: { element } } },
        {
          onSuccess: () => pushToast('success', 'Encoder driver updated', `${key.toUpperCase()} → ${element}`),
          onError: () => pushToast('error', 'Save failed', 'Check data/logs/logs-*.log'),
        },
      );
    },
    [normalized, update],
  );

  const onDetectionError = (err: unknown) => {
    if (err instanceof ApiError && err.body?.code === 'hardware_detection_busy') {
      pushToast('error', 'A detection run is already in progress');
      return;
    }
    pushToast('error', 'Hardware detection failed', 'Check data/logs/logs-*.log');
  };

  const running = detection?.state === 'running';
  const isEmpty =
    catalog !== null &&
    catalog.video.devices.length === 0 &&
    catalog.audio.devices.length === 0;

  return (
    <section className="page">
      <div className="hardware-toolbar">
        <div className="hardware-toolbar__meta">
          {catalog?.generatedAt !== undefined && (
            <>Last detection: {new Date(catalog.generatedAt).toLocaleString()}</>
          )}
        </div>
        <div className="hardware-toolbar__actions">
          <button
            type="button"
            className="btn"
            disabled={running || reprobe.isPending}
            onClick={() => reprobe.mutate(undefined, { onError: onDetectionError })}
          >
            Reprobe
          </button>
          <button
            type="button"
            className="btn"
            disabled={running || rebuild.isPending}
            onClick={() => rebuild.mutate(undefined, { onError: onDetectionError })}
          >
            Full rebuild
          </button>
        </div>
      </div>

      {running && detection?.progress && (
        <div className="detection-progress">
          <div className="detection-progress__step">
            {detection.mode ?? 'detection'} · {detection.progress.step}
          </div>
          <progress max={100} value={detection.progress.percent}>
            {detection.progress.percent}%
          </progress>
        </div>
      )}

      {isEmpty && (
        <div className="hardware-banner">
          Run hardware detection to discover capture devices and encoders.
        </div>
      )}

      {catalog !== null && (
        <>
          <div className="device-section">
            <h2>Video devices ({catalog.video.devices.length})</h2>
            <ul className="device-list">
              {catalog.video.devices.map((d) => (
                <li key={d.id} className="device-item">
                  <div className="device-item__head">
                    <div className="device-item__name">{d.displayName}</div>
                    {/* Raw preview of this hardware device at its top format (ADR-0069) — opens the
                        device directly (not a pool source). Disabled when it has no formats to open. */}
                    <button
                      type="button"
                      className="btn-icon"
                      aria-label={`Preview ${d.displayName}`}
                      title={d.formats.length > 0 ? 'Preview' : 'No formats to preview'}
                      disabled={d.formats.length === 0}
                      onClick={() => setPreviewDeviceId(d.id)}
                    >
                      <EyeIcon />
                    </button>
                  </div>
                  {/* Show the driver kind, not the raw deviceId: since ADR-0070 the id is the device's
                      opaque hardware handle (device.path) — kept in `title` for diagnostics/copy on hover. */}
                  <div className="device-item__id" title={d.id}>{d.kind}</div>
                  <details>
                    <summary>Formats ({d.formats.length})</summary>
                    <ul>
                      {d.formats.map((f, i) => (
                        <li key={i}>{formatVideoProfile(f)}</li>
                      ))}
                    </ul>
                  </details>
                </li>
              ))}
            </ul>
          </div>

          <div className="device-section">
            <h2>Audio devices ({catalog.audio.devices.length})</h2>
            <ul className="device-list">
              {catalog.audio.devices.map((d) => (
                <li key={d.id} className="device-item">
                  <div className="device-item__name">{d.displayName}</div>
                  {/* Driver kind, not the raw opaque deviceId (ADR-0070); full id in `title` on hover. */}
                  <div className="device-item__id" title={d.id}>{d.kind}</div>
                  <details>
                    <summary>Formats ({d.formats.length})</summary>
                    <ul>
                      {d.formats.map((f, i) => (
                        <li key={i}>{formatAudioProfile(f)}</li>
                      ))}
                    </ul>
                  </details>
                </li>
              ))}
            </ul>
          </div>

          {normalized !== null && (
            <CodecMap
              catalog={catalog}
              encoder={normalized.encoder}
              saving={update.isPending}
              onUse={onUse}
            />
          )}
        </>
      )}

      {/* ── Raw catalog-device preview modal (ADR-0069) ──
          Closing it unmounts PreviewImage → its MJPEG teardown cancels the Chrome socket and the
          server closes the device (CatalogPreviewHost). deviceId is URL-encoded (mf:/ds: ids carry
          backslashes/#). Re-resolve by id so a catalog refresh that drops the device closes the modal. */}
      {previewDeviceId !== null && previewDevice !== null && (
        <div className="editor-backdrop" role="presentation" onClick={() => setPreviewDeviceId(null)}>
          <div
            className="editor-panel editor-panel--wide"
            role="dialog"
            aria-modal="true"
            aria-label={`Preview: ${previewDevice.displayName}`}
            onClick={(e) => e.stopPropagation()}
          >
            <div className="editor-panel__head">
              <h2 className="editor-panel__title">Preview · {previewDevice.displayName}</h2>
              <button type="button" className="editor-panel__close" aria-label="Close" onClick={() => setPreviewDeviceId(null)}>
                ×
              </button>
            </div>
            <div className="editor-panel__body">
              <PreviewImage
                endpoint={`/api/capture/preview?deviceId=${encodeURIComponent(previewDeviceId)}`}
                label={previewDevice.displayName}
              />
            </div>
          </div>
        </div>
      )}
    </section>
  );
}
