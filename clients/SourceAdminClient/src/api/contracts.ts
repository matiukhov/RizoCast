/**
 * Hand-mirrored TypeScript view of RizoCast.Contracts (Source slice).
 *
 * Why hand-written: see master-tracker blocker log entry "OQ2 revisit"
 * (2026-05-13). The set of DTOs consumed by SourceAdminClient is small,
 * Phase 1a acceptance is manual, and the existing C# DTO ↔ contracts.md
 * "same PR" discipline (CLAUDE.md §Doc maintenance protocol) already covers
 * synchronicity for the canonical source-of-truth markdown spec — extending
 * that discipline to this file is cheaper than wiring an NSwag/NJsonSchema
 * pipeline. TypeScript's structural checks will surface drift the moment a
 * consumer reads a field that no longer exists in JSON.
 *
 * Update rule: any change to RizoCast.Contracts/Source/*.cs,
 * RizoCast.Contracts/Runtime/*.cs, or RizoCast.Contracts/Errors/*.cs
 * MUST land with the corresponding edit here in the same PR.
 *
 * Spec: docs/contracts.md, docs/error-catalog.md, docs/runtime-states.md.
 */

// ─── Source config (POST /api/config GET, PUT) ───────────────────────────

export type AuthMode = 'disabled';

export type CredentialsMode = 'anonymous' | 'basic';

export type SampleFormatToken = 'S16LE' | 'S24LE' | 'S32LE' | 'F32LE';
export type FaceDetectorToken = 'yunet' | 'haar';
export type BlurMethodToken = 'gaussian' | 'pixelate';
export type VoiceAnonymizationMethodToken = 'mcadams';

// ── IP camera source (Phase 8, ADR-0038/0039) + desktop source (Phase 9, ADR-0040) ──
// Mirrors C# SourceType / IpCameraMode / IpCameraTransport closed enums.
// 'desktop' = d3d11screencapturesrc screen capture (raw path: preview/blur/overlay all apply).
// Audio for a desktop session comes from the ordinary audio device (no desktop-audio loopback —
// operator decision 2026-06-09, ADR-0041 Rejected).
export type SourceTypeToken = 'local-capture' | 'ipcamera' | 'desktop';
export type IpCameraModeToken = 'passthrough' | 'decode';
export type IpCameraTransportToken = 'tcp';

// ── Phase 10 split pools + virtual devices (ADR-0042/0043/0044, reshaped by ADR-0057) ──
// VideoSourceKind / AudioSourceKind mirror the C# split-pool discriminators (the mixed SourceKind
// died with the pool split). ViewLayout is COMPUTED from videoSourceIds.length — never stored;
// the former '4-up' synonym died with the manual layout selector (ADR-0057 (e)).
export type VideoSourceKindToken = 'local-capture' | 'ipcamera' | 'desktop' | 'test-video';
export type AudioSourceKindToken = 'mic' | 'test-audio';
export type ViewLayoutToken = '1-up' | '2-up' | '2x2';
// Device codec lanes are independent per ADR-0057 (f) — any combination is valid.
export type DeviceVideoCodecToken = 'av1' | 'h264';
export type DeviceAudioCodecToken = 'opus' | 'aac';

export type VideoBitDepth = 8 | 10 | 12;

export interface ListenerConfig {
  bindAddress: string;
  port: number;
}

export interface AuthConfig {
  mode: AuthMode;
}

export interface VideoFormat {
  width: number;
  height: number;
  frameRate: string;
  pixelFormat: string;
  bitDepth: VideoBitDepth;
}

/**
 * External RTSP IP-camera addressing (ADR-0038/0039). Mirrors C# `IpCameraConfig`. Only
 * present/honoured when `VideoPoolSource.kind === 'ipcamera'`. Codec facts come from the
 * camera's RTSP DESCRIBE, never this block — it carries addressing only. `passthrough` (default)
 * retransmits the encoded stream (no preview/privacy/overlay); `decode` re-encodes raw (full path).
 */
export interface IpCameraConfig {
  url: string;
  username?: string | null;
  password?: string | null;
  transport: IpCameraTransportToken;
  mode: IpCameraModeToken;
}

