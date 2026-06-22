import { createContext, useCallback, useContext, useState, type ReactNode } from 'react';

/**
 * Shared theme runtime for both RizoCast UIs (SourceAdminClient + future WebClient).
 *
 * The visual palette lives entirely in CSS (shared/tokens.css, keyed by the
 * `data-theme` attribute on <html>). This provider only owns the *runtime*
 * concerns: the current value, persisting the operator's choice to
 * localStorage, and flipping the attribute on toggle. First-paint application
 * (and OS-preference auto-detect on first visit) is done by the inline FOUC
 * script in index.html BEFORE React mounts, so there is never a flash of the
 * wrong theme; this provider simply reads back whatever that script applied.
 */
type Theme = 'light' | 'dark';
const STORAGE_KEY = 'rzc-theme';

interface ThemeContextValue {
  theme: Theme;
  toggle: () => void;
}

const ThemeContext = createContext<ThemeContextValue | null>(null);

/** Reads the data-theme attribute already applied by the FOUC inline script. */
function readApplied(): Theme {
  return document.documentElement.getAttribute('data-theme') === 'light' ? 'light' : 'dark';
}

export function ThemeProvider({ children }: { children: ReactNode }): React.JSX.Element {
  const [theme, setTheme] = useState<Theme>(readApplied);

  const toggle = useCallback(() => {
    // Functional update so the toggle never depends on a stale `theme` closure.
    setTheme((prev) => {
      const next: Theme = prev === 'dark' ? 'light' : 'dark';
      document.documentElement.setAttribute('data-theme', next);
      localStorage.setItem(STORAGE_KEY, next);
      return next;
    });
  }, []);

  return <ThemeContext.Provider value={{ theme, toggle }}>{children}</ThemeContext.Provider>;
}

export function useTheme(): ThemeContextValue {
  const ctx = useContext(ThemeContext);
  if (!ctx) throw new Error('useTheme must be used within ThemeProvider');
  return ctx;
}
