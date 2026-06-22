/**
 * Inline SVG icons for the WebClient. Kept as managed SVGs (no icon library) so
 * the bundle stays minimal and the glyphs inherit `currentColor` from their host
 * element. Mirrors clients/SourceAdminClient/src/components/icons.tsx — the two
 * surfaces share the same theme-toggle glyphs.
 */

/** 14×14 sun glyph (Lucide-style) — shown in dark mode to offer "switch to light". */
export function SunIcon(): React.JSX.Element {
  return (
    <svg width="14" height="14" viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.3" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <circle cx="7" cy="7" r="2.6" />
      <path d="M7 1.2V2.5" />
      <path d="M7 11.5V12.8" />
      <path d="M1.2 7H2.5" />
      <path d="M11.5 7H12.8" />
      <path d="M2.9 2.9l0.9 0.9" />
      <path d="M10.2 10.2l0.9 0.9" />
      <path d="M11.1 2.9l-0.9 0.9" />
      <path d="M3.8 10.2l-0.9 0.9" />
    </svg>
  );
}

/** 14×14 crescent moon glyph (Lucide-style) — shown in light mode to offer "switch to dark". */
export function MoonIcon(): React.JSX.Element {
  return (
    <svg width="14" height="14" viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.3" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d="M7 1.75a3.5 3.5 0 0 0 5.25 5.25 5.25 5.25 0 1 1-5.25-5.25Z" />
    </svg>
  );
}