/**
 * Desktop / screen-capture addressing (ADR-0040). Mirrors C# `DesktopCaptureConfig`. Honoured only
 * when `VideoPoolSource.kind === 'desktop'`. The desktop has no DeviceMonitor deviceId — the
 * operator picks a numeric monitor index (mirrors the IP-camera free-form URL). `monitorIndex` -1 =
 * primary monitor. The whole monitor is captured (sub-region crop dropped 2026-06-09 per operator).
 */
export interface DesktopCaptureConfig {
  /** Zero-based d3d11screencapturesrc monitor-index. -1 = primary monitor (element default). */
  monitorIndex: number;
  /** Capture frame rate (whole fps). The ONLY format knob for desktop — width/height are always the
   *  monitor's native resolution, resolved at runtime from the Source/Monitor device caps (ADR-0040). */
  frameRate: number;
  /** Render the mouse cursor (d3d11screencapturesrc show-cursor). Default false. */
  showCursor: boolean;
}

export interface AudioFormat {
  sampleRate: number;
  channelCount: number;
  sampleFormat: SampleFormatToken;
}

/**
 * Synthetic video source profile (ADR-0057 (b)): the videotestsrc bin is pinned to this raw format.
 * Honoured only when `VideoPoolSource.kind === 'test-video'`. Mirrors C# `TestVideoConfig`.
 */
export interface TestVideoConfig {
  video: VideoFormat;
}

/**
 * Synthetic audio source profile (ADR-0057 (b)): per-channel routing tones at the 48 kHz working
 * rate. Honoured only when `AudioPoolSource.kind === 'test-audio'`. Mirrors C# `TestAudioConfig`.
 */
export interface TestAudioConfig {
  /** Channel count of the synthesized stream; must be >= 1 for the source to be runnable. */
  channelCount: number;
}

/**
 * One entry in the Phase 10 VIDEO pool (`videoSources[]`). Mirrors C# `VideoPoolSource`
 * (ADR-0057 (a) — the mixed `PoolSource` was split into video/audio pools). Flat, discriminated by
 * `kind`; only the field(s) meaningful for `kind` are honoured. Identity rules (ADR-0057 (g)):
 * `id` is internal/auto-generated (UI convention `vs-` + 4 hex; never operator-typed, never shown);
 * `name` is resolved from the hardware map at add time (device enumeration / monitor name /
 * URL-derived / auto "Test video N") — the operator never types a name.
 */
export interface VideoPoolSource {
  id: string;
  name: string;
  kind: VideoSourceKindToken;
  /** local-capture addressing. null = not yet configured. Ignored for the other kinds. */
  deviceId?: string | null;
  /** Honoured only when kind === 'ipcamera'. Codec facts come from the camera DESCRIBE, never this block. */
  ipCamera?: IpCameraConfig | null;
  /** Honoured only when kind === 'desktop' (ADR-0040). */
  desktop?: DesktopCaptureConfig | null;
  /** Capture format for local-capture (and the ipcamera-decode re-pin target). Ignored for desktop (native) and test-video. */
  videoFormat?: VideoFormat | null;
  /** Honoured only when kind === 'test-video' (ADR-0057 (b)). null on a test-video source = not runnable. */
  testVideo?: TestVideoConfig | null;
}

/**
 * One entry in the Phase 10 AUDIO pool (`audioSources[]`). Mirrors C# `AudioPoolSource`
 * (ADR-0057 (a)). Same identity rules as `VideoPoolSource` (UI id convention `as-` + 4 hex).
 */
export interface AudioPoolSource {
  id: string;
  name: string;
  kind: AudioSourceKindToken;
  /** mic addressing. null = not yet configured. Ignored for test-audio. */
  deviceId?: string | null;
  /** Editable capture profile for kind === 'mic' (from the device capability list). Ignored for test-audio. */
  audioFormat?: AudioFormat | null;
  /** Honoured only when kind === 'test-audio' (ADR-0057 (b)). null on a test-audio source = not runnable. */
  testAudio?: TestAudioConfig | null;
}

