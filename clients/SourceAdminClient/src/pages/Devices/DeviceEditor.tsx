/**
 * Full device editor modal (W10.10 J2, ADR-0057).
 *
 * Seven sections: name/mount · video sources · audio sources · video settings · audio settings ·
 * output canvas · processing (blur / voice-anon / overlay / burst). Uses a local draft pattern
 * (useState + patch()) — NOT react-hook-form — so a single keystroke never re-renders the
 * DevicesPage list above it (the modal is portalled / fully contained). onCommit hands the
 * finished VirtualDevice to the parent for a full-document PUT /api/config.
 *
 * Performance contract: all callbacks are `useCallback`, derived values are `useMemo`. The preview
 * image sub-panel is NOT mounted inside the editor — it lives on the DevicesPage card and is
 * toggled independently (no remount on every draft change).
 */

import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type {
  AudioPoolSource,
  AudioPrivacyConfig,
  ConfidentialityConfig,
  DeviceAudioSettings,
  DeviceProcessingConfig,
  DeviceVideoSettings,
  DeviceOutput,
  SourceConfig,
  VideoPoolSource,
  VirtualDevice,
} from '../../api/contracts';
import {
  computedLayout,
  deriveTrackPlan,
  layoutGeometry,
  layoutLabel,
  newVirtualDevice,
  audioSourceKindLabel,
  videoSourceKindLabel,
} from '../../lib/poolModel';
import {
  AUDIO_PRIVACY_DEFAULT,
  CONFIDENTIALITY_DEFAULT,
  INSTRUMENTATION_DEFAULT,
  type BlurPresetId,
  nearestBlurPreset,
  resolveBlurPreset,
} from '../../lib/configDefaults';
import { SourceOrderPicker } from './SourceOrderPicker';
import { AddIcon, ClipboardIcon, GearIcon } from '../../components/icons';
import { pushToast } from '../../lib/toast';
import { copyText } from '../../lib/clipboard';
import { useStateCatalog, useStateMonitors } from '../../state/StateProvider';
import { AddSourcePicker } from '../Sources/AddSourcePicker';
import { VideoSourceEditor, AudioSourceEditor } from '../Sources/SourceEditor';

// ─── Audio output helpers ─────────────────────────────────────────────────────

/** Opus's mandatory sample rate (RFC 7587/7845) — the Source forces it (ADR-0051/0068). */
const OPUS_SAMPLE_RATE = 48000;

/** Selectable AAC output sample-rate presets (Hz). 48000 first = matches the working rate (no resample). */
const AUDIO_SAMPLE_RATES = [48000, 44100, 32000, 22050, 16000, 8000] as const;

// ─── Name validation ──────────────────────────────────────────────────────────

/** Pattern mirrors the VirtualDevice.name C# contract: alphanumeric + . + _ + - (1–32 chars).
 *  The dot is allowed because the name is an RTSP mount-path segment and dotted device names
 *  (e.g. `media.amp`) are a legitimate operator convention; it carries no special meaning in the path. */
const NAME_PATTERN = /^[a-zA-Z0-9._-]{1,32}$/;

function validateName(name: string, takenNames: string[]): string | null {
  if (name.trim().length === 0) return 'Name is required.';
  if (!NAME_PATTERN.test(name)) return 'Use only letters, digits, . _ and - (1–32 chars).';
  if (takenNames.includes(name)) return 'Name already in use by another device.';
  return null;
}

// ─── Processing section helpers ───────────────────────────────────────────────

/** Ensure the processing block is non-null and return it — used when a toggle is switched on. */
function ensureProcessing(draft: VirtualDevice): DeviceProcessingConfig {
  return draft.processing ?? {};
}

// ─── Layout-template helpers ───────────────────────────────────────────────────

/** The statically-known raw video format of a source, or null. Desktop captures at native
 *  monitor resolution (resolved at runtime) and ip-camera shape comes from the RTSP stream, so
 *  neither has a profile to draw — those cells fill the whole quadrant instead of letterboxing. */
function sourceVideoFormat(s: VideoPoolSource): { width: number; height: number } | null {
  const f = s.kind === 'test-video' ? s.testVideo?.video : s.kind === 'local-capture' ? s.videoFormat : null;
  return f && f.width > 0 && f.height > 0 ? { width: f.width, height: f.height } : null;
}

/** Source pixel aspect (w/h) when statically known, else null (fill the cell). */
function sourceAspect(s: VideoPoolSource): number | null {
  const f = sourceVideoFormat(s);
  return f ? f.width / f.height : null;
}

/** Short "W×H" profile label when statically known, else null. */
function sourceProfile(s: VideoPoolSource): string | null {
  const f = sourceVideoFormat(s);
  return f ? `${f.width}×${f.height}` : null;
}

/** Frame rate string "num/den" → a compact fps label ("30", "29.97"), or null if unparseable. */
function fpsLabel(frameRate: string): string | null {
  const [numStr, denStr] = frameRate.split('/');
  const num = Number(numStr);
  const den = Number(denStr ?? '1');
  if (!Number.isFinite(num) || !Number.isFinite(den) || den === 0) return null;
  const v = num / den;
  return Number.isInteger(v) ? String(v) : v.toFixed(2);
}

/** Order-picker detail chip for a video source: "W×H @ N fps" when the format is statically known
 *  (test-video / local-capture), else undefined (desktop native res / ip-camera stream). */
function videoDetail(s: VideoPoolSource): string | undefined {
  const f = s.kind === 'test-video' ? s.testVideo?.video : s.kind === 'local-capture' ? s.videoFormat : null;
  if (!f || f.width <= 0 || f.height <= 0) return undefined;
  const fps = fpsLabel(f.frameRate);
  return fps ? `${f.width}×${f.height} @ ${fps} fps` : `${f.width}×${f.height}`;
}

// ─── Props ────────────────────────────────────────────────────────────────────

interface DeviceEditorProps {
  /** Existing device being edited, or null for create. */
  initial: VirtualDevice | null;
  /** Full config — pools (videoSources / audioSources) + TLS flag for mount scheme. */
  config: SourceConfig;
  /** Names already used by OTHER devices (collision guard; excludes the device being edited). */
  takenNames: string[];
  onCommit: (device: VirtualDevice) => void;
  /** Persist a brand-new video pool source (mirrors the Sources tab add-flow); the editor then
   *  references its id from the device draft. */
  onCreateVideoSource: (src: VideoPoolSource) => void;
  /** Audio counterpart of {@link onCreateVideoSource}. */
  onCreateAudioSource: (src: AudioPoolSource) => void;
  onCancel: () => void;
}

/**
 * Modal editor for one VirtualDevice. Manages its own draft; saves via onCommit(device).
 * Rendered only while editor mode !== 'closed' in DevicesPage, so no teardown cost on close.
 */
