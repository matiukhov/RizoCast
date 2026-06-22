import { NavLink } from 'react-router';
import { useTheme } from '../../../shared/ThemeProvider';
import type { RuntimeConnState } from '../hooks/useReceiverRuntimeStatus';
import { useReceiverRuntimeStatus } from '../hooks/useReceiverRuntimeStatus';
import type { ReceiverRuntimeStateValue } from '../api/contracts';
import { NAV_ITEMS } from '../nav';
import { MoonIcon, SunIcon } from './icons';

/**
 * Top-of-page nav + runtime badge + theme toggle, laid out on the same
 * three-column grid (brand · nav · actions) as SourceAdminClient's header so the
 * two operator surfaces read as one product. The badge tracks the live WS feed —
 * `idle | starting | running | stopping | failed` — and degrades to
 * `connecting/reconnecting` while the WS is between attempts.
 *
 * Runtime Start/Stop is intentionally NOT in the header: the operator drives the
 * runtime from the Playback page (RuntimeNotRunning placeholder), keeping the
 * header purely navigational. Design tokens live in src/index.css (imported from
 * clients/shared/tokens.css) — see docs/ux/web-client.md §Palette.
 */
function stateClass(state: ReceiverRuntimeStateValue): string {
  switch (state) {
    case 'idle': return 'badge badge--idle';
    case 'starting':
    case 'stopping': return 'badge badge--transient';
    case 'running': return 'badge badge--running';
    case 'failed': return 'badge badge--failed';
  }
}

function connectionLabel(conn: RuntimeConnState): string | null {
  switch (conn) {
    case 'open': return null;
    case 'connecting': return 'connecting…';
    case 'closed': return 'reconnecting…';
  }
}

/** Header-right icon button: sun in dark mode, moon in light mode. */
function ThemeToggleButton(): React.JSX.Element {
  const { theme, toggle } = useTheme();
  return (
    <button
      type="button"
      className="theme-toggle"
      onClick={toggle}
      aria-label={theme === 'dark' ? 'Switch to light theme' : 'Switch to dark theme'}
      title={theme === 'dark' ? 'Switch to light theme' : 'Switch to dark theme'}
    >
      {theme === 'dark' ? <SunIcon /> : <MoonIcon />}
    </button>
  );
}

export function Header(): React.JSX.Element {
  const { status, connection } = useReceiverRuntimeStatus();
  const state: ReceiverRuntimeStateValue = status?.state ?? 'idle';
  const connLabel = connectionLabel(connection);

  return (
    <header className="app-header">
      <div className="app-header__brand">
        <span className="app-header__title">RizoCast Receiver</span>
        {connLabel === null ? (
          <span className={stateClass(state)}>{state}</span>
        ) : (
          <span className="badge badge--reconnecting">{connLabel}</span>
        )}
      </div>
      <nav className="app-header__nav">
        {NAV_ITEMS.map((item) => (
          <NavLink
            key={item.to}
            to={item.to}
            end={item.end ?? false}
            className={({ isActive }) => isActive ? 'nav-link nav-link--active' : 'nav-link'}
          >
            {item.label}
          </NavLink>
        ))}
      </nav>
      <div className="app-header__actions">
        <ThemeToggleButton />
      </div>
    </header>
  );
}