/** Per-device video output settings (ADR-0057 (f)). Mirrors C# `DeviceVideoSettings`. */
export interface DeviceVideoSettings {
  codec: DeviceVideoCodecToken;
  bitrateKbps: number;
  /** INTEGER fps pinned on the device compositor (UI presets 15/24/25/30/50/60; pipeline builds "N/1"). */
  frameRateFps: number;
  /** Per-device encoder GOP in seconds. Default 1.6 (ADR-0029 LL-DASH cadence alignment). */
  gopSeconds: number;
}

/**
 * Per-device audio output settings (ADR-0057 (f) + ADR-0068). The internal working rate stays a constant
 * 48 kHz; `sampleRate` is the rate the device encoder re-samples to. Mirrors C# `DeviceAudioSettings`.
 */
export interface DeviceAudioSettings {
  codec: DeviceAudioCodecToken;
  bitrateKbps: number;
  /**
   * Output sample rate (Hz). Operator-selectable for AAC; IGNORED for Opus — the Source forces 48000
   * (ADR-0051: Opus RTP/CMAF clock is fixed at 48 kHz) and the editor locks the control.
   */
  sampleRate: number;
}

/** Composited canvas size ONLY — codec/bitrate/fps moved to `DeviceVideoSettings` (ADR-0057 (f)). Mirrors C# `DeviceOutput`. */
export interface DeviceOutput {
  width: number;
  height: number;
}

/**
 * Per-device output processing (ADR-0057 (c)): applied post-compositor / pre-encode. Null block or
 * null member = stage off. Mirrors C# `DeviceProcessingConfig`. Privacy is a property of the DEVICE
 * OUTPUT, not of the source.
 */
export interface DeviceProcessingConfig {
  confidentiality?: ConfidentialityConfig | null;
  audioPrivacy?: AudioPrivacyConfig | null;
  instrumentation?: InstrumentationConfig | null;
}

/**
 * A Phase 10 virtual device (`devices[]`): an ordered set of 0..4 video pool sources composited into
 * a DERIVED grid (list index = quadrant; layout computed from count — ADR-0057 (e)), plus concatenated
 * audio from ordered audio pool sources, processed and re-encoded at per-device settings, published at
 * `/devices/<name>`. Floor is >=1 of {video, audio}: a device may be audio-only (0 video iff >=1 audio
 * -> audio-only mount, audio takes pay0) or video-only (>=1 video, 0 audio) — ADR-0058. Mirrors C#
 * `VirtualDevice` (ADR-0043/0044/0057/0058). Not validated at save (ADR-0010).
 */
export interface VirtualDevice {
  /** Device name = middle RTSP mount segment `/<prefix>/<name>/<suffix>` (pattern `^[a-zA-Z0-9._-]{1,32}$`; dot allowed). */
  name: string;
  /** Stable internal device id (`dev-` + 4 hex), server-authoritative. Used to address edit/delete
   *  targets instead of array index so live cross-tab config updates can't hit the wrong row (ADR-0065).
   *  Always present from the server snapshot; `newVirtualDevice` mints one for a brand-new device. */
  id: string;
  /** Optional leading mount-path segment, replacing the default `devices`. null/blank -> `/devices/<name>`. */
  mountPrefix?: string | null;
  /** Optional trailing mount-path segment appended after the name. null/blank -> omitted. */
  mountSuffix?: string | null;
  /** Ordered video pool source ids, 0..4 entries (index = quadrant) — replaces the deleted layout + cells[].
   *  0 entries valid iff audioSourceIds non-empty -> audio-only device (ADR-0058). */
  videoSourceIds: string[];
  /** Ordered audio pool source ids (mics + test-audio); channels concatenated in list order. May be empty
   *  (video-only); must be >=1 when videoSourceIds is empty (audio-only device, ADR-0058). */
  audioSourceIds: string[];
  video: DeviceVideoSettings;
  audio: DeviceAudioSettings;
  output: DeviceOutput;
  /** Optional per-device processing (blur / voice-anon / instrumentation). null = all stages off. */
  processing?: DeviceProcessingConfig | null;
}

/** Payload of a `config` state message — raw config + its two derived projections (ADR-0065). */
export interface ConfigUpdate {
  config: SourceConfig;
  sources: SourceListResponse;
  devices: DeviceListResponse;
}

