/**
 * Hand-mirrored TypeScript view of RizoCast.Contracts — Receiver slice
 * (plus the read-only subset of Source slice needed by the Source-mirror page).
 *
 * Why hand-written: same rationale as clients/SourceAdminClient/src/api/contracts.ts
 * (Phase 1a OQ2 revisit — schema-gen rejected, manual mirror discipline cheaper for
 * the small set of DTOs the WebClient actually consumes). TypeScript's structural
 * checks surface drift the moment a consumer reads a renamed/removed field.
 *
 * Update rule: any change to RizoCast.Contracts/Receiver/*.cs OR the Source-slice
 * fields exposed here MUST land with the corresponding edit in this file in the
 * same PR (CLAUDE.md §Doc maintenance protocol).
 *
 * Spec: docs/contracts.md §Receiver, docs/error-catalog.md §Receiver,
 *       docs/runtime-states.md §Receiver, docs/api.md §Receiver.
 */

// ─── Receiver config (GET / PUT /api/config) ─────────────────────────────

export type AuthMode = 'disabled';

export type CredentialsMode = 'anonymous' | 'basic';

export type RecordingContainer = 'matroska' | 'mp4-fragmented';

export interface ListenerConfig {
  bindAddress: string;
  port: number;
}

export interface AuthConfig {
  mode: AuthMode;
}

export interface RtspCredentials {
  mode: CredentialsMode;
  username?: string | null;
  password?: string | null;
}

/**
 * Source-link descriptor — mirror of C# RizoCast.Contracts.Receiver.SourceLinkConfig (ADR-0055).
 *
 * Stored as structured host + ports, NOT full URLs: the connection scheme
 * (http/https, rtsp/rtsps) is deliberately absent and derived at the host from the
 * unified secure-mode flag ({@link ReceiverConfig.tls} != null). The Source-mirror page
 * and the C# {@link ReceiverConfig.tls}-aware URL builders compose the effective URL.
 * This replaces the prior hand-typed `apiBaseUrl`/`rtspUrl` fields whose scheme the
 * operator had to flip by hand when Source went TLS — the source_unreachable failure
 * ADR-0055 eliminates.
 */
export interface SourceLinkConfig {
  host: string;
  apiPort: number;
  rtspPort: number;
  credentials: RtspCredentials;
}

export interface RecordingConfig {
  enabled: boolean;
  root: string;
  container: RecordingContainer;
}

export interface DashConfig {
  enabled: boolean;
  root: string;
  segmentDurationMs: number;
  // LL-DASH live-edge latency target (ms). Drives the MPD's suggestedPresentationDelay
  // + ServiceDescription/Latency.target, which dash.js follows directly. Default 2000;
  // raise (e.g. 3500–4000) for passthrough/high-jitter sources. Optional in JSON —
  // pre-existing configs without it default to 2000 server-side.
  liveDelayMs?: number;
  timeShiftBufferDepthSeconds: number;
}

export type TlsCertKindToken = 'pfx' | 'pem';

/** TLS config mirror of C# RizoCast.Contracts.Source.TlsConfig (ADR-0037). null parent = plaintext. */
export interface TlsConfig {
  certKind: TlsCertKindToken;
  certificatePath: string;
  keyPath: string | null;
  password: string | null;
}

export interface ReceiverConfig {
  listener: ListenerConfig;
  auth: AuthConfig;
  // null = plaintext HTTP/WS; non-null = HTTPS+WSS (ADR-0037). Mirror of C# ReceiverConfig.Tls.
  tls: TlsConfig | null;
  source: SourceLinkConfig;
  recording: RecordingConfig;
  dash: DashConfig;
}

// ─── Receiver runtime status (GET /api/runtime/status + WS) ──────────────

export type ReceiverRuntimeStateValue =
  | 'idle' | 'starting' | 'running' | 'stopping' | 'failed';

export type ReceiverBranchStateValue = 'idle' | 'running' | 'failed';

export type ReceiverPipelineStep =
  | 'validate-config'
  | 'connect-source'
  | 'start-source-runtime'
  | 'rtsp-discover'
  | 'derive-media-facts'
  | 'start-branches'
  | 'verify-branches'
  | 'running'
  | 'stop-branches'
  | 'teardown-rtsp';

