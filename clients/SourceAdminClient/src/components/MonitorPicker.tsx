/**
 * Visual desktop-monitor picker (ADR-0040, Phase 9). Renders the connected monitors as a
 * scaled spatial arrangement — mirroring the Windows "Rearrange displays" layout — so the
 * operator picks WHICH monitor to capture by its real position / name / resolution instead of
 * guessing a numeric index. Each card stores its zero-based `index` (= d3d11screencapturesrc
 * monitor-index) into `capture.video.desktop.monitorIndex` on click.
 *
 * Geometry comes from the live `/api/capture/monitors` enumeration (DesktopMonitor.x/y/width/height
 * are native virtual-desktop pixels). The component scales the bounding box of all monitors to fit a
 * fixed stage, preserving aspect ratio and relative placement.
 */
import { useMemo } from 'react';
import type { DesktopMonitor } from '../api/contracts';

interface MonitorPickerProps {
  monitors: DesktopMonitor[];
  /** Currently-selected monitor-index (-1 = primary). */
  value: number;
  onSelect: (index: number) => void;
}

// Stage the layout fits into (px). Width is the visual budget; height bounds tall portrait setups.
const STAGE_WIDTH = 560;
const STAGE_HEIGHT = 200;
const STAGE_PADDING = 8;

export function MonitorPicker({ monitors, value, onSelect }: MonitorPickerProps): React.JSX.Element {
  // Bounding box of all monitors in virtual-desktop coordinates → scale factor that fits the stage.
  const layout = useMemo(() => {
    if (monitors.length === 0) {
      return null;
    }
    const minX = Math.min(...monitors.map((m) => m.x));
    const minY = Math.min(...monitors.map((m) => m.y));
    const maxX = Math.max(...monitors.map((m) => m.x + m.width));
    const maxY = Math.max(...monitors.map((m) => m.y + m.height));
    const spanX = Math.max(1, maxX - minX);
    const spanY = Math.max(1, maxY - minY);
    const availW = STAGE_WIDTH - STAGE_PADDING * 2;
    const availH = STAGE_HEIGHT - STAGE_PADDING * 2;
    // Uniform scale (preserve aspect ratio + relative gaps). Capped at 0.5 so a single-monitor or
    // small virtual-desktop span doesn't inflate cards to fill the whole stage.
    const scale = Math.min(availW / spanX, availH / spanY, 0.5);
    // Centre the scaled arrangement inside the stage.
    const offsetX = STAGE_PADDING + (availW - spanX * scale) / 2;
    const offsetY = STAGE_PADDING + (availH - spanY * scale) / 2;
    return { minX, minY, scale, offsetX, offsetY };
  }, [monitors]);

  if (layout === null) {
    return <p className="field__hint">No monitors detected. Check that the display capture provider is available.</p>;
  }

  return (
    <div
      role="radiogroup"
      aria-label="Capture monitor"
      style={{
        position: 'relative',
        width: STAGE_WIDTH,
        maxWidth: '100%',
        height: STAGE_HEIGHT,
        background: '#f3f3f3',
        border: '1px solid #d0d0d0',
        borderRadius: 8,
        overflow: 'hidden',
      }}
    >
      {monitors.map((m) => {
        // value -1 means "primary" — highlight the primary card so the selection is never invisible.
        const selected = value === m.index || (value === -1 && m.primary);
        const left = layout.offsetX + (m.x - layout.minX) * layout.scale;
        const top = layout.offsetY + (m.y - layout.minY) * layout.scale;
        const w = m.width * layout.scale;
        const h = m.height * layout.scale;
        return (
          <button
            type="button"
            key={m.index}
            role="radio"
            aria-checked={selected}
            title={`${m.displayName} · ${m.width}×${m.height}${m.primary ? ' · primary' : ''}${m.adapterDescription ? ` · ${m.adapterDescription}` : ''}`}
            onClick={() => onSelect(m.index)}
            style={{
              position: 'absolute',
              left,
              top,
              width: Math.max(40, w),
              height: Math.max(30, h),
              display: 'flex',
              flexDirection: 'column',
              alignItems: 'center',
              justifyContent: 'center',
              gap: 2,
              padding: 4,
              cursor: 'pointer',
              borderRadius: 6,
              border: selected ? '2px solid #0a6cd4' : '1px solid #b8b8b8',
              background: selected ? '#0a6cd4' : '#dcdcdc',
              color: selected ? '#ffffff' : '#222222',
              boxShadow: selected ? '0 0 0 2px rgba(10,108,212,0.25)' : 'none',
              overflow: 'hidden',
            }}
          >
            {/* Big 1-based label (matches the Windows display-arrangement numbering operators expect). */}
            <span style={{ fontSize: Math.max(14, Math.min(28, h * 0.4)), fontWeight: 600, lineHeight: 1 }}>
              {m.index + 1}
            </span>
            <span style={{ fontSize: 10, opacity: 0.9, whiteSpace: 'nowrap', maxWidth: '100%', overflow: 'hidden', textOverflow: 'ellipsis' }}>
              {m.width}×{m.height}
            </span>
            {m.primary && (
              <span style={{ fontSize: 9, opacity: 0.85 }}>primary</span>
            )}
          </button>
        );
      })}
    </div>
  );
}