/** Full snapshot pushed on every `/api/state/ws` (re)connect (ADR-0065). */
export interface StateSnapshot {
  config: SourceConfig;
  sources: SourceListResponse;
  devices: DeviceListResponse;
  catalog: CaptureCatalog;
  monitors: CaptureCatalogMonitors;
  detection: HardwareDetectionStatus;
  runtime: RuntimeStatus;
  capture: CaptureStatus;
  /** Number of admin UI browsers currently connected to the state WebSocket. ADR-0065. */
  adminConnections: number;
  /** Per-device RTSP runtime state (active flag + viewer count). */
  deviceRuntime: DeviceRuntimeEntry[];
}

/** Payload of a `levels` state message — one device's levels (ADR-0065). */
export interface DeviceLevelsMessage {
  deviceName: string;
  levels: DeviceLevelsResponse;
}

/** Response of `GET /api/sources` — both pools in one envelope (ADR-0057 (a)). Mirrors C# `SourceListResponse`. */
export interface SourceListResponse {
  videoSources: VideoPoolSource[];
  audioSources: AudioPoolSource[];
}

/** Response of `GET /api/devices` — devices plus derived mount/layout/runnability. Mirrors C# `DeviceListResponse` (ADR-0044). */
export interface DeviceListResponse {
  devices: DeviceListEntry[];
}

/** One device's wire entry: stored device + derived mount path + computed layout + runtime runnability. Mirrors C# `DeviceListEntry`. */
export interface DeviceListEntry {
  device: VirtualDevice;
  /** Derived RTSP mount path `/devices/<name>` (ADR-0044); never persisted. */
  mountPath: string;
  /** Derived ViewLayout wire token — closed enum on the C# side, computed, never stored (ADR-0057 (e)). */
  computedLayout: ViewLayoutToken;
  /** True when all referenced pool sources resolve and the device is runnable. */
  runnable: boolean;
  /** Dotted reasons it is not runnable (empty when `runnable`). */
  missingFields: string[];
}

/**
 * Node-global element selection per codec (ADR-0057 (f)): which GStreamer element implements each
 * codec, from the codec map. Bitrate/fps/GOP are PER-DEVICE (`DeviceVideoSettings`/`DeviceAudioSettings`);
 * the audio output sample rate is per-device too (`DeviceAudioSettings.sampleRate`, Opus pinned 48 kHz).
 * Empty element = not selected -> devices using
 * the codec are not runnable. Mirrors C# `EncoderConfig`/`EncoderElementConfig`.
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

export interface RtspCredentials {
  mode: CredentialsMode;
  username?: string | null;
  password?: string | null;
}

export interface RtspConfig {
  bindAddress: string;
  port: number;
  mountPoint: string;
  credentials: RtspCredentials;
}

export interface InstrumentationOverlayConfig {
  enabled: boolean;
}

export interface InstrumentationBurstConfig {
  enabled: boolean;
  /**
   * Running-time burst period in seconds. Must be > 0 when `enabled` is true.
   */
  intervalSec: number;
}

/**
 * Diagnostic instrumentation on a virtual device's output (`devices[].processing.instrumentation` —
 * ADR-0057 (c); the former node-global block and its test-mode gating are deleted). Overlay is applied
 * AFTER blur (timestamps are never blurred); the burst-mix bridge lives in audio track 0 only. Both
 * flags off (or block null/missing) → zero overhead.
 */
export interface InstrumentationConfig {
  overlay: InstrumentationOverlayConfig;
  burst: InstrumentationBurstConfig;
}

/**
 * Device-output best-effort face blur (ADR-0035 mechanics, device-anchored per ADR-0057 (c) —
 * `devices[].processing.confidentiality`). Mirrors the C# `ConfidentialityConfig`
 * record. When `enabled`, the device pipeline detects faces every `detectEveryNFrames`th frame on a
 * `downscaleWidth`-wide copy, scales the boxes back up + expands by `marginPercent`, holds them
 * between detect frames, and obscures each region via `method` (`kernelSize` = blur cell size in px:
 * the ROI is downscaled to ~ROI/kernelSize cells then upscaled, so larger = stronger). Read once at
 * producer open; a config save recycles the producer
 * (ADR-0019). Optional in the contract — the form normalizes a null/missing block to a
 * default-off block on load. `confidenceThreshold` is YuNet-only (Haar has no per-face score).
 */
