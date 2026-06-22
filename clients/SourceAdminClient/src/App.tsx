import { Navigate, Route, Routes, useLocation } from 'react-router';
import { ThemeProvider } from '../../shared/ThemeProvider';
import { useDocumentTitle } from '../../shared/useDocumentTitle';
import { titleForPath } from './nav';
import { Header } from './components/Header';
import { CaptureStatusBar } from './components/CaptureStatusBar';
import { Toaster } from './components/Toaster';
import { StateProvider } from './state/StateProvider';
import { SourcesPage } from './pages/Sources/SourcesPage';
import { DevicesPage } from './pages/Devices/DevicesPage';
import { NetworkPage } from './pages/Network/NetworkPage';
import { HardwarePage } from './pages/Hardware/HardwarePage';

/**
 * Root layout. Four focused tabs: Sources, Devices, Network, Hardware
 * (docs/ux/source-admin.md §Tab structure). The Phase 10 pool/device model (ADR-0042/0044)
 * replaced the single "Capture" tab with Sources + Devices; the Encoding tab folded into
 * Hardware → Codec map (per-codec driver selection). The /preview tab was removed in W10.10 J2 —
 * preview + levels are now device-scoped (expandable card on the Devices page, ADR-0057 (d)).
 * Unknown routes — and the legacy /capture + /preview + /encoding bookmarks — redirect so they
 * don't 404.
 *
 * <para>
 * <see cref="StateProvider"/> owns the single host-wide WebSocket at <c>/api/state/ws</c>
 * (ADR-0065) and holds every read slice; <see cref="CaptureStatusBar"/> renders the
 * pipeline + consumers strip above route content so it persists across tab navigation (the bar
 * is host-level state, not page-level — operator wants "is something running" visible regardless
 * of which tab is open).
 * </para>
 */
export function App(): React.JSX.Element {
  // Reflect the active tab in the browser title bar — "RizoCast Source - <tab>".
  // useLocation works here because App renders inside BrowserRouter (main.tsx).
  const { pathname } = useLocation();
  useDocumentTitle(titleForPath(pathname));

  return (
    <ThemeProvider>
      <StateProvider>
        <div className="app">
          <Header />
          <CaptureStatusBar />
          <main className="app-main">
            <Routes>
              <Route path="/" element={<Navigate to="/devices" replace />} />
              <Route path="/sources" element={<SourcesPage />} />
              <Route path="/devices" element={<DevicesPage />} />
              {/* Legacy single-capture bookmark → the pool that replaced it (Phase 10). */}
              <Route path="/capture" element={<Navigate to="/sources" replace />} />
              {/* /encoding folded into Hardware → Codec map; stale bookmarks redirect. */}
              <Route path="/encoding" element={<Navigate to="/hardware" replace />} />
              <Route path="/network" element={<NetworkPage />} />
              <Route path="/hardware" element={<HardwarePage />} />
              {/* /preview removed in W10.10 J2 — preview moved to Devices page (ADR-0057 (d)).
                  Stale /preview bookmarks hit the catch-all below → redirect to /sources. */}
              <Route path="*" element={<Navigate to="/sources" replace />} />
            </Routes>
          </main>
          <Toaster />
        </div>
      </StateProvider>
    </ThemeProvider>
  );
}
