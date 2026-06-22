import {
  ApiError,
  useReceiverConfig,
  useSourceCatalogMirror,
  useSourceConfigMirror,
  useSourceRuntimeMirror,
} from '../../api/queries';
import { ErrorCode } from '../../api/contracts';
import type {
  CaptureCatalog,
  SourceConfig,
  SourceRuntimeStatus,
  VideoPoolSource,
} from '../../api/contracts';
import { formatLocalDateTime } from '../../lib/format';

/**
 * Read-only Source mirror page. All data comes through the Receiver's
 * /api/source/* proxy (CLAUDE.md §"Browser-facing surface only on Receiver" —
 * the WebClient never calls Source's :5444 directly). When Source is
 * unreachable the proxy returns 502 with code <c>source_unreachable</c>; we
 * render a banner instead of a toast because this is a sustained state, not a
 * transient failure.
 *
 * <para>
 * Operator edits Source's own config via Source's SourceAdminClient (link in
 * the banner below). This page is a snapshot view — no PUT verbs.
 * </para>
 */
export function SourceStatusPage(): React.JSX.Element {
  const sourceConfig = useSourceConfigMirror();
  const sourceCatalog = useSourceCatalogMirror();
  const sourceRuntime = useSourceRuntimeMirror();
  const receiverConfig = useReceiverConfig();

  const offline =
    sourceConfig.error instanceof ApiError &&
    sourceConfig.error.code === ErrorCode.SourceUnreachable;

  // Source admin UI is mounted at `/admin/` on the Source HTTP host. The base URL is
  // BUILT from the Receiver's structured source-link (host + apiPort) with the scheme
  // derived from the unified secure-mode flag (`tls != null` ⇒ https), mirroring the C#
  // SourceLinkConfig.BuildApiBaseUrl (ADR-0055) — the config no longer stores a full URL.
  // Until config loads, fall back to the Source listener default so the link is clickable
  // on first paint instead of disabled.
  const sourceApiBaseUrl = receiverConfig.data
    ? `http${receiverConfig.data.tls ? 's' : ''}://${receiverConfig.data.source.host}:${receiverConfig.data.source.apiPort}`
    : 'http://127.0.0.1:5444';
  const adminHref = `${sourceApiBaseUrl}/admin/`;

  return (
    <section>
      {offline && <UnreachableBanner lastSeen={sourceConfig.dataUpdatedAt} />}

      {!offline && sourceConfig.data && (
        <SourceConfigTable cfg={sourceConfig.data} />
      )}
      {!offline && sourceCatalog.data && (
        <HardwareCatalogTable cat={sourceCatalog.data} />
      )}
      {!offline && sourceRuntime.data && (
        <SourceRuntimeBadge rt={sourceRuntime.data} />
      )}

      <div className="page-section">
        <a href={adminHref} target="_blank" rel="noreferrer">
          Open Source admin →
        </a>
      </div>
    </section>
  );
}

function UnreachableBanner({ lastSeen }: { lastSeen: number }): React.JSX.Element {
  const lastSeenIso = lastSeen > 0 ? new Date(lastSeen).toISOString() : null;
  return (
    <div className="banner">
      <strong>Source unreachable.</strong> The Receiver's proxy is returning{' '}
      <code>source_unreachable</code> for HTTP calls to Source. RTSP ingest may
      still be alive — see the Recordings tab for active recording state.
      {lastSeenIso !== null && (
        <>{' '}Last reachable: {formatLocalDateTime(lastSeenIso)}.</>
      )}
    </div>
  );
}

/**
 * Addressing summary for one video pool source — the field that determines runnability for
 * its kind (ADR-0057 (a) discriminated shape): deviceId for local-capture, RTSP URL + mode
 * for ipcamera, monitor index + fps for desktop, pinned raw format for test-video.
 */
function videoSourceAddressing(src: VideoPoolSource): React.JSX.Element {
  switch (src.kind) {
    case 'local-capture':
      return src.deviceId ? <>{src.deviceId}</> : <em>not configured</em>;
    case 'ipcamera':
      return src.ipCamera
        ? <>{src.ipCamera.url} · {src.ipCamera.mode}</>
        : <em>not configured</em>;
    case 'desktop':
      return src.desktop
        ? <>monitor {src.desktop.monitorIndex === -1 ? 'primary' : src.desktop.monitorIndex} @ {src.desktop.frameRate} fps</>
        : <em>not configured</em>;
    case 'test-video':
      return src.testVideo
        ? <>{src.testVideo.video.width}×{src.testVideo.video.height} {src.testVideo.video.frameRate}</>
        : <em>not configured</em>;
  }
}

