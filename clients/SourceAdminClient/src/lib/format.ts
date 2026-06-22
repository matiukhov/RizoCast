import type {
  AudioFormat,
  EncoderEntry,
  VideoFormat,
} from '../api/contracts';

/**
 * Render a video format as the operator-facing label spec'd in
 * docs/ux/source-admin.md §Settings tab / §Video capture.
 * Example: `1920×1080 @ 30000/1001 · NV12 · 8-bit`.
 */
export function formatVideoProfile(f: VideoFormat): string {
  return `${f.width}×${f.height} @ ${f.frameRate} · ${f.pixelFormat} · ${f.bitDepth}-bit`;
}

/** Example: `48000 Hz · 2 ch · S16LE`. */
export function formatAudioProfile(f: AudioFormat): string {
  return `${f.sampleRate} Hz · ${f.channelCount} ch · ${f.sampleFormat}`;
}

/** Stable key for a video format inside a `<select>` option list. */
export function videoFormatKey(f: VideoFormat): string {
  return `${f.width}x${f.height}@${f.frameRate}/${f.pixelFormat}/${f.bitDepth}`;
}

/** Stable key for an audio format inside a `<select>` option list. */
export function audioFormatKey(f: AudioFormat): string {
  return `${f.sampleRate}/${f.channelCount}/${f.sampleFormat}`;
}

// formatAudioLayoutLabel was deleted with the audio.layout contract field (ADR-0057 (i)) —
// device audio is straight channel concatenation, no layout selection anywhere on the Source.

/** Encoder-entry label for dropdowns: `nvav1enc · hardware (nvidia)`. */
export function formatEncoderLabel(e: EncoderEntry): string {
  if (e.kind === 'hardware') {
    return e.vendor ? `${e.element} · hardware (${e.vendor})` : `${e.element} · hardware`;
  }
  return `${e.element} · software`;
}