export interface ConfidentialityConfig {
  enabled: boolean;
  detector: FaceDetectorToken;
  detectEveryNFrames: number;
  downscaleWidth: number;
  marginPercent: number;
  method: BlurMethodToken;
  kernelSize: number;
  confidenceThreshold: number;
}

/**
 * Device-output best-effort voice anonymization (ADR-0036 mechanics, device-anchored per ADR-0057 (c) —
 * `devices[].processing.audioPrivacy`). Mirrors the C# `AudioPrivacyConfig` record. When `enabled`, each
 * device audio track splices an `appsink → DSP → appsrc` bridge before the audio tee and applies a randomized-α McAdams
 * formant transform, so words stay intelligible but the speaker's identity/voiceprint is removed and
 * there is no fixed inverse. Read once at producer open; a config save recycles the producer
 * (ADR-0019). Optional in the contract — the form normalizes a null/missing block to a default-off
 * block on load. Only `enabled` is surfaced in the UI; the tuning fields ride their defaults
 * (hand-editable in source.config.json for the rare tuner). `pitchSemitones` is reserved and must be 0.
 */
export interface AudioPrivacyConfig {
  enabled: boolean;
  method: VoiceAnonymizationMethodToken;
  mcAdamsAlphaMin: number;
  mcAdamsAlphaMax: number;
  frameMs: number;
  hopMs: number;
  lpcOrder: number;
  pitchSemitones: number;
}

export type TlsCertKindToken = 'pfx' | 'pem';

/** TLS config mirror of C# RizoCast.Contracts.Source.TlsConfig (ADR-0037). null parent = plaintext. */
export interface TlsConfig {
  certKind: TlsCertKindToken;
  certificatePath: string;
  keyPath: string | null;
  password: string | null;
}

export interface SourceConfig {
  listener: ListenerConfig;
  auth: AuthConfig;
  // null = plaintext HTTP/WS/RTSP; non-null = HTTPS+WSS+RTSPS (ADR-0037). Mirror of C# SourceConfig.Tls.
  tls: TlsConfig | null;
  /** Phase 10 video pool (ADR-0057 (a)). Mirror of C# SourceConfig.VideoSources. Default empty. */
  videoSources: VideoPoolSource[];
  /** Phase 10 audio pool (ADR-0057 (a)). Mirror of C# SourceConfig.AudioSources. Default empty. */
  audioSources: AudioPoolSource[];
  /** Phase 10 virtual devices (ADR-0044/0057). Mirror of C# SourceConfig.Devices. Default empty. */
  devices: VirtualDevice[];
  encoder: EncoderConfig;
  rtsp: RtspConfig;
}

// ─── Capture catalog (GET /api/capture/catalog) ──────────────────────────

export type VideoDeviceKind = 'mediaFoundation' | 'directShow' | 'decklink';
export type AudioDeviceKind = 'wasapi2' | 'asio' | 'decklink';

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

// ─── Desktop monitors (GET /api/capture/monitors — LIVE, not cached) ─────
// Mirrors C# DesktopMonitor / CaptureCatalogMonitors (ADR-0040). Served by a dedicated live
// endpoint — NEVER folded into CaptureCatalog (the connected-display set is volatile).
export interface DesktopMonitor {
  index: number;
  displayName: string;
  width: number;
  height: number;
  x: number;
  y: number;
  primary: boolean;
  adapterDescription: string;
}
export interface CaptureCatalogMonitors { devices: DesktopMonitor[]; }

export type EncoderKind = 'hardware' | 'software';

export interface EncoderEntry {
  element: string;
  kind: EncoderKind;
  vendor?: string | null;
  available: boolean;
  profile?: string | null;
  unavailableReason?: string | null;
}

export interface RtpPayEntry {
  element: string;
  available: boolean;
  unavailableReason?: string | null;
}

export interface CodecMap {
  video: {
    av1: EncoderEntry[];
    h264: EncoderEntry[];
  };
  audio: {
    opus: EncoderEntry[];
    aac: EncoderEntry[];
  };
  rtpPay: {
    av1: RtpPayEntry;
    h264: RtpPayEntry;
    opus: RtpPayEntry;
    aac: RtpPayEntry;
  };
}

