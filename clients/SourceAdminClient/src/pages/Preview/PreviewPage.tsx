/**
 * W10.10 J2: PreviewPage is deleted — preview + levels moved to the Devices page (device-scoped
 * expandable card panel). The /preview route is also removed from App.tsx; stale bookmarks hit the
 * catch-all `<Route path="*">` which redirects to /sources.
 *
 * This file is kept as a redirect stub only so the import in App.tsx keeps compiling until App.tsx
 * is also updated in the same wave. Once App.tsx no longer imports PreviewPage, this file can be
 * deleted entirely.
 */

import { Navigate } from 'react-router';

/** Redirects /preview → /devices (W10.10 J2 — preview moved to per-device Devices page). */
export function PreviewPage(): React.JSX.Element {
  return <Navigate to="/devices" replace />;
}