export interface ReceiverLastError {
  code: string;
  message: string;
  occurredAt: string;
  pipelineStep?: ReceiverPipelineStep | null;
}

export interface VideoMediaFacts {
  encodingName: string;
  payloadType: number;
  clockRate: number;
  width: number | null;
  height: number | null;
}

export interface AudioMediaFacts {
  encodingName: string;
  payloadType: number;
  clockRate: number;
  channelCount: number;
  aacConfig: string | null;
}

export interface MediaFactsSnapshot {
  video: VideoMediaFacts | null;
  audio: AudioMediaFacts[];
}

export interface RecordingBranchStatus {
  enabled: boolean;
  state: ReceiverBranchStateValue;
  activePath: string | null;
  since: string | null;
}

export interface DashBranchStatus {
  enabled: boolean;
  state: ReceiverBranchStateValue;
  manifestPath: string | null;
  lastSegmentAt: string | null;
}

export interface SourceLinkStatus {
  reachable: boolean;
  lastReachableAt: string | null;
  apiBaseUrl: string;
}

export interface ReceiverRuntimeStatus {
  state: ReceiverRuntimeStateValue;
  since: string;
  pipelineStep: ReceiverPipelineStep | null;
  lastError: ReceiverLastError | null;
  mediaFacts: MediaFactsSnapshot | null;
  recording: RecordingBranchStatus;
  dash: DashBranchStatus;
  sourceLink: SourceLinkStatus;
}

// ─── LL-DASH status (GET /api/dash/status) ───────────────────────────────

export interface DashStatusResponse {
  enabled: boolean;
  state: ReceiverBranchStateValue;
  manifestPath: string | null;
  lastSegmentAt: string | null;
}

// ─── Live snapshot (GET /api/live) ───────────────────────────────────────

export interface LiveDashInfo {
  mpd: string | null;
  available: boolean;
}

export interface LiveRecordingInfo {
  enabled: boolean;
  currentFile: string | null;
}

// No audio shape here on purpose: the playback page derives audio tracks/channels
// from the DASH MPD AdaptationSets via dash.js (ADR-0057 (i), ADR-0043) — media facts
// come from the media plane only, never from Source config.
export interface LiveSnapshot {
  dash: LiveDashInfo;
  recording: LiveRecordingInfo;
}

// ─── Recordings list (GET /api/recordings) ───────────────────────────────

export interface RecordingFileInfo {
  name: string;
  relativePath: string;
  sizeBytes: number;
  createdAt: string;
  // null while the recording branch still holds the filesink handle open —
  // UI uses this to render the active row distinctly and dim the size column
  // (W2.4 Windows quirk: FileInfo.Length reads cached metadata as 0 until
  // close; see master-tracker.md Phase 2 ledger 2026-05-18 "FIX#2" entry).
  finalizedAt: string | null;
}

// ─── Source-slice subset (read-only mirror page) ─────────────────────────

// SourceRuntimeState + RuntimePipelineStep mirror RizoCast.Contracts.Runtime.
export type SourceRuntimeState =
  | 'idle' | 'starting' | 'running' | 'stopping' | 'failed';

export type SourceRuntimePipelineStep =
  | 'validate-config' | 'resolve-hardware' | 'open-capture'
  | 'build-pipeline' | 'start-rtsp-server' | 'pipeline-playing'
  | 'rtsp-output'
  | 'stop-rtsp-server' | 'teardown-pipeline' | 'close-capture';

// ── Phase 10 split pools + virtual devices (ADR-0042/0043/0044, reshaped by ADR-0057) ──
// Read-only mirror subset for the Source-mirror page; the authoritative TS mirror lives in
// clients/SourceAdminClient/src/api/contracts.ts (the two clients keep separate mirrors by
// convention — see the file header). The former coupled EncoderPreset died with ADR-0057 (f):
// device codec lanes are independent, the encoder block selects an element per codec.
export type VideoSourceKindToken = 'local-capture' | 'ipcamera' | 'desktop' | 'test-video';
export type AudioSourceKindToken = 'mic' | 'test-audio';
export type IpCameraModeToken = 'passthrough' | 'decode';
export type IpCameraTransportToken = 'tcp';
export type DeviceVideoCodecToken = 'av1' | 'h264';
export type DeviceAudioCodecToken = 'opus' | 'aac';