export interface CaptureCatalog {
  revision: number;
  generatedAt: string;
  video: { devices: VideoDevice[] };
  audio: { devices: AudioDevice[] };
  codecMap: CodecMap;
}

// ─── Capture status / hardware detection ─────────────────────────────────

export interface CaptureChannelStatus {
  deviceId: string;
  open: boolean;
}

export interface CaptureStatus {
  video: CaptureChannelStatus;
  audio: CaptureChannelStatus;
  /**
   * Phase 1b: shared capture pipeline lifecycle snapshot (ADR-0011 §Server-side status).
   * Reflects the ref-counted state of the producer pipeline that backs RTSP + preview.
   */
  lifecycle: CaptureLifecycleStatus;
  /** Active RTSP client sessions across all mounts — the operator-facing Viewers count. ADR-0065. */
  viewers: number;
}

export type LifecycleStateValue = 'closed' | 'open' | 'grace';

export interface CaptureLifecycleStatus {
  /** Current state: closed=no consumers/hardware released; open=≥1 consumer/hardware active; grace=no consumers but 15-s timer running. */
  pipeline: LifecycleStateValue;
  /** Total number of active consumer slots. */
  consumerCount: number;
  /** Per-kind breakdown — keys are "rtsp" | "preview" | "manual" per ADR-0011; kinds with zero slots are omitted. */
  consumers: Record<string, number>;
  /** UTC ISO-8601 when grace window ends; null outside grace state. */
  graceUntil?: string | null;
  /** UTC ISO-8601 of most recent 0→1 transition; null while closed. */
  openedAt?: string | null;
}

// ─── Device levels (GET /api/devices/{name}/levels — ADR-0057 (d)) ────────
// Replaces the per-source LevelsResponse (GET /api/capture/levels deleted in W10.9 I3).
// Measured POST-processing (after voice-anon/burst, before encode) on the device's
// concatenated audio tracks; polled at ~5 Hz while a device card is expanded (W10.10 J2).

export interface DeviceLevelsResponse {
  /** UTC ISO-8601 of the newest level reading, or null when the device is idle (no preview / no RTSP client / 300 ms TTL expired). */
  generatedAt: string | null;
  /** Per-channel reading in device track-concatenation order; empty = idle. */
  channels: LevelsChannel[];
}

export interface LevelsChannel {
  /** Neutral label "ch1".."chN" — device audio is an unpositioned concatenation (ADR-0057 (i)). */
  label: string;
  /** Peak dBFS in this window (typically [-90, 0]; clipping near 0). */
  peak: number;
  /** RMS dBFS in this window; always ≤ peak. */
  rms: number;
}

export type HardwareDetectionState = 'idle' | 'running';

export interface HardwareDetectionProgress {
  step: string;
  percent: number;
  message?: string | null;
}

export interface HardwareDetectionStatus {
  state: HardwareDetectionState;
  mode?: string | null;
  progress?: HardwareDetectionProgress | null;
  startedAt?: string | null;
  finishedAt?: string | null;
  lastError?: string | null;
}

// ─── Runtime status (GET /api/runtime/status + WS) ───────────────────────

export type SourceRuntimeState =
  | 'idle' | 'starting' | 'running' | 'stopping' | 'failed';

export type RuntimePipelineStep =
  | 'validate-config' | 'resolve-hardware' | 'open-capture'
  | 'build-pipeline' | 'start-rtsp-server' | 'pipeline-playing'
  | 'rtsp-output'
  | 'stop-rtsp-server' | 'teardown-pipeline' | 'close-capture';

export interface RuntimeEncoderInfo {
  video: string;
  audio: string;
}

export interface RuntimeRtspInfo {
  url: string;
  clients: number;
}

export interface RuntimeHardwareInfo {
  detection: HardwareDetectionState;
  lastDetectionAt?: string | null;
}

export interface RuntimeLastError {
  code: string;
  message: string;
  occurredAt: string;
  pipelineStep?: RuntimePipelineStep | null;
}

