import { NavLink } from 'react-router';
import { useTheme } from '../../../shared/ThemeProvider';
import type { ConnState } from '../state/StateProvider';
import { useRuntimeStatus } from '../state/StateProvider';
import type { SourceRuntimeState } from '../api/contracts';
import { NAV_ITEMS } from '../nav';
import { MoonIcon, SunIcon } from './icons';

// State → CSS class. Colors live in src/index.css so the design tokens stay
// in one place (docs/ux/source-admin.md §Global layout: grey/blue/green/red).
function stateClass(state: SourceRuntimeState): string {
  switch (state) {
    case 'idle': return 'badge badge--idle';
    case 'starting':
    case 'stopping': return 'badge badge--transient';
    case 'running': return 'badge badge--running';
    case 'failed': return 'badge badge--failed';
  }
}

function connectionLabel(conn: ConnState): string | null {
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
  const { status, connection } = useRuntimeStatus();
  const state = status?.state ?? 'idle';
  const connLabel = connectionLabel(connection);

  return (
    <header className="app-header">
      <div className="app-header__brand">
        <span className="app-header__title">RizoCast Source</span>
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