export interface VideoFormat {
  width: number;
  height: number;
  frameRate: string;
  pixelFormat: string;
  bitDepth: 8 | 10 | 12;
}

export interface AudioFormat {
  sampleRate: number;
  channelCount: number;
  sampleFormat: 'S16LE' | 'S24LE' | 'S32LE' | 'F32LE';
}

/**
 * External RTSP IP-camera addressing (ADR-0038/0039). Mirrors C# `IpCameraConfig`; honoured
 * only when `VideoPoolSource.kind === 'ipcamera'`. Addressing only — codec facts come from
 * the camera's RTSP DESCRIBE, never this block.
 */
export interface IpCameraConfig {
  url: string;
  username?: string | null;
  password?: string | null;
  transport: IpCameraTransportToken;
  mode: IpCameraModeToken;
}

/**
 * Desktop / screen-capture addressing (ADR-0040). Mirrors C# `DesktopCaptureConfig`; honoured
 * only when `VideoPoolSource.kind === 'desktop'`. fps is the only format knob — width/height
 * are always the monitor's native resolution (resolved at runtime).
 */
export interface DesktopCaptureConfig {
  /** Zero-based d3d11screencapturesrc monitor-index. -1 = primary monitor. */
  monitorIndex: number;
  frameRate: number;
  showCursor: boolean;
}

/** Synthetic video source profile (ADR-0057 (b)). Honoured only when kind === 'test-video'. */
export interface TestVideoConfig {
  video: VideoFormat;
}

/** Synthetic audio source profile (ADR-0057 (b)). Honoured only when kind === 'test-audio'. */
export interface TestAudioConfig {
  channelCount: number;
}

/**
 * One entry in the Phase 10 VIDEO pool (`videoSources[]`). Mirrors C# `VideoPoolSource`
 * (ADR-0057 (a)). Flat, discriminated by `kind`; only the field(s) meaningful for `kind`
 * are honoured.
 */
export interface VideoPoolSource {
  id: string;
  name: string;
  kind: VideoSourceKindToken;
  /** local-capture addressing. null = not yet configured. Ignored for the other kinds. */
  deviceId?: string | null;
  /** Honoured only when kind === 'ipcamera'. */
  ipCamera?: IpCameraConfig | null;
  /** Honoured only when kind === 'desktop' (ADR-0040). */
  desktop?: DesktopCaptureConfig | null;
  /** Capture format for local-capture (and the ipcamera-decode re-pin target). */
  videoFormat?: VideoFormat | null;
  /** Honoured only when kind === 'test-video' (ADR-0057 (b)). */
  testVideo?: TestVideoConfig | null;
}

/** One entry in the Phase 10 AUDIO pool (`audioSources[]`). Mirrors C# `AudioPoolSource` (ADR-0057 (a)). */
export interface AudioPoolSource {
  id: string;
  name: string;
  kind: AudioSourceKindToken;
  /** mic addressing. null = not yet configured. Ignored for test-audio. */
  deviceId?: string | null;
  /** Capture profile for kind === 'mic'. Ignored for test-audio. */
  audioFormat?: AudioFormat | null;
  /** Honoured only when kind === 'test-audio' (ADR-0057 (b)). */
  testAudio?: TestAudioConfig | null;
}

/** Per-device video output settings (ADR-0057 (f)). Mirrors C# `DeviceVideoSettings`. */
export interface DeviceVideoSettings {
  codec: DeviceVideoCodecToken;
  bitrateKbps: number;
  frameRateFps: number;
  gopSeconds: number;
}

/** Per-device audio output settings (ADR-0057 (f) + ADR-0068). Working rate stays 48 kHz; `sampleRate` is the encoder output rate (Opus forced 48000). */
export interface DeviceAudioSettings {
  codec: DeviceAudioCodecToken;
  bitrateKbps: number;
  sampleRate: number;
}

/** Composited canvas size ONLY — codec/bitrate/fps live on `DeviceVideoSettings` (ADR-0057 (f)). */
export interface DeviceOutput {
  width: number;
  height: number;
}