function SourceConfigTable({ cfg }: { cfg: SourceConfig }): React.JSX.Element {
  return (
    <div className="page-section">
      <h2>Source config</h2>
      <h3>Video sources</h3>
      <table className="kv">
        <tbody>
          {cfg.videoSources.length === 0 && (
            <tr><td colSpan={2}><em>no video sources configured</em></td></tr>
          )}
          {cfg.videoSources.map((src) => (
            <tr key={src.id}>
              <td>{src.name} <code>{src.kind}</code></td>
              <td>{videoSourceAddressing(src)}</td>
            </tr>
          ))}
        </tbody>
      </table>
      <h3>Audio sources</h3>
      <table className="kv">
        <tbody>
          {cfg.audioSources.length === 0 && (
            <tr><td colSpan={2}><em>no audio sources configured</em></td></tr>
          )}
          {cfg.audioSources.map((src) => (
            <tr key={src.id}>
              <td>{src.name} <code>{src.kind}</code></td>
              <td>{src.kind === 'mic'
                ? (src.deviceId || <em>not configured</em>)
                : (src.testAudio ? `${src.testAudio.channelCount} ch synthetic` : <em>not configured</em>)}</td>
            </tr>
          ))}
        </tbody>
      </table>
      <h3>Devices</h3>
      <table className="kv">
        <tbody>
          {cfg.devices.length === 0 && (
            <tr><td colSpan={2}><em>no devices configured</em></td></tr>
          )}
          {cfg.devices.map((device) => (
            <tr key={device.name}>
              {/* Mount path is derived from the device name (ADR-0044): /devices/<name>. */}
              <td>/devices/{device.name}</td>
              <td>
                {/* Layout token mirrors C# VirtualDeviceLayout.ComputedLayout over the video source
                    count (ADR-0057 (e)) — cheap pure mapping, so the mirror page derives it locally
                    instead of also fetching GET /api/devices. */}
                {deviceLayoutLabel(device.videoSourceIds.length)}
                {' · '}{device.videoSourceIds.length} video / {device.audioSourceIds.length} audio
                {' · '}{device.video.codec} @ {device.video.bitrateKbps} kbps
                {' + '}{device.audio.codec} @ {device.audio.bitrateKbps} kbps
                {' · '}{device.output.width}×{device.output.height} {device.video.frameRateFps} fps
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      <h3>Encoder elements</h3>
      <table className="kv">
        <tbody>
          {/* Node-global element-per-codec selection (ADR-0057 (f)); bitrate/fps/GOP are per-device. */}
          <tr><td>H.264</td><td>{cfg.encoder.h264.element || <em>not selected</em>}</td></tr>
          <tr><td>AV1</td><td>{cfg.encoder.av1.element || <em>not selected</em>}</td></tr>
          <tr><td>AAC</td><td>{cfg.encoder.aac.element || <em>not selected</em>}</td></tr>
          <tr><td>Opus</td><td>{cfg.encoder.opus.element || <em>not selected</em>}</td></tr>
        </tbody>
      </table>
    </div>
  );
}

/**
 * Mirrors C# `VirtualDeviceLayout.ComputedLayout` wire tokens (ADR-0057 (e)): 1 → 1-up,
 * 2 → 2-up, 3..4 → 2x2. 0 sources is not runnable; show the count honestly instead of a
 * misleading grid token (same guard rationale as DeviceEndpoints.GetDevices).
 */
function deviceLayoutLabel(videoSourceCount: number): string {
  if (videoSourceCount < 1) return 'no video sources';
  if (videoSourceCount === 1) return '1-up';
  if (videoSourceCount === 2) return '2-up';
  return '2x2';
}

function HardwareCatalogTable({ cat }: { cat: CaptureCatalog }): React.JSX.Element {
  return (
    <div className="page-section">
      <h2>Hardware catalog (rev {cat.revision}, generated {formatLocalDateTime(cat.generatedAt)})</h2>
      <table className="kv">
        <tbody>
          <tr><td>Video devices</td><td>{cat.video.devices.length}</td></tr>
          <tr><td>Audio devices</td><td>{cat.audio.devices.length}</td></tr>
          <tr><td>AV1 encoders available</td><td>{cat.codecMap.video.av1.filter((e) => e.available).length} / {cat.codecMap.video.av1.length}</td></tr>
          <tr><td>H.264 encoders available</td><td>{cat.codecMap.video.h264.filter((e) => e.available).length} / {cat.codecMap.video.h264.length}</td></tr>
          <tr><td>Opus encoders available</td><td>{cat.codecMap.audio.opus.filter((e) => e.available).length} / {cat.codecMap.audio.opus.length}</td></tr>
          <tr><td>AAC encoders available</td><td>{cat.codecMap.audio.aac.filter((e) => e.available).length} / {cat.codecMap.audio.aac.length}</td></tr>
        </tbody>
      </table>
    </div>
  );
}

function SourceRuntimeBadge({ rt }: { rt: SourceRuntimeStatus }): React.JSX.Element {
  return (
    <div className="page-section">
      <h2>Source runtime</h2>
      <table className="kv">
        <tbody>
          <tr><td>State</td><td><span className={`badge badge--${badgeKind(rt.state)}`}>{rt.state}</span></td></tr>
          {rt.since !== null && rt.since !== undefined && (
            <tr><td>Since</td><td>{formatLocalDateTime(rt.since)}</td></tr>
          )}
          {rt.rtsp && <tr><td>RTSP</td><td>{rt.rtsp.url} · {rt.rtsp.clients} client(s)</td></tr>}
          {/* Element names only — RuntimeEncoderInfo lost the coupled preset with ADR-0057 (f). */}
          {rt.encoder && <tr><td>Encoder</td><td>{rt.encoder.video} / {rt.encoder.audio}</td></tr>}
          {rt.lastError !== null && rt.lastError !== undefined && (
            <tr><td>Last error</td><td><code>{rt.lastError.code}</code> · {rt.lastError.message}</td></tr>
          )}
        </tbody>
      </table>
    </div>
  );
}

function badgeKind(state: SourceRuntimeStatus['state']): string {
  switch (state) {
    case 'idle': return 'idle';
    case 'starting':
    case 'stopping': return 'transient';
    case 'running': return 'running';
    case 'failed': return 'failed';
  }
}
