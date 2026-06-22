import { Navigate, Route, Routes, useLocation } from 'react-router';
import { ThemeProvider } from '../../shared/ThemeProvider';
import { useDocumentTitle } from '../../shared/useDocumentTitle';
import { titleForPath } from './nav';
import { Header } from './components/Header';
import { Toaster } from './components/Toaster';
import { useReceiverRuntimeStatus } from './hooks/useReceiverRuntimeStatus';
import { PlaybackPage } from './pages/Playback/PlaybackPage';
import { SourceStatusPage } from './pages/Source/SourceStatusPage';
import { RecordingsPage } from './pages/Recordings/RecordingsPage';
import { SettingsPage } from './pages/Settings/SettingsPage';

/**
 * Root layout for the Receiver WebClient. Four tabs landed in W2.5:
 *   /            — live playback (LL-DASH via dash.js + Web Audio multi-track)
 *   /source      — read-only mirror of Source's config / hardware / runtime via the
 *                  Receiver's /api/source/* proxy (browser-facing surface invariant —
 *                  WebClient never hits Source directly)
 *   /recordings  — file list under wwwroot/recordings/
 *   /settings    — Receiver config editor (PUT /api/config)
 *
 * Unknown routes redirect to playback so old bookmarks don't 404.
 */
export function App(): React.JSX.Element {
  // Reflect the active tab in the browser title bar — "RizoCast Receiver - <tab>".
  // useLocation works here because App renders inside BrowserRouter (main.tsx).
  const { pathname } = useLocation();
  useDocumentTitle(titleForPath(pathname));

  return (
    <ThemeProvider>
      <div className="app">
        <Header />
        <DisconnectedBanner />
        <main className="app-main">
          <Routes>
            <Route path="/" element={<PlaybackPage />} />
            <Route path="/source" element={<SourceStatusPage />} />
            <Route path="/recordings" element={<RecordingsPage />} />
            <Route path="/settings" element={<SettingsPage />} />
            <Route path="*" element={<Navigate to="/" replace />} />
          </Routes>
        </main>
        <Toaster />
      </div>
    </ThemeProvider>
  );
}

/**
 * App-wide banner shown whenever the shared runtime-status WebSocket is down
 * (host stopped, crashed, or network dropped). Renders only on <c>'closed'</c> —
 * NOT on the initial <c>'connecting'</c> — so a normal page load doesn't flash a
 * scary bar before the first handshake completes (the Header carries the
 * transient "connecting…" hint on its own).
 *
 * <para>
 * This is the surface that makes a host shutdown visible everywhere at once:
 * before it existed only the Header badge reacted, while the active page (e.g.
 * Playback) kept rendering the last "running" snapshot. PlaybackPage additionally
 * tears down the dash.js player on the same signal — see its disconnect effect.
 * </para>
 */
function DisconnectedBanner(): React.JSX.Element | null {
  const { connection } = useReceiverRuntimeStatus();
  if (connection !== 'closed') return null;
  return (
    <div className="banner banner--error banner--with-spinner app-disconnected" role="alert">
      <span className="spinner spinner--sm" aria-hidden="true" />
      <span>Disconnected from the Receiver — reconnecting…</span>
    </div>
  );
}
