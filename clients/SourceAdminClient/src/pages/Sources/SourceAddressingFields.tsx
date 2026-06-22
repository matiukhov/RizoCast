/**
 * Per-kind addressing/profile fields for pool source editors (ADR-0057 (a)/(b)/(g)).
 *
 * Two exported components:
 *  - VideoAddressingFields: renders the kind-specific fields for a VideoPoolSource
 *    (local-capture → video format selector; ipcamera → URL/credentials/mode;
 *     desktop → fps/cursor; test-video → profile preset dropdown).
 *  - AudioAddressingFields: renders kind-specific fields for an AudioPoolSource
 *    (mic → audio format selector; test-audio → channel count).
 *
 * These are pure field groups — no draft state of their own, no save buttons.
 * The parent editor (SourceEditor) owns the draft and passes onChange callbacks.
 *
 * Desktop monitorIndex is read-only here (set by AddSourcePicker from the visual picker;
 * changing it after creation would require re-enumerating caps again — ADR-0040).
 * local-capture deviceId is likewise read-only (resolved from catalog at add time).
 */

import { memo } from 'react';
import type { AudioPoolSource, CaptureCatalog, DesktopMonitor, VideoPoolSource } from '../../api/contracts';
import {
  resolveTestProfile,
  testProfileLabel,
  TEST_PROFILE_IDS,
  nearestTestProfile,
} from '../../lib/testProfiles';
import { formatAudioProfile, formatVideoProfile, audioFormatKey, videoFormatKey } from '../../lib/format';

// ─── Video pool ───────────────────────────────────────────────────────────────

interface VideoAddressingFieldsProps {
  source: VideoPoolSource;
  catalog: CaptureCatalog | null;
  monitors: DesktopMonitor[] | null;
  onChange: (patch: Partial<VideoPoolSource>) => void;
}

/**
 * Kind-specific addressing/profile fields for a VideoPoolSource. Rendered inside
 * VideoSourceEditor; the editor owns the draft. onChange patches source fields
 * (not sub-fields directly — callers spread the patch onto the draft).
 */
export const VideoAddressingFields = memo(function VideoAddressingFields({
  source,
  catalog,
  monitors: _monitors,
  onChange,
}: VideoAddressingFieldsProps): React.JSX.Element {
  switch (source.kind) {
    case 'local-capture':
      return <LocalCaptureFields source={source} catalog={catalog} onChange={onChange} />;
    case 'ipcamera':
      return <IpCameraFields source={source} catalog={catalog} onChange={onChange} />;
    case 'desktop':
      return <DesktopFields source={source} onChange={onChange} />;
    case 'test-video':
      return <TestVideoFields source={source} onChange={onChange} />;
  }
});

// ─── local-capture ────────────────────────────────────────────────────────────

interface LocalCaptureFieldsProps {
  source: VideoPoolSource;
  catalog: CaptureCatalog | null;
  onChange: (patch: Partial<VideoPoolSource>) => void;
}

/**
 * Video format picker for a local-capture source. The deviceId was set at add time (from the
 * catalog) and is shown read-only — changing the device would require re-creating the source
 * from AddSourcePicker. The format list is filtered to the discovered device's capabilities.
 */
const LocalCaptureFields = memo(function LocalCaptureFields({
  source,
  catalog,
  onChange,
}: LocalCaptureFieldsProps): React.JSX.Element {
  const device = catalog?.video.devices.find((d) => d.id === source.deviceId);
  const formats = device?.formats ?? [];

  const currentKey = source.videoFormat ? videoFormatKey(source.videoFormat) : '';

  return (
    <>
      <div className="field">
        <label>Device</label>
        {/* Friendly device name, not the raw opaque handle (ADR-0070 deviceId = device.path / endpoint id). */}
        <span className="field__hint">{source.deviceId ? (device?.displayName ?? source.name) : '(none)'}</span>
      </div>
      <div className="field">
        <label htmlFor="lc-format">Video format</label>
        {formats.length === 0 ? (
          <p className="field__hint">{catalog === null ? 'Loading catalog…' : 'No formats discovered for this device.'}</p>
        ) : (
          <select
            id="lc-format"
            value={currentKey}
            onChange={(e) => {
              const fmt = formats.find((f) => videoFormatKey(f) === e.target.value);
              if (fmt) onChange({ videoFormat: { ...fmt } });
            }}
          >
            {formats.map((f) => {
              const k = videoFormatKey(f);
              return <option key={k} value={k}>{formatVideoProfile(f)}</option>;
            })}
          </select>
        )}
      </div>
    </>
  );
});

// ─── ipcamera ─────────────────────────────────────────────────────────────────