export interface RuntimeStatus {
  state: SourceRuntimeState;
  since?: string | null;
  pipelineStep?: RuntimePipelineStep | null;
  lastError?: RuntimeLastError | null;
  encoder?: RuntimeEncoderInfo | null;
  rtsp?: RuntimeRtspInfo | null;
  hardware: RuntimeHardwareInfo;
}

// ─── Device runtime (WS slice "device-runtime") ──────────────────────────

/** Per-device RTSP runtime state pushed by the state WS (`device-runtime` message / snapshot slice). */
export interface DeviceRuntimeEntry {
  name: string;
  /** True when the device's RTSP media is prepared and streaming. */
  active: boolean;
  /** Number of RTSP clients currently playing this device's mount. */
  viewers: number;
}

// ─── Error response (all 4xx/5xx bodies) ─────────────────────────────────

export interface ErrorResponse {
  code: string;
  message: string;
  details?: unknown;
  traceId?: string | null;
}

// Snake_case codes mirroring RizoCast.Contracts.Errors.ErrorCodes.
export const ErrorCode = {
  ConfigNotRunnable: 'config_not_runnable',
  EncoderUnavailable: 'encoder_unavailable',
  // Renamed from encoder_preset_mismatch when EncoderPreset was replaced by per-device codecs
  // (ADR-0057 (f)); docs/error-catalog.md syncs in wave K1.
  EncoderCodecMismatch: 'encoder_codec_mismatch',
  CaptureDeviceMissing: 'capture_device_missing',
  CaptureOpenFailed: 'capture_open_failed',
  PipelineBuildFailed: 'pipeline_build_failed',
  RtspServerStartFailed: 'rtsp_server_start_failed',
  HardwareDetectionBusy: 'hardware_detection_busy',
  HardwareDetectionFailed: 'hardware_detection_failed',
  RuntimeInvalidTransition: 'runtime_invalid_transition',
  RuntimeAlreadyRunning: 'runtime_already_running',
  RuntimeNotRunning: 'runtime_not_running',
  // preview_unavailable deleted in W10.9 I3 — only emitter was the per-source levels endpoint.
  // auth_not_supported deleted (ADR-0071) — RTSP basic-auth is now fully supported server-side.
  EncoderParamInvalid: 'encoder_param_invalid',
  InternalError: 'internal_error',
  // Phase 8 IP camera (ADR-0038/0039). Declared now; runtime emission lands at mount/probe in a later block.
  IpCameraConnectFailed: 'ip_camera_connect_failed',
  IpCameraCodecUnsupported: 'ip_camera_codec_unsupported',
  // Phase 9 desktop capture (ADR-0040). Fail-fast at producer-open / runtime-start when
  // d3d11screencapturesrc is absent from the bundle or the monitor index is out of range.
  DesktopCaptureUnavailable: 'desktop_capture_unavailable',
  // Phase 10 virtual devices (ADR-0042/0043/0044). Surfaced at device mount / composition.
  ViewSourceUnresolved: 'view_source_unresolved',
  DeviceNotRunnable: 'device_not_runnable',
  DeviceMountConflict: 'device_mount_conflict',
  // W10.9 I3 (ADR-0057 (d)): 404 from GET /api/devices/{name}/preview|levels for an unknown name.
  DeviceNotFound: 'device_not_found',
  // W10.12 (ADR-0058): 409 from GET /api/devices/{name}/preview on an audio-only device (0 video,
  // >=1 audio). The UI never hits this path (audio-only devices render a levels-only modal that polls
  // /levels, never /preview) — mirrored here only to keep the 3-way C#<->ts<->md error-code set complete.
  DeviceVideoAbsent: 'device_video_absent',
  // Phase 7 TLS codes (tls_cert_load_failed / rtsps_handshake_failed / tls_trust_failed)
  // are intentionally NOT enumerated here: tls_cert_load_failed is a Source boot-fatal (the
  // host never serves, so SourceAdminClient cannot receive it in a response body), and
  // rtsps_handshake_failed / tls_trust_failed are Receiver-side codes not surfaced through the
  // Source API this client consumes. Add them only if a SourceAdminClient UI path begins
  // branching on them (mirrors RizoCast.Contracts.Errors.ErrorCodes — ADR-0037).
} as const;
