/**
 * Single source of truth for the top-nav tabs AND the browser-tab title section
 * label (consumed by Header's nav render + App's useDocumentTitle call). Adding
 * or renaming a tab here updates both surfaces, so the nav link and the document
 * title can never drift apart.
 */
export interface NavItem {
  /** Route path — matches a <Route path> in App.tsx. */
  to: string;
  /** Human label shown in the nav and mixed into the document title. */
  label: string;
  /** react-router NavLink `end` (exact match) — only the index route needs it. */
  end?: boolean;
}

/** Prefix for the browser-tab title: "RizoCast Receiver - <section>". */
export const APP_NAME = 'RizoCast Receiver';

export const NAV_ITEMS: NavItem[] = [
  { to: '/', label: 'Playback', end: true },
  { to: '/source', label: 'Source' },
  { to: '/recordings', label: 'Recordings' },
  { to: '/settings', label: 'Settings' },
];

/**
 * Resolve the document title for a pathname. Unmatched paths (only briefly
 * visible during the catch-all redirect to "/") fall back to the bare app name.
 */
export function titleForPath(pathname: string): string {
  const match = NAV_ITEMS.find((it) =>
    it.end ? pathname === it.to : pathname === it.to || pathname.startsWith(`${it.to}/`),
  );
  return match ? `${APP_NAME} - ${match.label}` : APP_NAME;
}