interface IpCameraFieldsProps {
  source: VideoPoolSource;
  catalog: CaptureCatalog | null;
  onChange: (patch: Partial<VideoPoolSource>) => void;
}

/**
 * URL, credentials, transport and mode fields for an ipcamera source. Both modes need only the
 * URL — codec is resolved from the camera DESCRIBE at runtime, and decode no longer pins a video
 * format (camera-native shape flows through, resized by per-device composition; ADR-0039 amend
 * 2026-06-21).
 */
const IpCameraFields = memo(function IpCameraFields({
  source,
  catalog: _catalog,
  onChange,
}: IpCameraFieldsProps): React.JSX.Element {
  const cam = source.ipCamera ?? { url: '', username: null, password: null, transport: 'tcp' as const, mode: 'passthrough' as const };

  return (
    <>
      <div className="field">
        <label htmlFor="ipc-url">RTSP URL</label>
        <input
          id="ipc-url"
          type="text"
          value={cam.url}
          placeholder="rtsp://192.168.1.10:554/stream"
          required
          onChange={(e) => onChange({ ipCamera: { ...cam, url: e.target.value } })}
        />
      </div>
      <div className="field-pair">
        <div className="field">
          <label htmlFor="ipc-user">Username</label>
          <input
            id="ipc-user"
            type="text"
            value={cam.username ?? ''}
            placeholder="(optional)"
            onChange={(e) => onChange({ ipCamera: { ...cam, username: e.target.value || null } })}
          />
        </div>
        <div className="field">
          <label htmlFor="ipc-pass">Password</label>
          <input
            id="ipc-pass"
            type="password"
            value={cam.password ?? ''}
            placeholder="(optional)"
            onChange={(e) => onChange({ ipCamera: { ...cam, password: e.target.value || null } })}
          />
        </div>
      </div>
      <div className="field-pair">
        <div className="field">
          <label htmlFor="ipc-transport">Transport</label>
          {/* Only tcp is supported (ADR-0039); shown as a select for future extensibility. */}
          <select id="ipc-transport" value={cam.transport} disabled>
            <option value="tcp">TCP (interleaved)</option>
          </select>
        </div>
        <div className="field">
          <label htmlFor="ipc-mode">Mode</label>
          <select
            id="ipc-mode"
            value={cam.mode}
            onChange={(e) => onChange({ ipCamera: { ...cam, mode: e.target.value as 'passthrough' | 'decode' } })}
          >
            <option value="passthrough">Passthrough (re-transmit)</option>
            <option value="decode">Decode to raw</option>
          </select>
        </div>
      </div>
    </>
  );
});

// ─── desktop ──────────────────────────────────────────────────────────────────

const DESKTOP_FRAME_RATES = [5, 10, 15, 20, 25, 30, 50, 60] as const;

interface DesktopFieldsProps {
  source: VideoPoolSource;
  onChange: (patch: Partial<VideoPoolSource>) => void;
}

/**
 * Frame rate and cursor-visibility fields for a desktop source. The monitor index is read-only
 * (resolved from the visual picker in AddSourcePicker — ADR-0040: no sub-region crop, no
 * width/height, only fps is the operator-configurable format knob).
 */
const DesktopFields = memo(function DesktopFields({
  source,
  onChange,
}: DesktopFieldsProps): React.JSX.Element {
  const desk = source.desktop ?? { monitorIndex: 0, frameRate: 30, showCursor: false };

  return (
    <>
      <div className="field">
        <label>Monitor</label>
        {/* Read-only: set by the visual picker in AddSourcePicker; changing requires re-add (ADR-0040). */}
        <span className="field__hint">
          Monitor {desk.monitorIndex} — chosen when the source was added; to capture a different
          monitor, remove this source and add a new one.
        </span>
      </div>
      <div className="field">
        <label htmlFor="desk-fps">Frame rate</label>
        <select
          id="desk-fps"
          value={desk.frameRate}
          onChange={(e) => onChange({ desktop: { ...desk, frameRate: Number(e.target.value) } })}
        >
          {DESKTOP_FRAME_RATES.map((fps) => (
            <option key={fps} value={fps}>{fps} fps</option>
          ))}
        </select>
      </div>
      <div className="field field--check">
        <label className="field__label">
          <input
            type="checkbox"
            checked={desk.showCursor}
            onChange={(e) => onChange({ desktop: { ...desk, showCursor: e.target.checked } })}
          />
          {' '}Show mouse cursor
        </label>
      </div>
    </>
  );
});

// ─── test-video ───────────────────────────────────────────────────────────────

interface TestVideoFieldsProps {
  source: VideoPoolSource;
  onChange: (patch: Partial<VideoPoolSource>) => void;
}

