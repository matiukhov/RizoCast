import { useEffect } from 'react';
import { useReceiverConfig, useSourceConfigMirror, useSourceDevices } from '../../api/queries';
import type { AudioPoolSource, DeviceListEntry } from '../../api/contracts';

/**
 * CONFIGURED channel count of one audio pool source (mic.audioFormat or
 * test-audio.testAudio). Control-plane informational only — the AUTHORITATIVE
 * channel layout at playback is media-plane (MPD-derived in AudioMixer); this
 * is just the operator's configured intent shown alongside codec/bitrate.
 * Falls back to 1 when a source is not yet fully configured.
 */
function audioSourceChannels(s: AudioPoolSource): number {
  if (s.kind === 'test-audio') return s.testAudio?.channelCount ?? 1;
  return s.audioFormat?.channelCount ?? 1;
}

/**
 * Total configured audio channels for a device = sum of its audioSourceIds'
 * channel counts resolved against the Source audio pool. 0 when the device has
 * no audio sources; null when the pool hasn't loaded yet (so the caller can hide
 * the "· N ch" suffix rather than show a wrong 0).
 */
function resolveAudioChannels(entry: DeviceListEntry, pool: AudioPoolSource[]): number | null {
  if (entry.device.audioSourceIds.length === 0) return 0;
  if (pool.length === 0) return null;
  const byId = new Map(pool.map((s) => [s.id, s]));
  return entry.device.audioSourceIds.reduce(
    (sum, id) => sum + (byId.has(id) ? audioSourceChannels(byId.get(id)!) : 0),
    0,
  );
}

/**
 * Top-of-Playback virtual-device selector + read-only parameter panel. Lists the Source's
 * configured virtual devices (proxied GET /api/source/devices — control-plane, ADR-0044) and shows
 * the selected device's media parameters. Selection is EPHEMERAL — nothing is persisted; the chosen
 * device name travels to the Receiver only as the POST /api/runtime/start body, where the mount is
 * resolved live from Source (no SourceLinkConfig.MountPoint). The first device is selected by default.
 * When Source has no devices the panel shows a notice and Start is disabled (gated in PlaybackPage).
 */
export function PlaybackDeviceBar({
  selectedName,
  onSelect,
}: {
  selectedName: string | null;
  onSelect: (name: string) => void;
}): React.JSX.Element {
  const devicesQuery = useSourceDevices();
  const { data: cfg } = useReceiverConfig();
  // Source config mirror resolves audioSourceIds → configured channel counts for
  // the Audio-field total (control-plane display, see audioSourceChannels).
  const { data: srcCfg } = useSourceConfigMirror();
  const devices = devicesQuery.data?.devices ?? [];

  // Default-select the first device once the list loads (operator: first device by default).
  // Re-resolve if the current selection vanished from a refreshed list. The `stillThere` guard
  // prevents an update loop: onSelect only fires when the current selection is absent from the
  // list, so once a present selection is set the effect re-runs but takes no action.
  useEffect(() => {
    const first = devices[0];
    if (!first) return;
    const stillThere = selectedName !== null && devices.some((d) => d.device.name === selectedName);
    if (!stillThere) onSelect(first.device.name);
  }, [devices, selectedName, onSelect]);

  const selected: DeviceListEntry | undefined = devices.find((d) => d.device.name === selectedName);

  return (
    <section className="device-bar">
      <div className="device-bar__row">
        <label className="device-bar__pick">
          Virtual device
          <select
            value={selectedName ?? ''}
            disabled={devices.length === 0}
            onChange={(e) => onSelect(e.target.value)}
          >
            {devices.length > 0 ? (
              devices.map((d) => (
                <option key={d.device.name} value={d.device.name}>
                  {d.device.name}{d.runnable ? '' : ' — not runnable'}
                </option>
              ))
            ) : (
              <option value="">— no devices on Source —</option>
            )}
          </select>
        </label>
        {/* Manual refetch of the proxied Source device list — the query is staleTime-cached
            (10 s) and the set only changes via a Source-side config save, so an operator who just
            added/edited a device on Source needs an explicit pull rather than waiting for staleness. */}
        <button
          type="button"
          className="btn"
          onClick={() => void devicesQuery.refetch()}
          disabled={devicesQuery.isFetching}
          title="Reload the virtual-device list from Source"
        >
          {devicesQuery.isFetching ? 'Refreshing…' : 'Refresh'}
        </button>
      </div>
      {devicesQuery.isError && (
        <small className="dim">Source device list unavailable (Source unreachable).</small>
      )}
      {selected && (
        <DeviceParams
          entry={selected}
          host={cfg?.source.host ?? '127.0.0.1'}
          rtspPort={cfg?.source.rtspPort ?? 8554}
          secure={cfg?.tls != null}
          audioChannels={resolveAudioChannels(selected, srcCfg?.audioSources ?? [])}
        />
      )}
    </section>
  );
}

/** Read-only parameter grid for the selected device — all fields from the DeviceListEntry (media-plane
 *  config the Source already returns). The RTSP URL is composed for display only; the authoritative URL
 *  is built server-side at start. Scheme tracks the host's unified secure-mode (rtsps iff cfg.tls != null,
 *  ADR-0055) so the shown URL matches what the Receiver actually dials. */
function DeviceParams({
  entry,
  host,
  rtspPort,
  secure,
  audioChannels,
}: {
  entry: DeviceListEntry;
  host: string;
  rtspPort: number;
  secure: boolean;
  // Total configured audio channels across the device's audio sources, or null
  // when the Source config pool hasn't loaded yet (hide the suffix).
  audioChannels: number | null;
}): React.JSX.Element {
  const d = entry.device;
  const rtspUrl = `${secure ? 'rtsps' : 'rtsp'}://${host}:${rtspPort}${entry.mountPath}`;
  return (
    <dl className="device-params">
      {/* Mount + Video are the long rows — they span the full width so the short
          rows (Audio, Runnable) stay in the narrow columns beside each other. */}
      <div className="device-params__wide"><dt>Mount</dt><dd><code>{rtspUrl}</code></dd></div>
      {/* Video row (output canvas size merged in) only applies when the device has
          video sources (ADR-0058: audio-only devices have no compositor/video-encode). */}
      {d.videoSourceIds.length > 0 && (
        <div className="device-params__wide"><dt>Video</dt><dd>{d.output.width}×{d.output.height} · {d.video.codec} · {d.video.bitrateKbps} kbps · {d.video.frameRateFps} fps · GOP {d.video.gopSeconds}s</dd></div>
      )}
      {/* Audio row only applies when the device has audio sources (ADR-0058:
          video-only devices have 0 audio sources). The "· N ch" total is the
          CONFIGURED channel sum (control-plane, see resolveAudioChannels). */}
      {d.audioSourceIds.length > 0 && (
        <div><dt>Audio</dt><dd>{d.audio.codec} · {d.audio.bitrateKbps} kbps{audioChannels !== null ? ` · ${audioChannels} ch` : ''}</dd></div>
      )}
      <div>
        <dt>Runnable</dt>
        <dd>
          {entry.runnable ? (
            <span className="badge badge--ok">runnable</span>
          ) : (
            <span className="badge badge--err">not runnable · {entry.missingFields.join(', ')}</span>
          )}
        </dd>
      </div>
    </dl>
  );
}
