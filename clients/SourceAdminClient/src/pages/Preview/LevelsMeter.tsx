import { useEffect, useRef } from 'react';
import type { DeviceLevelsResponse } from '../../api/contracts';

/**
 * Pure presenter for per-channel audio levels. Since W10.9 I3 (ADR-0057 (d)) the
 * input is a polled <c>DeviceLevelsResponse</c> (GET /api/devices/{name}/levels,
 * ~5 Hz) — the feed-WS levels stream is gone. REWORK(W10.10 J2): this presenter
 * moves to the Devices page (device-scoped polling owner); peak-hold/normalisation
 * logic carries over unchanged.
 *
 * Why a prop and not its own fetch loop:
 *  - The polling owner (one per expanded device card) controls cadence and abort;
 *    this component has no side effects beyond a render-time peak-hold update via
 *    useEffect, bounded by the poll cadence, with no network or DOM allocation work.
 *
 * Peak hold: keeps the highest recently-observed peak for ~1 s with a slow decay so
 * transient claps stay visible long enough for the operator's eye. The held value is in
 * dBFS (negative), so the decay must move it DOWN toward the silence floor — applying the
 * 0.96 multiplier to the peak's offset ABOVE {@link SILENCE_FLOOR_DB} makes it fall
 * asymptotically to -60 dBFS during silence. (Multiplying the raw negative dBFS value would
 * move it UP toward 0 dBFS — louder — i.e. decay in the wrong direction.) The server's level
 * element TTL of 300 ms already holds the source-side peak; the client decay extends visual
 * lifetime to ~1 s.
 *
 * Normalisation: <c>(dB + 60) / 60</c> mapped to [0..1], clamped — gives a 60 dB
 * dynamic range with -60 dBFS at "silence end" and 0 dBFS at "max".
 */

/** Silence floor in dBFS — the bottom of the meter's dynamic range and the peak-decay target. */
const SILENCE_FLOOR_DB = -60;

/** Per-snapshot decay factor applied to the held peak's offset above {@link SILENCE_FLOOR_DB}. */
const PEAK_DECAY = 0.96;
export function LevelsMeter({ levels }: { levels: DeviceLevelsResponse | null }): React.JSX.Element {
  // Track peak-hold values per channel across renders. Reset implicitly when the
  // channel count changes (next snapshot's map produces a fresh-length array).
  const heldPeaks = useRef<number[]>([]);

  useEffect(() => {
    if (levels === null) {
      heldPeaks.current = [];
      return;
    }
    const next = levels.channels.map((ch, i) => {
      // Decay the held peak toward the silence floor (down in dBFS), not toward 0 dBFS: apply the
      // multiplier to the offset above the floor so silence pulls the held value to -60, never up.
      const prev = heldPeaks.current[i] ?? SILENCE_FLOOR_DB;
      const decayed = SILENCE_FLOOR_DB + (prev - SILENCE_FLOOR_DB) * PEAK_DECAY;
      return Math.max(ch.peak, decayed);
    });
    heldPeaks.current = next;
  }, [levels]);

  // No levels yet (WebSocket just connected, or audio disabled / no producer running):
  // server sends an empty payload with sourceChannelCount=0 in that case; we render
  // the same idle state regardless.
  if (levels === null || levels.channels.length === 0) {
    return (
      <div className="levels-meter levels-meter--idle">
        <span>Waiting for audio…</span>
      </div>
    );
  }

  return (
    <div className="levels-meter" aria-label="Per-channel audio levels">
      {levels.channels.map((ch, i) => {
        const rmsNorm = clamp01((ch.rms + 60) / 60);
        const peakNorm = clamp01(((heldPeaks.current[i] ?? ch.peak) + 60) / 60);
        return (
          <div
            key={`${ch.label}-${i}`}
            className="levels-meter__row"
            style={
              {
                ['--rms' as string]: rmsNorm.toString(),
                ['--peak' as string]: peakNorm.toString(),
              } as React.CSSProperties
            }
          >
            <span className="levels-meter__label">{ch.label}</span>
            <div className="levels-meter__track">
              <div className="levels-meter__fill" />
              <div className="levels-meter__peak" />
            </div>
            <span className="levels-meter__readout">
              {ch.rms.toFixed(1)} / {ch.peak.toFixed(1)} dB
            </span>
          </div>
        );
      })}
    </div>
  );
}

function clamp01(n: number): number {
  if (!Number.isFinite(n)) return 0;
  if (n < 0) return 0;
  if (n > 1) return 1;
  return n;
}