/**
 * Per-device output processing (ADR-0057 (c)): blur / voice-anon / instrumentation applied
 * post-compositor / pre-encode. The mirror page only reports whether a stage is on, so the
 * nested tuning shapes are NOT mirrored here — `enabled` is the only field this client reads
 * (full shapes live in the SourceAdminClient mirror). Null block / null member = stage off.
 */
export interface DeviceProcessingConfig {
  confidentiality?: { enabled: boolean } | null;
  audioPrivacy?: { enabled: boolean } | null;
  instrumentation?: { overlay: { enabled: boolean }; burst: { enabled: boolean; intervalSec: number } } | null;
}

/**
 * A Phase 10 virtual device (`devices[]`): 1..4 ordered video pool sources composited into a
 * DERIVED grid (layout computed from count — ADR-0057 (e)) plus concatenated audio, re-encoded
 * at per-device settings and published at `/devices/<name>`. Mirrors C# `VirtualDevice`.
 */
export interface VirtualDevice {
  /** Device name = RTSP mount segment `/devices/<name>`. */
  name: string;
  /** Ordered video pool source ids, 1..4 entries (index = quadrant). */
  videoSourceIds: string[];
  /** Ordered audio pool source ids; channels concatenated in list order. May be empty. */
  audioSourceIds: string[];
  video: DeviceVideoSettings;
  audio: DeviceAudioSettings;
  output: DeviceOutput;
  processing?: DeviceProcessingConfig | null;
}

/** Computed device layout wire-token (ADR-0057 (e)); emitted by C# ViewLayout [JsonConverter]. */
export type ViewLayoutToken = '1-up' | '2-up' | '2x2';

/**
 * One device's wire entry from GET /api/source/devices (proxied Source GET /api/devices).
 * Mirror of C# RizoCast.Contracts.Source.DeviceListEntry. `mountPath` (/devices/<name>, ADR-0044)
 * + `runnable`/`missingFields` are DERIVED (never stored in config) — control-plane selection
 * metadata for the Playback device selector (PlaybackDeviceBar), NOT media facts.
 */
export interface DeviceListEntry {
  device: VirtualDevice;
  mountPath: string;
  computedLayout: ViewLayoutToken;
  runnable: boolean;
  missingFields: string[];
}

/** Mirror of C# RizoCast.Contracts.Source.DeviceListResponse. */
export interface DeviceListResponse {
  devices: DeviceListEntry[];
}

/**
 * Node-global element selection per codec (ADR-0057 (f)). Bitrate/fps/GOP are PER-DEVICE.
 * Empty element = not selected → devices using the codec are not runnable.
 */
export interface EncoderElementConfig {
  element: string;
}

export interface EncoderConfig {
  h264: EncoderElementConfig;
  av1: EncoderElementConfig;
  aac: EncoderElementConfig;
  opus: EncoderElementConfig;
}

export interface SourceRtspConfig {
  /** Nullable in C# (RtspConfig.BindAddress) — null = bind all interfaces. */
  bindAddress: string | null;
  port: number;
  mountPoint: string;
  credentials: RtspCredentials;
}

export interface SourceConfig {
  listener: ListenerConfig;
  auth: AuthConfig;
  // null = plaintext HTTP/WS/RTSP; non-null = HTTPS+WSS+RTSPS (ADR-0037). Mirror of C# SourceConfig.Tls.
  tls: TlsConfig | null;
  /** Phase 10 video pool (ADR-0057 (a)). Mirror of C# SourceConfig.VideoSources. */
  videoSources: VideoPoolSource[];
  /** Phase 10 audio pool (ADR-0057 (a)). Mirror of C# SourceConfig.AudioSources. */
  audioSources: AudioPoolSource[];
  /** Phase 10 virtual devices (ADR-0044/0057). Mirror of C# SourceConfig.Devices. */
  devices: VirtualDevice[];
  encoder: EncoderConfig;
  rtsp: SourceRtspConfig;
}

export type VideoDeviceKind = 'mediaFoundation' | 'directShow' | 'decklink';
export type AudioDeviceKind = 'wasapi2' | 'asio' | 'decklink';
export type EncoderKind = 'hardware' | 'software';

