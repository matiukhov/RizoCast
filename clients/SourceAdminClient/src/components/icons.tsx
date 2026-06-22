/**
 * Inline SVG icons shared across Capture, Encoding, and Network pages.
 * Kept as managed SVGs (no icon library) so the bundle stays minimal and
 * the glyphs can inherit `currentColor` from their host element.
 */

/** 14×14 pencil glyph — "Edit" row-action icon button (button carries the aria-label). */
export function EditIcon(): React.JSX.Element {
  return (
    <svg width="14" height="14" viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d="M9.5 2.2a1.27 1.27 0 0 1 1.8 1.8L4.4 10.9 1.75 11.6l0.7-2.65Z" />
      <path d="M8.6 3.1l1.8 1.8" />
    </svg>
  );
}

/** 14×14 trash glyph — "Delete" row-action icon button (button carries the aria-label). */
export function TrashIcon(): React.JSX.Element {
  return (
    <svg width="14" height="14" viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d="M2 3.6h10" />
      <path d="M5.2 3.6V2.5a.9.9 0 0 1 .9-.9h1.8a.9.9 0 0 1 .9.9v1.1" />
      <path d="M11 3.6l-.6 8a1 1 0 0 1-1 .9H4.6a1 1 0 0 1-1-.9l-.6-8" />
      <path d="M6 6v4M8 6v4" />
    </svg>
  );
}

/** 14×14 plus glyph — "Add" icon button (e.g. add a source from a section header). */
export function AddIcon(): React.JSX.Element {
  return (
    <svg width="14" height="14" viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" aria-hidden="true">
      <path d="M7 2.5V11.5" />
      <path d="M2.5 7H11.5" />
    </svg>
  );
}

/** 14×14 eye glyph (Lucide-style) — "Preview" row-action icon button (button carries the aria-label). */
export function EyeIcon(): React.JSX.Element {
  return (
    <svg width="14" height="14" viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d="M1 7s2.2-4 6-4 6 4 6 4-2.2 4-6 4-6-4-6-4Z" />
      <circle cx="7" cy="7" r="1.8" />
    </svg>
  );
}

/** 14×14 gear/cog glyph (Lucide-style) — the canvas-settings edit button on the Video output template. */
export function GearIcon(): React.JSX.Element {
  return (
    <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <circle cx="12" cy="12" r="3" />
      <path d="M19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 1 1-2.83 2.83l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 0 1-4 0v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 1 1-2.83-2.83l.06-.06a1.65 1.65 0 0 0 .33-1.82 1.65 1.65 0 0 0-1.51-1H3a2 2 0 0 1 0-4h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 1 1 2.83-2.83l.06.06a1.65 1.65 0 0 0 1.82.33H9a1.65 1.65 0 0 0 1-1.51V3a2 2 0 0 1 4 0v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 1 1 2.83 2.83l-.06.06a1.65 1.65 0 0 0-.33 1.82V9a1.65 1.65 0 0 0 1.51 1H21a2 2 0 0 1 0 4h-.09a1.65 1.65 0 0 0-1.51 1z" />
    </svg>
  );
}

/** 14×14 warning triangle used in alignment-warning badges. */
export function WarningIcon(): React.JSX.Element {
  return (
    <svg width="14" height="14" viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d="M7 1.5L13 12.5H1L7 1.5Z" />
      <path d="M7 5.5V8.5" />
      <circle cx="7" cy="10.5" r="0.4" fill="currentColor" stroke="none" />
    </svg>
  );
}

/**
 * 14×14 info circle rendered next to a toggle.
 * onClick preventDefault stops a click on the icon (inside a <label>) from
 * toggling the associated checkbox — only hover/focus surfaces the tooltip.
 */
export function InfoIcon({ title }: { title: string }): React.JSX.Element {
  return (
    <span
      className="info-icon"
      title={title}
      role="img"
      aria-label={title}
      onClick={(e) => e.preventDefault()}
    >
      <svg width="14" height="14" viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
        <circle cx="7" cy="7" r="5.75" />
        <path d="M7 6.3V10" />
        <circle cx="7" cy="4.2" r="0.55" fill="currentColor" stroke="none" />
      </svg>
    </span>
  );
}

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

/**
 * 14×14 clipboard icon; switches to a checkmark while `checked` is true
 * to confirm a successful copy-to-clipboard action.
 */
export function ClipboardIcon({ checked }: { checked: boolean }): React.JSX.Element {
  if (checked) {
    return (
      <svg width="14" height="14" viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
        <path d="M2.5 7.5l2.5 2.5 6.5-6.5" />
      </svg>
    );
  }
  return (
    <svg width="14" height="14" viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.3" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <rect x="3.5" y="2.5" width="7" height="9" rx="1" />
      <path d="M5.5 2.5V1.8a.8.8 0 0 1 .8-.8h1.4a.8.8 0 0 1 .8.8v.7" />
    </svg>
  );
}
