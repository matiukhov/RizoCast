// LL-DASH rework Wave 1 — toggleable diagnostic overlay over the live player.
// Renders a compact per-collector readout (primary + each audio sub-player) plus an
// Export button. It exists so a human can eyeball buffer/gap/stall behaviour during
// the multi-audio (N>1) verify without opening DevTools; the autonomous harness uses
// the window.__rizocastDashDiag hook in PlaybackPage instead and never needs this UI.
//
// Visibility gate is the `?diag=1` query param (NOT an in-page toggle button):
//   • it survives the player re-mount churn (Play→Stop→Play, reconnect) that would
//     reset a useState toggle, so a diag session stays on across runtime restarts;
//   • it keeps the default playback view free of diagnostic chrome (operator UX);
//   • it is trivially scriptable (open ?diag=1) yet costs nothing when absent.
import { useEffect, useRef, useState, type RefObject } from 'react';
import { DashTelemetryCollector } from './dashTelemetry';

// Snapshot cadence — the overlay reads collectors every 500 ms (NOT per sample). The
// 250 ms underlying samples remain the source of truth for the exported bundle; this
// interval only drives the on-screen readout, adding no per-tick React churn beyond
// its own 2 Hz state set.
const OVERLAY_REFRESH_MS = 500;

interface TelemetryOverlayProps {
  // Refs (not values) so the overlay reads the LIVE collectors without PlaybackPage
  // re-rendering on every Play. primaryCollectorRef may be null between Stop and Play.
  primaryCollectorRef: RefObject<DashTelemetryCollector | null>;
  // Stable getter handed up by AudioMixer; null until a multi-track mixer mounts.
  subCollectorsGetterRef: RefObject<(() => Map<number, DashTelemetryCollector>) | null>;
}

// One row of derived readout values for a single collector label.
interface CollectorReadout {
  label: string;
  readyState: number;
  bufferLevelVideo: number;
  bufferLevelAudio: number;
  liveLatency: number;
  gapCount: number; // active holes ahead of the playhead in the latest sample
  waiting: number; // running count of PLAYBACK_WAITING events
  stalled: number; // running count of PLAYBACK_STALLED events
}

// The exportJson() payload shape (mirrors dashTelemetry.ts exportJson()). Parsed
// read-only here — we never construct it, so a loose structural type is enough.
interface ExportedBundle {
  label: string;
  samples: Array<{
    readyState: number;
    bufferLevelVideo: number;
    bufferLevelAudio: number;
    liveLatency: number;
    gaps: Array<{ start: number; end: number }>;
  }>;
  events: Array<{ kind: string }>;
}

// Derive a compact readout from a collector's exported bundle: latest sample +
// running event counts. exportJson() already orders samples chronologically, so the
// last element is the most recent observation.
function readoutFor(collector: DashTelemetryCollector): CollectorReadout {
  const bundle = JSON.parse(collector.exportJson()) as ExportedBundle;
  const last = bundle.samples[bundle.samples.length - 1];
  return {
    label: bundle.label,
    readyState: last?.readyState ?? -1,
    bufferLevelVideo: last?.bufferLevelVideo ?? -1,
    bufferLevelAudio: last?.bufferLevelAudio ?? -1,
    liveLatency: last?.liveLatency ?? -1,
    gapCount: last?.gaps.length ?? 0,
    waiting: bundle.events.filter((e) => e.kind === 'waiting').length,
    stalled: bundle.events.filter((e) => e.kind === 'stalled').length,
  };
}

export function TelemetryOverlay({
  primaryCollectorRef,
  subCollectorsGetterRef,
}: TelemetryOverlayProps): React.JSX.Element | null {
  // Gate on ?diag=1 — read once on mount (the param doesn't change without a reload).
  const enabled = useRef(new URLSearchParams(window.location.search).get('diag') === '1');
  // Latest readouts for display. The ONLY state this component holds; set at 2 Hz by
  // the snapshot interval below, never by a per-sample subscription.
  const [readouts, setReadouts] = useState<CollectorReadout[]>([]);

  useEffect(() => {
    if (!enabled.current) return undefined;
    // Overlay reads collectors via a 500 ms interval snapshot (NOT a per-sample
    // subscription) so it adds no per-tick React churn. The 250 ms underlying samples
    // remain the source of truth for the exported bundle.
    const id = window.setInterval(() => {
      const rows: CollectorReadout[] = [];
      const primary = primaryCollectorRef.current;
      if (primary) rows.push(readoutFor(primary));
      const subs = subCollectorsGetterRef.current?.();
      if (subs) {
        // Track-index order so the rows read primary, audio-1, audio-2, …
        [...subs.entries()]
          .sort(([a], [b]) => a - b)
          .forEach(([, c]) => rows.push(readoutFor(c)));
      }
      setReadouts(rows);
    }, OVERLAY_REFRESH_MS);
    return () => window.clearInterval(id);
  }, [primaryCollectorRef, subCollectorsGetterRef]);

  if (!enabled.current) return null;

  // Gather every collector's full exportJson() into one bundle and trigger a download.
  // Same shape the headless hook returns, so manual + automated captures are comparable.
  const handleExport = (): void => {
    const subs = subCollectorsGetterRef.current?.() ?? new Map<number, DashTelemetryCollector>();
    const payload = {
      primary: primaryCollectorRef.current?.exportJson() ?? null,
      audio: [...subs.entries()].map(([t, c]) => [t, c.exportJson()] as const),
    };
    const blob = new Blob([JSON.stringify(payload)], { type: 'application/json' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = `dash-telemetry-${Date.now()}.json`;
    a.click();
    // Release the object URL once the click-driven download has been kicked off.
    URL.revokeObjectURL(url);
  };

  return (
    <div className="telemetry-overlay">
      <div className="telemetry-overlay__head">
        <strong>DASH telemetry</strong>
        <button type="button" onClick={handleExport}>Export</button>
      </div>
      <table className="telemetry-overlay__table">
        <thead>
          <tr>
            <th>label</th>
            <th>rs</th>
            <th>bufV</th>
            <th>bufA</th>
            <th>lat</th>
            <th>gaps</th>
            <th>wait</th>
            <th>stall</th>
          </tr>
        </thead>
        <tbody>
          {readouts.map((r) => (
            <tr key={r.label}>
              <td>{r.label}</td>
              <td>{r.readyState}</td>
              <td>{r.bufferLevelVideo.toFixed(2)}</td>
              <td>{r.bufferLevelAudio.toFixed(2)}</td>
              <td>{r.liveLatency.toFixed(2)}</td>
              <td>{r.gapCount}</td>
              <td>{r.waiting}</td>
              <td>{r.stalled}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