export interface VideoDevice {
  id: string;
  kind: VideoDeviceKind;
  displayName: string;
  discoveryFields: Record<string, string>;
  formats: VideoFormat[];
}

export interface AudioDevice {
  id: string;
  kind: AudioDeviceKind;
  displayName: string;
  discoveryFields: Record<string, string>;
  formats: AudioFormat[];
}

export interface EncoderEntry {
  element: string;
  kind: EncoderKind;
  vendor?: string | null;
  available: boolean;
  profile?: string | null;
  unavailableReason?: string | null;
}

export interface CodecMap {
  video: { av1: EncoderEntry[]; h264: EncoderEntry[] };
  audio: { opus: EncoderEntry[]; aac: EncoderEntry[] };
  rtpPay: {
    av1: { element: string; available: boolean; unavailableReason?: string | null };
    h264: { element: string; available: boolean; unavailableReason?: string | null };
    opus: { element: string; available: boolean; unavailableReason?: string | null };
    aac: { element: string; available: boolean; unavailableReason?: string | null };
  };
}

export interface CaptureCatalog {
  revision: number;
  generatedAt: string;
  video: { devices: VideoDevice[] };
  audio: { devices: AudioDevice[] };
  codecMap: CodecMap;
}

export interface RuntimeHardwareInfo {
  detection: 'idle' | 'running';
  lastDetectionAt?: string | null;
}

export interface SourceRuntimeStatus {
  state: SourceRuntimeState;
  since?: string | null;
  pipelineStep?: SourceRuntimePipelineStep | null;
  lastError?: {
    code: string;
    message: string;
    occurredAt: string;
    pipelineStep?: SourceRuntimePipelineStep | null;
  } | null;
  // Mirrors C# RuntimeEncoderInfo — element names only; the coupled preset died with ADR-0057 (f).
  encoder?: { video: string; audio: string } | null;
  rtsp?: { url: string; clients: number } | null;
  hardware: RuntimeHardwareInfo;
}

// ─── Error response (all 4xx/5xx bodies) ─────────────────────────────────

export interface ErrorResponse {
  code: string;
  message: string;
  details?: unknown;
  traceId?: string | null;
}

// Snake_case codes mirroring RizoCast.Contracts.Errors.ErrorCodes (Receiver + Source).
// Only the codes the WebClient branches on are enumerated here — for everything
// else the raw `code` string from `ApiError.body.code` is used.
export const ErrorCode = {
  // Receiver-specific
  SourceUnreachable: 'source_unreachable',
  SourceRuntimeFailed: 'source_runtime_failed',
  RtspConnectFailed: 'rtsp_connect_failed',
  RtspDescribeFailed: 'rtsp_describe_failed',
  RtspStreamTimeout: 'rtsp_stream_timeout',
  RtspUnexpectedEos: 'rtsp_unexpected_eos',
  MediaFactsUnsupported: 'media_facts_unsupported',
  RecordingRootMissing: 'recording_root_missing',
  RecordingDiskFull: 'recording_disk_full',
  RecordingOverflow: 'recording_overflow',
  RecordingContainerUnsupported: 'recording_container_unsupported',
  DashRootMissing: 'dash_root_missing',
  DashBranchFailed: 'dash_branch_failed',
  NoUsableBranch: 'no_usable_branch',
  BranchStartupTimeout: 'branch_startup_timeout',
  // Device resolution at runtime/start (Receiver resolves deviceName → mount live,
  // ADR-0044). RuntimeControls branches on these via the raw `body.code` switch.
  DeviceNameRequired: 'device_name_required',
  DeviceNotFound: 'device_not_found',
  DeviceNotRunnable: 'device_not_runnable',
  // Shared
  RuntimeAlreadyRunning: 'runtime_already_running',
  RuntimeNotRunning: 'runtime_not_running',
  RuntimeInvalidTransition: 'runtime_invalid_transition',
  // Receiver config-write lock during runtime/active (mirrors Source ADR-0010
  // §"Runtime config writes rejected in starting/running/stopping" — surfaces
  // as 409 with this code from Receiver's ConfigEndpoints.PutConfig).
  ConfigWriteLocked: 'config_write_locked',
  InternalError: 'internal_error',
} as const;
