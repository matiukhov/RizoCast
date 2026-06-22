/**
 * Single source of truth for the top-nav tabs AND the browser-tab title section
 * label (consumed by Header's nav render + App's useDocumentTitle call). Adding
 * or renaming a tab here updates both surfaces, so the nav link and the document
 * title can never drift apart. Mirrors clients/WebClient/src/nav.ts.
 */
export interface NavItem {
  /** Route path — matches a <Route path> in App.tsx. */
  to: string;
  /** Human label shown in the nav and mixed into the document title. */
  label: string;
}

/** Prefix for the browser-tab title: "RizoCast Source - <section>". */
export const APP_NAME = 'RizoCast Source';

export const NAV_ITEMS: NavItem[] = [
  // Phase 10 (ADR-0042/0044): the single-capture "Capture" tab is replaced by the source POOL
  // (Sources) + composed virtual DEVICES (Devices). Old /capture bookmarks redirect to /sources.
  { to: '/devices', label: 'Devices' },
  { to: '/sources', label: 'Sources' },
  // /encoding tab folded into Hardware → Codec map (per-codec driver "Use" buttons). Stale
  // /encoding bookmarks redirect to /hardware via App.tsx.
  { to: '/network', label: 'Network' },
  // /preview tab removed in W10.10 J2 — preview + levels moved to per-device expandable card on
  // the Devices page (ADR-0057 (d)). Stale /preview bookmarks redirect to /sources via App.tsx catch-all.
  { to: '/hardware', label: 'Hardware' },
];

/**
 * Resolve the document title for a pathname. The bare "/" (only briefly visible
 * before the redirect to /sources) and any unknown path fall back to the app name.
 */
export function titleForPath(pathname: string): string {
  const match = NAV_ITEMS.find(
    (it) => pathname === it.to || pathname.startsWith(`${it.to}/`),
  );
  return match ? `${APP_NAME} - ${match.label}` : APP_NAME;
}