/**
 * Test-profile preset dropdown for a test-video source. Resolves the selected profile to a
 * VideoFormat and writes it to testVideo.video (ADR-0057 (b)); there is no 'profile' field in
 * the contract — the host reads the granular VideoFormat.
 */
const TestVideoFields = memo(function TestVideoFields({
  source,
  onChange,
}: TestVideoFieldsProps): React.JSX.Element {
  const currentId = nearestTestProfile(source.testVideo?.video ?? null);

  return (
    <div className="field">
      <label htmlFor="tv-profile">Test profile</label>
      <select
        id="tv-profile"
        value={currentId}
        onChange={(e) => {
          const id = e.target.value as typeof TEST_PROFILE_IDS[number];
          onChange({ testVideo: { video: resolveTestProfile(id) } });
        }}
      >
        {TEST_PROFILE_IDS.map((id) => (
          <option key={id} value={id}>{testProfileLabel(id)}</option>
        ))}
      </select>
    </div>
  );
});

// ─── Audio pool ───────────────────────────────────────────────────────────────

interface AudioAddressingFieldsProps {
  source: AudioPoolSource;
  catalog: CaptureCatalog | null;
  onChange: (patch: Partial<AudioPoolSource>) => void;
}

/**
 * Kind-specific addressing/profile fields for an AudioPoolSource. Rendered inside
 * AudioSourceEditor; the editor owns the draft.
 */
export const AudioAddressingFields = memo(function AudioAddressingFields({
  source,
  catalog,
  onChange,
}: AudioAddressingFieldsProps): React.JSX.Element {
  switch (source.kind) {
    case 'mic':
      return <MicFields source={source} catalog={catalog} onChange={onChange} />;
    case 'test-audio':
      return <TestAudioFields source={source} onChange={onChange} />;
  }
});

// ─── mic ──────────────────────────────────────────────────────────────────────

interface MicFieldsProps {
  source: AudioPoolSource;
  catalog: CaptureCatalog | null;
  onChange: (patch: Partial<AudioPoolSource>) => void;
}

/**
 * Audio format picker for a mic source. deviceId is shown read-only (set at add time from the
 * catalog); the format list covers all discovered formats for that device.
 */
const MicFields = memo(function MicFields({
  source,
  catalog,
  onChange,
}: MicFieldsProps): React.JSX.Element {
  const device = catalog?.audio.devices.find((d) => d.id === source.deviceId);
  const formats = device?.formats ?? [];
  const currentKey = source.audioFormat ? audioFormatKey(source.audioFormat) : '';

  return (
    <>
      <div className="field">
        <label>Device</label>
        {/* Friendly device name, not the raw opaque handle (ADR-0070 deviceId = device.path / endpoint id). */}
        <span className="field__hint">{source.deviceId ? (device?.displayName ?? source.name) : '(none)'}</span>
      </div>
      <div className="field">
        <label htmlFor="mic-format">Audio format</label>
        {formats.length === 0 ? (
          <p className="field__hint">{catalog === null ? 'Loading catalog…' : 'No formats discovered for this device.'}</p>
        ) : (
          <select
            id="mic-format"
            value={currentKey}
            onChange={(e) => {
              const fmt = formats.find((f) => audioFormatKey(f) === e.target.value);
              if (fmt) onChange({ audioFormat: { ...fmt } });
            }}
          >
            {formats.map((f) => {
              const k = audioFormatKey(f);
              return <option key={k} value={k}>{formatAudioProfile(f)}</option>;
            })}
          </select>
        )}
      </div>
    </>
  );
});

// ─── test-audio ───────────────────────────────────────────────────────────────

interface TestAudioFieldsProps {
  source: AudioPoolSource;
  onChange: (patch: Partial<AudioPoolSource>) => void;
}

/**
 * Channel count selector for a test-audio source (ADR-0057 (b)). The test-audio source
 * generates per-channel routing tones at the 48 kHz working rate; channel count is the only
 * configurable dimension (no audio format selector — working rate is fixed).
 */
const TestAudioFields = memo(function TestAudioFields({
  source,
  onChange,
}: TestAudioFieldsProps): React.JSX.Element {
  const channelCount = source.testAudio?.channelCount ?? 2;

  return (
    <div className="field">
      <label htmlFor="ta-ch">Channel count</label>
      <select
        id="ta-ch"
        value={channelCount}
        onChange={(e) => onChange({ testAudio: { channelCount: Number(e.target.value) } })}
      >
        {[1, 2, 3, 4, 5, 6, 7, 8].map((n) => (
          <option key={n} value={n}>{n} channel{n === 1 ? '' : 's'}</option>
        ))}
      </select>
    </div>
  );
});