export function DeviceEditor({
  initial,
  config,
  takenNames,
  onCommit,
  onCreateVideoSource,
  onCreateAudioSource,
  onCancel,
}: DeviceEditorProps): React.JSX.Element {
  // Start from the existing device or a fresh default. `newVirtualDevice('')` gives the canonical
  // empty shape; name is blank so the operator must type one before saving.
  const [draft, setDraft] = useState<VirtualDevice>(() => {
    const base = initial ?? newVirtualDevice('');
    // Legacy devices saved before the mount-prefix field carry mountPrefix == null. Coalesce to the
    // effective default "devices" so the field reflects the real path and stays editable/clearable
    // (an explicit "" then removes the segment). New devices already default to "devices".
    return base.mountPrefix == null ? { ...base, mountPrefix: 'devices' } : base;
  });

  // Stable top-level patch: merges a partial update into the draft without touching other fields.
  const patch = useCallback((p: Partial<VirtualDevice>) => {
    setDraft((d) => ({ ...d, ...p }));
  }, []);

  // ── Section patches ────────────────────────────────────────────────────────
  const patchVideo = useCallback((p: Partial<DeviceVideoSettings>) => {
    setDraft((d) => ({ ...d, video: { ...d.video, ...p } }));
  }, []);

  const patchAudio = useCallback((p: Partial<DeviceAudioSettings>) => {
    setDraft((d) => ({ ...d, audio: { ...d.audio, ...p } }));
  }, []);

  const patchOutput = useCallback((p: Partial<DeviceOutput>) => {
    setDraft((d) => ({ ...d, output: { ...d.output, ...p } }));
  }, []);

  const patchProcessing = useCallback((p: Partial<DeviceProcessingConfig>) => {
    setDraft((d) => ({ ...d, processing: { ...ensureProcessing(d), ...p } }));
  }, []);

  // ── Derived values ─────────────────────────────────────────────────────────
  const nameError = useMemo(() => validateName(draft.name, takenNames), [draft.name, takenNames]);

  const layout = useMemo(
    () => computedLayout(draft.videoSourceIds.length),
    [draft.videoSourceIds.length],
  );
  const { cols, rows, quadrantCount } = useMemo(() => layoutGeometry(layout), [layout]);

  // Audio track plan: resolve each audio source's channel count then chunk ≤4ch per track.
  // Audio sources created this session but not yet in config (dedup-merged so a rapid second create
  // sees a unique id/name; mirrors pendingVideo). Declared before trackPlan, which resolves through it.
  const [pendingAudio, setPendingAudio] = useState<AudioPoolSource[]>([]);
  const mergedAudioSources = useMemo(() => {
    const byId = new Map<string, AudioPoolSource>();
    for (const s of config.audioSources) byId.set(s.id, s);
    for (const s of pendingAudio) if (!byId.has(s.id)) byId.set(s.id, s);
    return [...byId.values()];
  }, [config.audioSources, pendingAudio]);

  const trackPlan = useMemo(() => {
    const channelCounts = draft.audioSourceIds.map((id) => {
      const src = mergedAudioSources.find((s) => s.id === id);
      if (!src) return 0;
      if (src.kind === 'mic') return src.audioFormat?.channelCount ?? 1;
      if (src.kind === 'test-audio') return src.testAudio?.channelCount ?? 2;
      return 0;
    });
    return deriveTrackPlan(channelCounts);
  }, [draft.audioSourceIds, mergedAudioSources]);

  // Current processing sub-blocks (null-safe fallbacks to defaults for form controls).
  const proc = draft.processing ?? {};
  const confidentiality: ConfidentialityConfig = proc.confidentiality ?? { ...CONFIDENTIALITY_DEFAULT };
  const audioPrivacy: AudioPrivacyConfig = proc.audioPrivacy ?? { ...AUDIO_PRIVACY_DEFAULT };
  const instrumentation = proc.instrumentation ?? { ...INSTRUMENTATION_DEFAULT };

  // Blur preset: derived from current kernelSize so the dropdown reflects existing state.
  const blurPreset: BlurPresetId = useMemo(
    () => nearestBlurPreset(confidentiality),
    [confidentiality],
  );

  // Scheme for mount URL preview: rtsps when TLS is configured (ADR-0055).
  const rtspScheme = config.tls != null ? 'rtsps' : 'rtsp';
  const rtspPort = config.rtsp.port;
  const rtspHost = config.listener.bindAddress === '0.0.0.0' ? 'host' : config.listener.bindAddress;
  // Mount path /[<prefix>/]<name>[/<suffix>] — mirror of the C# VirtualDeviceMount.Build. The draft
  // always carries an explicit prefix (defaulted to "devices" on init), so an empty string here means
  // the operator cleared it → NO leading segment. Suffix is omitted when blank. Each segment is
  // trimmed of surrounding whitespace/slashes.
  const trimSegment = (raw: string | null | undefined): string => (raw ?? '').trim().replace(/^\/+|\/+$/g, '');
  const mountHead = trimSegment(draft.mountPrefix);
  const mountTail = trimSegment(draft.mountSuffix);
  const mountName = draft.name || '<name>';
  const mountHeadPart = mountHead.length > 0 ? `${mountHead}/` : '';
  const mountPath = mountTail.length > 0
    ? `/${mountHeadPart}${mountName}/${mountTail}`
    : `/${mountHeadPart}${mountName}`;
  const mountPreview = `${rtspScheme}://${rtspHost}:${rtspPort}${mountPath}`;

  // Copy-to-clipboard for the read-only mount URL (localhost is a secure context, so the
  // Clipboard API is available for the loopback admin UI).
  const [mountCopied, setMountCopied] = useState(false);
  // Video-output settings live in a sub-modal (gear): canvas size/fps, codec/bitrate/GOP, AND the
  // layout-template drag-and-drop reorder. The modal edits the draft LIVE (the preview updates), so
  // Cancel must restore the whole slice captured on open (output + video + source order); Save keeps.
  const [canvasOpen, setCanvasOpen] = useState(false);
  const canvasSnapshotRef = useRef<{ output: DeviceOutput; video: DeviceVideoSettings; videoSourceIds: string[] } | null>(null);
  const openCanvas = (): void => {
    canvasSnapshotRef.current = {
      output: { ...draft.output },
      video: { ...draft.video },
      videoSourceIds: [...draft.videoSourceIds],
    };
    setCanvasOpen(true);
  };
  const closeCanvas = (save: boolean): void => {
    const snap = canvasSnapshotRef.current;
    if (!save && snap !== null) {
      setDraft((d) => ({ ...d, output: snap.output, video: snap.video, videoSourceIds: snap.videoSourceIds }));
    }
    canvasSnapshotRef.current = null;
    setCanvasOpen(false);
  };

  // Audio output settings (codec + bitrate) sub-modal — same Cancel-restores-snapshot / Save-keeps
  // contract as the video gear modal.
  const [audioSettingsOpen, setAudioSettingsOpen] = useState(false);
  const audioSnapshotRef = useRef<DeviceAudioSettings | null>(null);
  const openAudioSettings = (): void => {
    audioSnapshotRef.current = { ...draft.audio };
    setAudioSettingsOpen(true);
  };
  const closeAudioSettings = (save: boolean): void => {
    const snap = audioSnapshotRef.current;
    if (!save && snap !== null) {
      setDraft((d) => ({ ...d, audio: snap }));
    }
    audioSnapshotRef.current = null;
    setAudioSettingsOpen(false);
  };

  // Mount path (prefix/suffix) sub-modal — opened by the gear next to the Name field. Create-device
  // is now a one-field gesture (just the Name → /devices/<name>); the optional /<prefix>/<name>/<suffix>
  // segments live behind the gear so they don't clutter the common case (operator request 2026-06-20).
  // Same Cancel-restores-snapshot / Save-keeps contract as the video/audio gear modals.
  const [mountOpen, setMountOpen] = useState(false);
  const mountSnapshotRef = useRef<{ mountPrefix: string | null; mountSuffix: string | null } | null>(null);
  const openMount = (): void => {
    mountSnapshotRef.current = { mountPrefix: draft.mountPrefix ?? null, mountSuffix: draft.mountSuffix ?? null };
    setMountOpen(true);
  };
  const closeMount = (save: boolean): void => {
    const snap = mountSnapshotRef.current;
    if (!save && snap !== null) {
      setDraft((d) => ({ ...d, mountPrefix: snap.mountPrefix, mountSuffix: snap.mountSuffix }));
    }
    mountSnapshotRef.current = null;
    setMountOpen(false);
  };

  // Drag-and-drop reordering of video sources on the Video output template. The dragged cell index
  // is kept in a ref (no re-render needed mid-drag); dragOverIndex drives the drop-target highlight.
  const dragIndexRef = useRef<number | null>(null);
  const [dragOverIndex, setDragOverIndex] = useState<number | null>(null);

  // Move a video source from one quadrant index to another (HTML5 DnD on the preview cells). Only
  // FILLED cells are drag sources/targets; index = position in videoSourceIds (= quadrant, ADR-0057 (e)).
  const reorderVideo = useCallback((from: number, to: number) => {
    setDraft((d) => {
      const ids = d.videoSourceIds.slice();
      if (from === to || from < 0 || to < 0 || from >= ids.length || to >= ids.length) return d;
      const [moved] = ids.splice(from, 1);
      ids.splice(to, 0, moved as string);
      return { ...d, videoSourceIds: ids };
    });
  }, []);

  // ── Add-video-source flow ────────────────────────────────────────────────────
  // 'select' = add an EXISTING pool source; 'pick'/'edit' = create a NEW pool source (Sources-tab
  // flow: AddSourcePicker → SourceEditor). Catalog + monitors feed the new-source picker/editor.
  const [videoAdd, setVideoAdd] = useState<
    | { mode: 'closed' }
    | { mode: 'select' }
    | { mode: 'pick' }
    | { mode: 'edit'; draft: VideoPoolSource }
  >({ mode: 'closed' });
  const catalog = useStateCatalog();
  const monitors = useStateMonitors()?.devices ?? null;

  const atMaxVideo = draft.videoSourceIds.length >= 4;

  // Sources created THIS session but not yet reflected in the config prop (the pool PUT is async).
  // Merged into the pool below so a rapid second create still sees them — otherwise AddSourcePicker
  // would mint a DUPLICATE id/name ("Test video 1" again) off a stale pool, which then makes a
  // later delete look like it removes "all Test video X" (the ids/names collided). Deduped by id, so
  // once the refetch lands the config copy wins and pending entries are harmless.
  const [pendingVideo, setPendingVideo] = useState<VideoPoolSource[]>([]);
  const mergedVideoSources = useMemo(() => {
    const byId = new Map<string, VideoPoolSource>();
    for (const s of config.videoSources) byId.set(s.id, s);
    for (const s of pendingVideo) if (!byId.has(s.id)) byId.set(s.id, s);
    return [...byId.values()];
  }, [config.videoSources, pendingVideo]);

  // Pool sources not yet referenced by this device — offered in the "Select source" modal.
  const selectableVideo = useMemo(
    () => mergedVideoSources.filter((s) => !draft.videoSourceIds.includes(s.id)),
    [mergedVideoSources, draft.videoSourceIds],
  );

  // Add an EXISTING pool source id (capped at the 4-quadrant limit).
  const addExistingVideo = useCallback((id: string) => {
    setDraft((d) =>
      d.videoSourceIds.includes(id) || d.videoSourceIds.length >= 4
        ? d
        : { ...d, videoSourceIds: [...d.videoSourceIds, id] },
    );
  }, []);

  // New-source flow: hardware pick → SourceEditor draft. Plain functions (the React Compiler
  // memoizes the component) — a manual useCallback with the union/cast trips preserve-manual-memoization.
  const onNewVideoPick = (src: VideoPoolSource | AudioPoolSource): void => {
    setVideoAdd({ mode: 'edit', draft: src as VideoPoolSource });
  };
  // SourceEditor commit: persist the new pool source, track it locally (so an immediate second create
  // sees a unique id/name), add it straight to THIS device, then close the add-flow. Saving a new
  // source means the operator wants it on the device — no need to bounce back to the Select list
  // (operator request 2026-06-18). Cancel in the editor still returns to Select (see onCancel below).
  const onNewVideoCommit = (src: VideoPoolSource): void => {
    onCreateVideoSource(src);
    setPendingVideo((p) => [...p, src]);
    addExistingVideo(src.id);
    setVideoAdd({ mode: 'closed' });
  };

  // ── Add-audio-source flow (mirror of the video flow; audio has no 4-source cap) ───────────────
  const [audioAdd, setAudioAdd] = useState<
    | { mode: 'closed' }
    | { mode: 'select' }
    | { mode: 'pick' }
    | { mode: 'edit'; draft: AudioPoolSource }
  >({ mode: 'closed' });
  const selectableAudio = useMemo(
    () => mergedAudioSources.filter((s) => !draft.audioSourceIds.includes(s.id)),
    [mergedAudioSources, draft.audioSourceIds],
  );
  const addExistingAudio = useCallback((id: string) => {
    setDraft((d) => (d.audioSourceIds.includes(id) ? d : { ...d, audioSourceIds: [...d.audioSourceIds, id] }));
  }, []);
  const onNewAudioPick = (src: VideoPoolSource | AudioPoolSource): void => {
    setAudioAdd({ mode: 'edit', draft: src as AudioPoolSource });
  };
  // Mirror of onNewVideoCommit: persist, track, add straight to the device, close the flow.
  const onNewAudioCommit = (src: AudioPoolSource): void => {
    onCreateAudioSource(src);
    setPendingAudio((p) => [...p, src]);
    addExistingAudio(src.id);
    setAudioAdd({ mode: 'closed' });
  };

  const onCopyMount = useCallback(() => {
    void copyText(mountPreview).then((ok) => {
      if (ok) { setMountCopied(true); window.setTimeout(() => setMountCopied(false), 1500); }
      else pushToast('error', 'Copy failed', 'Copy the URL manually');
    });
  }, [mountPreview]);

  // ── Commit guard ───────────────────────────────────────────────────────────
  // ≥1 of video/audio — an audio-only device (0 video + ≥1 audio) is now valid (ADR-0058),
  // symmetric to the existing video-only case. The runnability floor flipped from "1..4 video
  // required" to "≥1 of {video, audio}", so the UI must no longer force a video source.
  // The device-level floor "≥1 of {video, audio}" (ADR-0058) is unmet only when BOTH lanes are empty.
  // Drives the empty-list error on the pickers: once either lane has a source, neither lane is
  // individually required, so the per-picker "At least one source is required." hint is suppressed.
  const noSources = draft.videoSourceIds.length === 0 && draft.audioSourceIds.length === 0;
  const canCommit = nameError === null && !noSources;

  const handleCommit = useCallback(() => {
    if (!canCommit) return;
    onCommit(draft);
  }, [canCommit, draft, onCommit]);

  // ── Keyboard UX (operator request 2026-06-20): Enter = save, Esc = close ──────
  // Routed to the TOPMOST open dialog so a key never falls through to the editor beneath it. The
  // nested source flows (AddSourcePicker / SourceEditor in 'pick'/'edit') own their own inputs, so we
  // only step them back on Esc and leave Enter to them; the plain Select list has no single primary
  // action, so Enter is a no-op there too. `isComposing` guard keeps an IME confirm-Enter from saving.
  useEffect(() => {
    const onKey = (e: KeyboardEvent): void => {
      if (e.isComposing) return;
      if (e.key === 'Escape') {
        e.preventDefault();
        if (videoAdd.mode === 'pick' || videoAdd.mode === 'edit') setVideoAdd({ mode: 'select' });
        else if (audioAdd.mode === 'pick' || audioAdd.mode === 'edit') setAudioAdd({ mode: 'select' });
        else if (videoAdd.mode === 'select') setVideoAdd({ mode: 'closed' });
        else if (audioAdd.mode === 'select') setAudioAdd({ mode: 'closed' });
        else if (mountOpen) closeMount(false);
        else if (canvasOpen) closeCanvas(false);
        else if (audioSettingsOpen) closeAudioSettings(false);
        else onCancel();
        return;
      }
      if (e.key === 'Enter') {
        // Don't hijack Enter inside the nested source flows / select list (their own inputs + no single
        // primary action). Sub-modals save their slice; otherwise commit the device.
        if (videoAdd.mode !== 'closed' || audioAdd.mode !== 'closed') return;
        if (mountOpen) { e.preventDefault(); closeMount(true); return; }
        if (canvasOpen) { e.preventDefault(); closeCanvas(true); return; }
        if (audioSettingsOpen) { e.preventDefault(); closeAudioSettings(true); return; }
        if (canCommit) { e.preventDefault(); handleCommit(); }
      }
    };
    document.addEventListener('keydown', onKey);
    return () => document.removeEventListener('keydown', onKey);
    // close* helpers are stable enough (refs + functional setState); the open-flags + commit guard
    // re-bind the listener so it always sees the current topmost dialog.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [videoAdd.mode, audioAdd.mode, mountOpen, canvasOpen, audioSettingsOpen, canCommit, handleCommit, onCancel]);

  // ── Pool source lists for pickers ──────────────────────────────────────────
  // Map to the shape SourceOrderPicker expects: id, name, kind.
  const videoSourceOptions = useMemo(
    () => mergedVideoSources.map((s) => ({ id: s.id, name: s.name, kind: s.kind, detail: videoDetail(s) })),
    [mergedVideoSources],
  );
  const audioSourceOptions = useMemo(
    () => mergedAudioSources.map((s) => ({
      id: s.id,
      name: s.name,
      kind: s.kind,
      // Surface a mic's channel count in the order-picker chip (e.g. "mic · 2ch").
      detail: s.kind === 'mic' && s.audioFormat?.channelCount ? `${s.audioFormat.channelCount}ch` : undefined,
    })),
    [mergedAudioSources],
  );

  // ── Layout template (composition preview) ───────────────────────────────────
  // One descriptor per quadrant: filled cells carry the source name + its real profile/aspect so
  // the template can letterbox the source inside the cell; excess slots (count < quadrantCount)
  // render as the compositor's background-black quadrant.
  const gridCells = useMemo(
    () =>
      Array.from({ length: quadrantCount }, (_, i) => {
        const id = draft.videoSourceIds[i];
        if (id === undefined) {
          return { filled: false, label: '', aspect: null as number | null, profile: null as string | null };
        }
        const src = mergedVideoSources.find((s) => s.id === id);
        if (src === undefined) {
          return { filled: true, label: id, aspect: null as number | null, profile: null as string | null };
        }
        return { filled: true, label: src.name, aspect: sourceAspect(src), profile: sourceProfile(src) };
      }),
    [quadrantCount, draft.videoSourceIds, mergedVideoSources],
  );

  // Real W:H aspect of the chosen Output canvas and of ONE layout cell (all cells in a layout share
  // it): cell = canvas/cols × canvas/rows ⇒ cellAspect = outAspect × rows / cols. Used to decide
  // whether each source letterboxes (binds width) or pillarboxes (binds height) inside its cell.
  const outAspect =
    draft.output.width > 0 && draft.output.height > 0 ? draft.output.width / draft.output.height : 16 / 9;
  const cellAspect = (outAspect * rows) / cols;

  return (
    <>
    <div className="editor-backdrop" role="dialog" aria-modal="true" aria-label="Device editor">
      <div className="editor-panel editor-panel--wide">
        <div className="editor-panel__head">
          <h2 className="editor-panel__title">
            {initial ? `Edit device: ${initial.name}` : 'Create device'}
          </h2>
          <button type="button" className="editor-panel__close" aria-label="Close" onClick={onCancel}>
            ×
          </button>
        </div>

        <div className="editor-panel__body">

          {/* ── 1. Name + mount ──────────────────────────────────────────────────── */}
          <section className="editor-section">
            <h3 className="editor-section__title editor-section__title--row">
              <span>Mount</span>
              {/* Mount badge — the device's derived RTSP endpoint (ADR-0044). Shown once the name is valid. */}
              <span className="section-badges">
                {!nameError && draft.name && <span className="section-badge">{mountPreview}</span>}
              </span>
              <div className="editor-section__actions">
                {!nameError && draft.name && (
                  <button
                    type="button"
                    className="btn-icon"
                    onClick={onCopyMount}
                    title={mountCopied ? 'Copied' : 'Copy mount URL'}
                    aria-label={mountCopied ? 'Copied' : 'Copy mount URL'}
                  >
                    <ClipboardIcon checked={mountCopied} />
                  </button>
                )}
                {/* Mount prefix/suffix live behind this gear so create-device is a one-field (Name) gesture;
                    the default path /devices/<name> needs no interaction (operator request 2026-06-20). */}
                <button
                  type="button"
                  className="btn-icon btn-icon--settings"
                  aria-label="Edit mount path (prefix / suffix)"
                  title="Edit mount path (prefix / suffix)"
                  onClick={openMount}
                >
                  <GearIcon />
                </button>
              </div>
            </h3>
            {/* Only the device Name is edited inline — the operator types a name and the mount defaults to
                /devices/<name>. Prefix/suffix overrides are one gear-click away (see the Mount path modal). */}
            <div className="field field--stack">
              <label className="field__label" htmlFor="dev-name">Name</label>
              <input
                id="dev-name"
                type="text"
                className={`field__input${nameError ? ' field__input--error' : ''}`}
                value={draft.name}
                maxLength={32}
                placeholder="Device name"
                aria-label="Device name"
                autoFocus
                onChange={(e) => patch({ name: e.target.value })}
              />
            </div>
            {nameError && <p className="field__error">{nameError}</p>}
          </section>

          {/* ── 2. Video (sources · output · settings — merged) ──────────────────── */}
          <section className="editor-section">
            <h3 className="editor-section__title editor-section__title--row">
              <span>Video sources ({draft.videoSourceIds.length})</span>
              {/* Output profile badges + gear shown only once ≥1 video source is added (empty span keeps
                  the 3-column grid so the actions stay right-aligned). */}
              <span className="section-badges">
                {draft.videoSourceIds.length > 0 && (
                  <>
                    <span className="section-badge">{layoutLabel(layout)}</span>
                    <span className="section-badge">{draft.output.width}×{draft.output.height} @ {draft.video.frameRateFps} fps</span>
                    <span className="section-badge">{draft.video.codec === 'av1' ? 'AV1' : 'H.264'} @ {draft.video.bitrateKbps} kbps</span>
                  </>
                )}
              </span>
              <div className="editor-section__actions">
                {draft.videoSourceIds.length > 0 && (
                  <button
                    type="button"
                    className="btn-icon btn-icon--settings"
                    aria-label="Edit video output settings"
                    title="Edit video output settings"
                    onClick={openCanvas}
                  >
                    <GearIcon />
                  </button>
                )}
                <button
                  type="button"
                  className="btn-icon btn-icon--add"
                  disabled={atMaxVideo}
                  aria-label="Add video source"
                  title={atMaxVideo ? 'Maximum 4 sources' : 'Add video source'}
                  onClick={() => setVideoAdd({ mode: 'select' })}
                >
                  <AddIcon />
                </button>
              </div>
            </h3>
            <SourceOrderPicker
              selectedIds={draft.videoSourceIds}
              availableSources={videoSourceOptions}
              maxCount={4}
              reorder={false}
              showAdd={false}
              showEmptyError={noSources}
              onChange={(ids) => patch({ videoSourceIds: ids })}
            />
            {/* Codec lives inline on the form (operator request 2026-06-18) — only two codecs exist,
                so a segmented radio is faster than opening the gear sub-modal. Bitrate/fps/GOP/canvas
                stay behind the gear. Shown only once ≥1 video source exists, mirroring the gear. */}
            {draft.videoSourceIds.length > 0 && (
              <div className="field field--stack" style={{ marginTop: 12 }}>
                <div className="radio-group">
                  <label className="radio-option">
                    <input
                      type="radio"
                      name="dev-video-codec"
                      checked={draft.video.codec === 'h264'}
                      onChange={() => patchVideo({ codec: 'h264' })}
                    />
                    H.264
                  </label>
                  <label className="radio-option">
                    <input
                      type="radio"
                      name="dev-video-codec"
                      checked={draft.video.codec === 'av1'}
                      onChange={() => patchVideo({ codec: 'av1' })}
                    />
                    AV1
                  </label>
                </div>
              </div>
            )}
          </section>

          {/* ── 3. Audio sources ─────────────────────────────────────────────────── */}
          <section className="editor-section">
            <h3 className="editor-section__title editor-section__title--row">
              <span>Audio sources ({draft.audioSourceIds.length})</span>
              {/* Track-plan + output profile badges + gear shown only once ≥1 audio source is added
                  (empty span keeps the 3-column grid so the actions stay right-aligned). */}
              <span className="section-badges">
                {draft.audioSourceIds.length > 0 && (
                  <>
                    {trackPlan.length > 0 && (
                      <span className="section-badge">
                        {trackPlan.length} track{trackPlan.length === 1 ? '' : 's'}: {trackPlan.map((n) => `${n}ch`).join(' + ')}
                      </span>
                    )}
                    <span className="section-badge">
                      {draft.audio.codec === 'opus' ? 'Opus' : 'AAC'} @ {draft.audio.bitrateKbps} kbps ·{' '}
                      {((draft.audio.codec === 'opus' ? OPUS_SAMPLE_RATE : draft.audio.sampleRate) / 1000).toLocaleString(undefined, { maximumFractionDigits: 3 })} kHz
                    </span>
                  </>
                )}
              </span>
              <div className="editor-section__actions">
                {draft.audioSourceIds.length > 0 && (
                  <button
                    type="button"
                    className="btn-icon btn-icon--settings"
                    aria-label="Edit audio output settings"
                    title="Edit audio output settings"
                    onClick={openAudioSettings}
                  >
                    <GearIcon />
                  </button>
                )}
                <button
                  type="button"
                  className="btn-icon btn-icon--add"
                  aria-label="Add audio source"
                  title="Add audio source"
                  onClick={() => setAudioAdd({ mode: 'select' })}
                >
                  <AddIcon />
                </button>
              </div>
            </h3>
            <SourceOrderPicker
              selectedIds={draft.audioSourceIds}
              availableSources={audioSourceOptions}
              showAdd={false}
              showEmptyError={noSources}
              onChange={(ids) => patch({ audioSourceIds: ids })}
            />
            {/* Audio codec inline radio (mirror of the video one) — only AAC/Opus, so no sub-modal
                needed; bitrate stays behind the gear. Shown once ≥1 audio source exists. */}
            {draft.audioSourceIds.length > 0 && (
              <div className="field field--stack" style={{ marginTop: 12 }}>
                <div className="radio-group">
                  <label className="radio-option">
                    <input
                      type="radio"
                      name="dev-audio-codec"
                      checked={draft.audio.codec === 'aac'}
                      onChange={() => patchAudio({ codec: 'aac' })}
                    />
                    AAC
                  </label>
                  <label className="radio-option">
                    <input
                      type="radio"
                      name="dev-audio-codec"
                      checked={draft.audio.codec === 'opus'}
                      // Opus is fixed at 48 kHz (ADR-0051); pin the stored rate on switch so the config
                      // is honest and the locked dropdown shows the effective value.
                      onChange={() => patchAudio({ codec: 'opus', sampleRate: OPUS_SAMPLE_RATE })}
                    />
                    Opus
                  </label>
                </div>
              </div>
            )}
          </section>

          {/* ── 4. Processing ─────────────────────────────────────────────────────── */}
          <section className="editor-section">
            <h3 className="editor-section__title">Processing</h3>

            {/* 7a: Face blur — video-lane processing only (managed appsink→OpenCV bridge pre-tee, ADR-0035).
                 Hidden on an audio-only device (0 video sources): there is no video lane to blur, and
                 enabling it would fail-fast at runtime/start with pipeline_build_failed (ADR-0058). */}
            {draft.videoSourceIds.length > 0 && (
            <div className="field field--check">
              <label className="field__label">
                <input
                  type="checkbox"
                  checked={confidentiality.enabled}
                  onChange={(e) => {
                    if (e.target.checked) {
                      // Enable with the current (or default) preset kernelSize.
                      patchProcessing({
                        confidentiality: resolveBlurPreset(blurPreset),
                      });
                    } else {
                      patchProcessing({
                        confidentiality: { ...CONFIDENTIALITY_DEFAULT, enabled: false },
                      });
                    }
                  }}
                />{' '}
                Face blur (best-effort)
              </label>
              {confidentiality.enabled && (
                <div className="field field--indented">
                  <label className="field__label" htmlFor="dev-blur-preset">Strength</label>
                  <select
                    id="dev-blur-preset"
                    className="field__select"
                    value={blurPreset}
                    onChange={(e) => {
                      patchProcessing({
                        confidentiality: resolveBlurPreset(e.target.value as BlurPresetId),
                      });
                    }}
                  >
                    <option value="low">Low (kernel 32)</option>
                    <option value="normal">Normal (kernel 64)</option>
                    <option value="max">Max (kernel 128)</option>
                  </select>
                </div>
              )}
            </div>
            )}

            {/* 7b: Voice anonymization — enable only; tuning fields ride AUDIO_PRIVACY_DEFAULT (ADR-0036). */}
            <div className="field field--check">
              <label className="field__label">
                <input
                  type="checkbox"
                  checked={audioPrivacy.enabled}
                  onChange={(e) => {
                    patchProcessing({
                      audioPrivacy: { ...AUDIO_PRIVACY_DEFAULT, enabled: e.target.checked },
                    });
                  }}
                />{' '}
                Voice anonymization (McAdams formant)
              </label>
            </div>

            {/* 7c: Timestamp overlay — video-lane element (timeoverlay in the compositor output, ADR-0056).
                 Hidden on an audio-only device: no video lane to draw on (ADR-0058). */}
            {draft.videoSourceIds.length > 0 && (
            <div className="field field--check">
              <label className="field__label">
                <input
                  type="checkbox"
                  checked={instrumentation.overlay.enabled}
                  onChange={(e) => {
                    patchProcessing({
                      instrumentation: {
                        ...INSTRUMENTATION_DEFAULT,
                        ...instrumentation,
                        overlay: { enabled: e.target.checked },
                      },
                    });
                  }}
                />{' '}
                Timestamp overlay
              </label>
            </div>
            )}

            {/* 7d: Burst tone — ADR-0056 burst-mix bridge diagnostic tone injected pre-tee. */}
            <div className="field field--check">
              <label className="field__label">
                <input
                  type="checkbox"
                  checked={instrumentation.burst.enabled}
                  onChange={(e) => {
                    patchProcessing({
                      instrumentation: {
                        ...INSTRUMENTATION_DEFAULT,
                        ...instrumentation,
                        burst: { ...instrumentation.burst, enabled: e.target.checked },
                      },
                    });
                  }}
                />{' '}
                Diagnostic burst tone
              </label>
              {instrumentation.burst.enabled && (
                <div className="field field--indented">
                  <label className="field__label" htmlFor="dev-burst-interval">
                    Interval (seconds)
                  </label>
                  <input
                    id="dev-burst-interval"
                    type="number"
                    className="field__input"
                    min={1}
                    value={instrumentation.burst.intervalSec}
                    onChange={(e) => {
                      patchProcessing({
                        instrumentation: {
                          ...INSTRUMENTATION_DEFAULT,
                          ...instrumentation,
                          burst: {
                            enabled: true,
                            intervalSec: Math.max(1, Number(e.target.value)),
                          },
                        },
                      });
                    }}
                  />
                </div>
              )}
            </div>
          </section>

        </div>

        {/* ── Footer: device-shape hint (left) + cancel / save ──────────────── */}
        <div className="editor-panel__foot">
          {/* video-only / audio-only mode hint — informational; margin-right:auto keeps the buttons
              right-aligned. An audio-only device mounts an RTSP stream with no video lane (ADR-0058). */}
          {draft.videoSourceIds.length > 0 && draft.audioSourceIds.length === 0 && (
            <p className="field__hint" style={{ marginRight: 'auto' }}>No audio sources — video-only device.</p>
          )}
          {draft.videoSourceIds.length === 0 && draft.audioSourceIds.length > 0 && (
            <p className="field__hint" style={{ marginRight: 'auto' }}>No video sources — audio-only device.</p>
          )}
          <button type="button" className="btn" onClick={onCancel}>
            Cancel
          </button>
          <button
            type="button"
            className="btn btn--primary"
            disabled={!canCommit}
            title={!canCommit ? (nameError ?? 'Fix errors before saving') : undefined}
            onClick={handleCommit}
          >
            {initial ? 'Save' : 'Create'}
          </button>
        </div>
      </div>
    </div>

    {/* Canvas settings sub-modal — resolution + output frame rate. Edits the draft live (the
        composition preview updates as values change); Cancel restores the pre-open snapshot, Save keeps. */}
    {canvasOpen && (
      <div className="editor-backdrop" role="presentation" onClick={() => closeCanvas(false)}>
        <div
          className="editor-panel"
          style={{ maxWidth: 460 }}
          role="dialog"
          aria-modal="true"
          aria-label="Canvas settings"
          onClick={(e) => e.stopPropagation()}
        >
          <div className="editor-panel__head">
            <h2 className="editor-panel__title">Video output</h2>
            <button type="button" className="editor-panel__close" aria-label="Cancel" onClick={() => closeCanvas(false)}>
              ×
            </button>
          </div>
          <div className="editor-panel__body">
            {/* Row 1: bitrate + fps (codec moved to the main form as a radio group, ADR-0057 settings
                are otherwise unchanged). */}
            <div className="field-pair">
              <div className="field field--stack">
                <label className="field__label" htmlFor="dev-vbitrate">Bitrate (kbps)</label>
                <input
                  id="dev-vbitrate"
                  type="number"
                  className="field__input"
                  min={100}
                  value={draft.video.bitrateKbps}
                  onChange={(e) => patchVideo({ bitrateKbps: Math.max(100, Number(e.target.value)) })}
                />
              </div>
              <div className="field field--stack">
                <label className="field__label" htmlFor="dev-vfps">FPS</label>
                <select
                  id="dev-vfps"
                  className="field__select"
                  value={draft.video.frameRateFps}
                  onChange={(e) => patchVideo({ frameRateFps: Number(e.target.value) })}
                >
                  {[15, 24, 25, 30, 50, 60].map((fps) => (
                    <option key={fps} value={fps}>{fps}</option>
                  ))}
                </select>
              </div>
            </div>
            {/* Row 2: GOP. */}
            <div className="field-pair">
              <div className="field field--stack">
                <label className="field__label" htmlFor="dev-vgop">GOP (seconds)</label>
                <input
                  id="dev-vgop"
                  type="number"
                  className="field__input"
                  min={0.1}
                  step={0.1}
                  value={draft.video.gopSeconds}
                  onChange={(e) => patchVideo({ gopSeconds: Math.max(0.1, Number(e.target.value)) })}
                />
                {draft.video.gopSeconds !== 1.6 && (
                  <p className="field__hint">Non-1.6 s GOP shifts LL-DASH latency.</p>
                )}
              </div>
            </div>
            {/* Row 3: presets (stacked — label above the buttons; canvas size is set ONLY here). */}
            <div className="field field--stack">
              <span className="field__label">Presets</span>
              <div className="field__row">
                <button type="button" className="btn" onClick={() => patchOutput({ width: 854, height: 480 })}>480p</button>
                <button type="button" className="btn" onClick={() => patchOutput({ width: 1280, height: 720 })}>720p</button>
                <button type="button" className="btn" onClick={() => patchOutput({ width: 1920, height: 1080 })}>1080p</button>
              </div>
            </div>
            {/* Row 4: width + height (read-only — set via presets so the aspect can't be broken). */}
            <div className="field-pair">
              <div className="field field--stack">
                <label className="field__label" htmlFor="dev-width">Width (px)</label>
                <input id="dev-width" type="number" className="field__input field__readonly" readOnly tabIndex={-1} value={draft.output.width} />
              </div>
              <div className="field field--stack">
                <label className="field__label" htmlFor="dev-height">Height (px)</label>
                <input id="dev-height" type="number" className="field__input field__readonly" readOnly tabIndex={-1} value={draft.output.height} />
              </div>
            </div>
            {/* Row 5: composition preview with dimension labels (width on top, height rotated on the
                left) + drag-and-drop reorder (index = quadrant; cells letterbox the source aspect). */}
            <div className="canvas-dim">
              <div className="canvas-dim__width">{draft.output.width}</div>
              <div className="canvas-dim__row">
                <span className="canvas-dim__height">{draft.output.height}</span>
                <div
                  className="layout-template"
                  style={{ aspectRatio: `${draft.output.width} / ${draft.output.height}` }}
                >
                  <div
                    className="layout-template__grid"
                    style={{
                      gridTemplateColumns: `repeat(${cols}, 1fr)`,
                      gridTemplateRows: `repeat(${rows}, 1fr)`,
                    }}
                  >
                    {gridCells.map((cell, i) => (
                      <div
                        key={i}
                        className={
                          `layout-template__cell` +
                          (cell.filled ? ' layout-template__cell--draggable' : ' layout-template__cell--empty') +
                          (dragOverIndex === i && cell.filled ? ' layout-template__cell--dragover' : '')
                        }
                        title={
                          cell.filled
                            ? `${cell.label}${cell.profile !== null ? ` · ${cell.profile}` : ''} — drag to reorder`
                            : 'Empty slot (background black)'
                        }
                        draggable={cell.filled}
                        onDragStart={(e) => {
                          if (!cell.filled) return;
                          dragIndexRef.current = i;
                          e.dataTransfer.effectAllowed = 'move';
                        }}
                        onDragOver={(e) => {
                          if (cell.filled && dragIndexRef.current !== null) {
                            e.preventDefault();
                            if (dragOverIndex !== i) setDragOverIndex(i);
                          }
                        }}
                        onDragLeave={() => { if (dragOverIndex === i) setDragOverIndex(null); }}
                        onDrop={(e) => {
                          e.preventDefault();
                          const from = dragIndexRef.current;
                          if (from !== null && cell.filled) reorderVideo(from, i);
                          dragIndexRef.current = null;
                          setDragOverIndex(null);
                        }}
                        onDragEnd={() => { dragIndexRef.current = null; setDragOverIndex(null); }}
                      >
                        {cell.filled ? (
                          <div
                            className="layout-template__media"
                            style={
                              cell.aspect === null
                                ? { width: '100%', height: '100%' }
                                : cell.aspect >= cellAspect
                                  ? { width: '100%', aspectRatio: `${cell.aspect}` }
                                  : { height: '100%', aspectRatio: `${cell.aspect}` }
                            }
                          >
                            <span className="layout-template__num">{i + 1}</span>
                            <span className="layout-template__label">{cell.label}</span>
                            {cell.profile !== null && (
                              <span className="layout-template__profile">{cell.profile}</span>
                            )}
                          </div>
                        ) : (
                          <span className="layout-template__empty-text">empty</span>
                        )}
                      </div>
                    ))}
                  </div>
                </div>
              </div>
            </div>
            <p className="field__hint" style={{ textAlign: 'center' }}>Drag the cells to reorder.</p>
          </div>
          <div className="editor-panel__foot">
            <button type="button" className="btn" onClick={() => closeCanvas(false)}>
              Cancel
            </button>
            <button type="button" className="btn btn--primary" onClick={() => closeCanvas(true)}>
              Save
            </button>
          </div>
        </div>
      </div>
    )}

    {/* Audio output settings (codec + bitrate) — gear modal mirroring the video one. */}
    {audioSettingsOpen && (
      <div className="editor-backdrop" role="presentation" onClick={() => closeAudioSettings(false)}>
        <div
          className="editor-panel"
          style={{ maxWidth: 460 }}
          role="dialog"
          aria-modal="true"
          aria-label="Audio output"
          onClick={(e) => e.stopPropagation()}
        >
          <div className="editor-panel__head">
            <h2 className="editor-panel__title">Audio output</h2>
            <button type="button" className="editor-panel__close" aria-label="Cancel" onClick={() => closeAudioSettings(false)}>
              ×
            </button>
          </div>
          <div className="editor-panel__body">
            {/* Codec moved to the main form as a radio group; bitrate + output sample rate remain here. */}
            <div className="field field--stack">
              <label className="field__label" htmlFor="dev-abitrate">Bitrate (kbps)</label>
              <input
                id="dev-abitrate"
                type="number"
                className="field__input"
                min={32}
                value={draft.audio.bitrateKbps}
                onChange={(e) => patchAudio({ bitrateKbps: Math.max(32, Number(e.target.value)) })}
              />
            </div>
            {/* Output sample rate (ADR-0068). AAC: operator-selectable preset; the encoder resamples the
                48 kHz working rate to it. Opus: locked to 48 kHz (its RTP/CMAF clock is fixed — ADR-0051),
                with an info icon explaining why the control is disabled. */}
            <div className="field field--stack" style={{ marginTop: 12 }}>
              <label className="field__label" htmlFor="dev-arate">
                Output sample rate (Hz)
                {draft.audio.codec === 'opus' && (
                  <span
                    className="field__hint-icon"
                    aria-label="Opus is fixed at 48 kHz: its RTP and CMAF/DASH clock is locked to 48000 (RFC 7587/7845). Switch the codec to AAC to change the sample rate."
                    title="Opus is fixed at 48 kHz: its RTP and CMAF/DASH clock is locked to 48000 (RFC 7587/7845). Switch the codec to AAC to change the sample rate."
                    style={{ marginLeft: 6, cursor: 'help' }}
                  >
                    ⓘ
                  </span>
                )}
              </label>
              <select
                id="dev-arate"
                className="field__input"
                disabled={draft.audio.codec === 'opus'}
                value={draft.audio.codec === 'opus' ? OPUS_SAMPLE_RATE : draft.audio.sampleRate}
                onChange={(e) => patchAudio({ sampleRate: Number(e.target.value) })}
              >
                {AUDIO_SAMPLE_RATES.map((r) => (
                  <option key={r} value={r}>
                    {(r / 1000).toLocaleString(undefined, { maximumFractionDigits: 3 })} kHz
                  </option>
                ))}
              </select>
              {draft.audio.codec === 'opus' && (
                <p className="field__hint">Locked to 48 kHz for Opus (RTP/CMAF clock is fixed — ADR-0051).</p>
              )}
            </div>
          </div>
          <div className="editor-panel__foot">
            <button type="button" className="btn" onClick={() => closeAudioSettings(false)}>
              Cancel
            </button>
            <button type="button" className="btn btn--primary" onClick={() => closeAudioSettings(true)}>
              Save
            </button>
          </div>
        </div>
      </div>
    )}

    {/* Mount path sub-modal (gear by the Name field) — optional /<prefix>/<name>/<suffix> segments.
        Edits the draft live (the mount badge preview updates); Cancel restores the pre-open snapshot,
        Save keeps. Enter saves / Esc cancels via the editor-wide key handler. */}
    {mountOpen && (
      <div className="editor-backdrop" role="presentation" onClick={() => closeMount(false)}>
        <div
          className="editor-panel"
          style={{ maxWidth: 460 }}
          role="dialog"
          aria-modal="true"
          aria-label="Mount path"
          onClick={(e) => e.stopPropagation()}
        >
          <div className="editor-panel__head">
            <h2 className="editor-panel__title">Mount path</h2>
            <button type="button" className="editor-panel__close" aria-label="Cancel" onClick={() => closeMount(false)}>
              ×
            </button>
          </div>
          <div className="editor-panel__body">
            {/* Prefix defaults to "devices" (→ /devices/<name>); clear it for no leading segment (/<name>).
                Suffix is optional and dropped when blank. Both are trimmed of surrounding slashes server-side. */}
            <div className="field field--stack">
              <label className="field__label" htmlFor="dev-mount-prefix">Mount prefix (optional)</label>
              <input
                id="dev-mount-prefix"
                type="text"
                className="field__input"
                value={draft.mountPrefix ?? ''}
                placeholder="(none)"
                onChange={(e) => patch({ mountPrefix: e.target.value })}
              />
            </div>
            <div className="field field--stack">
              <label className="field__label" htmlFor="dev-mount-suffix">Mount suffix (optional)</label>
              <input
                id="dev-mount-suffix"
                type="text"
                className="field__input"
                value={draft.mountSuffix ?? ''}
                placeholder="(none)"
                onChange={(e) => patch({ mountSuffix: e.target.value })}
              />
            </div>
            <p className="field__hint">Path preview: <code>{mountPath}</code></p>
          </div>
          <div className="editor-panel__foot">
            <button type="button" className="btn" onClick={() => closeMount(false)}>
              Cancel
            </button>
            <button type="button" className="btn btn--primary" onClick={() => closeMount(true)}>
              Save
            </button>
          </div>
        </div>
      </div>
    )}

    {/* Select an EXISTING pool source to add to the device. */}
    {videoAdd.mode === 'select' && (
      <div className="editor-backdrop" role="presentation" onClick={() => setVideoAdd({ mode: 'closed' })}>
        <div
          className="editor-panel"
          role="dialog"
          aria-modal="true"
          aria-label="Select video source"
          onClick={(e) => e.stopPropagation()}
        >
          <div className="editor-panel__head">
            <h3 className="editor-panel__title">Select video source</h3>
            <button type="button" className="editor-panel__close" aria-label="Cancel" onClick={() => setVideoAdd({ mode: 'closed' })}>
              ×
            </button>
          </div>
          <div className="editor-panel__body">
            {selectableVideo.length === 0 ? (
              <p className="field__hint">
                All pool sources are already in this device — create a new one.
              </p>
            ) : (
              <ul className="picker-list">
                {selectableVideo.map((s) => {
                  const profile = sourceProfile(s);
                  return (
                  <li key={s.id} className="picker-item">
                    <button
                      type="button"
                      className="picker-item__btn"
                      onClick={() => { addExistingVideo(s.id); setVideoAdd({ mode: 'closed' }); }}
                    >
                      <span className="picker-item__label">
                        {s.name}
                        {profile !== null && <span className="picker-item__hint"> {profile}</span>}
                      </span>
                      <span className="pool-chip">{videoSourceKindLabel(s.kind)}</span>
                    </button>
                  </li>
                  );
                })}
              </ul>
            )}
          </div>
          {/* Footer: create-new on the left (Sources-tab flow), cancel on the right. */}
          <div className="editor-panel__foot" style={{ justifyContent: 'space-between' }}>
            <button type="button" className="btn btn--primary" onClick={() => setVideoAdd({ mode: 'pick' })}>
              + Create video source
            </button>
            <button type="button" className="btn" onClick={() => setVideoAdd({ mode: 'closed' })}>
              Cancel
            </button>
          </div>
        </div>
      </div>
    )}

    {/* Create a NEW pool source (Sources-tab flow): pick hardware → review in SourceEditor.
        Cancel at either step returns to the Select modal the operator came from. */}
    {videoAdd.mode === 'pick' && (
      <AddSourcePicker
        pool="video"
        videoSources={mergedVideoSources}
        audioSources={config.audioSources}
        catalog={catalog}
        monitors={monitors}
        onPick={onNewVideoPick}
        onCancel={() => setVideoAdd({ mode: 'select' })}
      />
    )}
    {videoAdd.mode === 'edit' && (
      <VideoSourceEditor
        source={videoAdd.draft}
        catalog={catalog}
        monitors={monitors}
        onCommit={onNewVideoCommit}
        onCancel={() => setVideoAdd({ mode: 'select' })}
      />
    )}

    {/* Audio: select an EXISTING pool source (mirror of the video Select modal). */}
    {audioAdd.mode === 'select' && (
      <div className="editor-backdrop" role="presentation" onClick={() => setAudioAdd({ mode: 'closed' })}>
        <div
          className="editor-panel"
          role="dialog"
          aria-modal="true"
          aria-label="Select audio source"
          onClick={(e) => e.stopPropagation()}
        >
          <div className="editor-panel__head">
            <h3 className="editor-panel__title">Select audio source</h3>
            <button type="button" className="editor-panel__close" aria-label="Cancel" onClick={() => setAudioAdd({ mode: 'closed' })}>
              ×
            </button>
          </div>
          <div className="editor-panel__body">
            {selectableAudio.length === 0 ? (
              <p className="field__hint">
                All pool sources are already in this device — create a new one.
              </p>
            ) : (
              <ul className="picker-list">
                {selectableAudio.map((s) => (
                  <li key={s.id} className="picker-item">
                    <button
                      type="button"
                      className="picker-item__btn"
                      onClick={() => { addExistingAudio(s.id); setAudioAdd({ mode: 'closed' }); }}
                    >
                      <span className="picker-item__label">{s.name}</span>
                      <span className="pool-chip pool-chip--audio">
                        {audioSourceKindLabel(s.kind)}
                        {s.kind === 'mic' && s.audioFormat?.channelCount ? ` · ${s.audioFormat.channelCount}ch` : ''}
                      </span>
                    </button>
                  </li>
                ))}
              </ul>
            )}
          </div>
          <div className="editor-panel__foot" style={{ justifyContent: 'space-between' }}>
            <button type="button" className="btn btn--primary" onClick={() => setAudioAdd({ mode: 'pick' })}>
              + Create audio source
            </button>
            <button type="button" className="btn" onClick={() => setAudioAdd({ mode: 'closed' })}>
              Cancel
            </button>
          </div>
        </div>
      </div>
    )}

    {audioAdd.mode === 'pick' && (
      <AddSourcePicker
        pool="audio"
        videoSources={config.videoSources}
        audioSources={mergedAudioSources}
        catalog={catalog}
        monitors={monitors}
        onPick={onNewAudioPick}
        onCancel={() => setAudioAdd({ mode: 'select' })}
      />
    )}
    {audioAdd.mode === 'edit' && (
      <AudioSourceEditor
        source={audioAdd.draft}
        catalog={catalog}
        onCommit={onNewAudioCommit}
        onCancel={() => setAudioAdd({ mode: 'select' })}
      />
    )}
    </>
  );
}
