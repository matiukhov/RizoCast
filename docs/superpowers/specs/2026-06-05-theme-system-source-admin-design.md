# Theme System — RizoCast Source Admin UI

**Date:** 2026-06-05
**Status:** Approved — ready for implementation

## Context

Source Admin UI (`clients/SourceAdminClient`) uses a single `index.css` with a dark-only palette and no theme switching. Goal: introduce a dual-theme system (dark + light) with system preference auto-detection on first visit, a UI toggle in the header, and a shared CSS infrastructure ready for migration to Receiver WebClient. All colors are already in CSS custom properties — a solid foundation.

**Design decisions (operator-confirmed):**
- Light theme: clean white, accent **violet-600 `#7c3aed`**
- Dark theme: retains charcoal background, accent changes from amber → **sky-400 `#38bdf8`**
- `--amber-*` renamed to `--accent-*` (mechanical find-replace)
- `--transient`: dark `#818cf8` (sufficiently distinct from sky), light `#3b82f6`
- Toggle: ☀️/🌙 icon button in header right side, adjacent to status badge
- Architecture: `clients/shared/tokens.css` (single token source) + `@import` in each UI
- FOUC-fix: inline `<script>` in `index.html` before React mount

---

## Full Token Table

### `clients/shared/tokens.css`

```css
/* ── Dark (default + explicit) ────────────────────────────── */
:root,
[data-theme="dark"] {
  /* Surfaces */
  --bg:              #08090b;
  --bg-raised:       #0f1013;
  --bg-surface:      #16171d;
  --bg-overlay:      #1c1d26;

  /* Borders */
  --border:          #1f2029;
  --border-hi:       #2e303d;
  --border-hover:    #3a3a50;

  /* Text */
  --text:            #ededf2;
  --text-2:          #9d9dba;
  --text-3:          #6b6b88;

  /* Accent (sky-400, replaces amber) */
  --accent:              #38bdf8;
  --accent-soft:         #0ea5e9;
  --accent-hover:        #7dd3fc;
  --accent-glow:         rgba(56, 189, 248, 0.13);
  --accent-glow-strong:  rgba(56, 189, 248, 0.24);
  --accent-text:         #08090b;   /* text on accent button */

  /* Status */
  --running:         #34d399;
  --running-bg:      rgba(52, 211, 153, 0.09);
  --failed:          #f87171;
  --failed-bg:       rgba(248, 113, 113, 0.09);
  --idle:            #46475c;
  --idle-bg:         rgba(70, 71, 92, 0.22);
  --transient:       #818cf8;
  --transient-bg:    rgba(129, 140, 248, 0.1);
  --reconnecting:    #fb923c;
  --reconnecting-bg: rgba(251, 146, 60, 0.09);

  /* Warning */
  --warning:         #f0c040;
  --warning-bg:      rgba(234, 179, 8, 0.06);
  --warning-border:  rgba(234, 179, 8, 0.40);

  /* Levels meter gradient */
  --levels-start:    #22d3a0;
  --levels-end:      #ff4444;
  --levels-peak:     rgba(255, 255, 255, 0.75);

  /* Typography */
  --font-ui:   'DM Sans', -apple-system, system-ui, sans-serif;
  --font-head: 'Syne', var(--font-ui);
  --font-mono: 'JetBrains Mono', 'Consolas', ui-monospace, monospace;

  color-scheme: dark;
}

/* ── Light ────────────────────────────────────────────────── */
[data-theme="light"] {
  /* Surfaces */
  --bg:              #ffffff;
  --bg-raised:       #f9fafb;
  --bg-surface:      #f3f4f6;
  --bg-overlay:      #ffffff;

  /* Borders */
  --border:          #e5e7eb;
  --border-hi:       #d1d5db;
  --border-hover:    #b4bbc6;

  /* Text */
  --text:            #111827;
  --text-2:          #4b5563;
  --text-3:          #9ca3af;

  /* Accent (violet-600) */
  --accent:              #7c3aed;
  --accent-soft:         #6d28d9;
  --accent-hover:        #8b5cf6;
  --accent-glow:         rgba(124, 58, 237, 0.08);
  --accent-glow-strong:  rgba(124, 58, 237, 0.16);
  --accent-text:         #ffffff;

  /* Status */
  --running:         #059669;
  --running-bg:      rgba(5, 150, 105, 0.08);
  --failed:          #dc2626;
  --failed-bg:       rgba(220, 38, 38, 0.08);
  --idle:            #6b7280;
  --idle-bg:         rgba(107, 114, 128, 0.12);
  --transient:       #3b82f6;
  --transient-bg:    rgba(59, 130, 246, 0.08);
  --reconnecting:    #ea580c;
  --reconnecting-bg: rgba(234, 88, 12, 0.08);

  /* Warning */
  --warning:         #b45309;
  --warning-bg:      rgba(180, 83, 9, 0.06);
  --warning-border:  rgba(180, 83, 9, 0.35);

  /* Levels meter gradient */
  --levels-start:    #059669;
  --levels-end:      #dc2626;
  --levels-peak:     rgba(0, 0, 0, 0.40);

  /* Typography — identical to dark */
  --font-ui:   'DM Sans', -apple-system, system-ui, sans-serif;
  --font-head: 'Syne', var(--font-ui);
  --font-mono: 'JetBrains Mono', 'Consolas', ui-monospace, monospace;

  color-scheme: light;
}
```

---

## Architecture

```
clients/
├── shared/
│   ├── tokens.css          ← NEW: single token source (dark + light)
│   └── ThemeProvider.tsx   ← NEW: React context + localStorage + data-theme
└── SourceAdminClient/
    ├── index.html          ← MODIFY: +inline FOUC-script before </head>
    └── src/
        ├── index.css       ← MODIFY: @import shared/tokens + rename --amber→--accent
        ├── App.tsx         ← MODIFY: <ThemeProvider> wrap
        └── components/
            └── Header.tsx  ← MODIFY: +ThemeToggle button
```

**Receiver WebClient** (future migration — 4 identical changes):
`clients/WebClient/index.html`, `src/index.css`, `src/App.tsx`, `src/components/Header.tsx`

---

## Wave 1 — Shared infrastructure

### 1.1 Create `clients/shared/tokens.css`
Full content: token table above. Two blocks: `:root, [data-theme="dark"]` and `[data-theme="light"]`.

### 1.2 Create `clients/shared/ThemeProvider.tsx`

```tsx
import { createContext, useContext, useState, useCallback } from 'react';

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

export function ThemeProvider({ children }: { children: React.ReactNode }) {
  const [theme, setTheme] = useState<Theme>(readApplied);

  const toggle = useCallback(() => {
    const next: Theme = theme === 'dark' ? 'light' : 'dark';
    document.documentElement.setAttribute('data-theme', next);
    localStorage.setItem(STORAGE_KEY, next);
    setTheme(next);
  }, [theme]);

  return <ThemeContext.Provider value={{ theme, toggle }}>{children}</ThemeContext.Provider>;
}

export function useTheme(): ThemeContextValue {
  const ctx = useContext(ThemeContext);
  if (!ctx) throw new Error('useTheme must be used within ThemeProvider');
  return ctx;
}
```

---

## Wave 2 — Source Admin CSS wiring

### 2.1 Modify `clients/SourceAdminClient/src/index.css`

**Step A** — first line of file:
```css
@import '../../shared/tokens.css';
```

**Step B** — delete the entire `:root { ... }` color token block (~lines 1–35 with color variables and `color-scheme: dark`). Tokens now live in shared file.

**Step C** — find-replace across the file (order matters — longer names first):
| Find | Replace |
|---|---|
| `--amber-glow-strong` | `--accent-glow-strong` |
| `--amber-glow` | `--accent-glow` |
| `--amber-soft` | `--accent-soft` |
| `--amber-text` | `--accent-text` |
| `--amber` | `--accent` |

**Step D** — replace remaining hardcoded colors with tokens (~6 locations):
| Hardcoded | Token |
|---|---|
| `#3a3a50` | `var(--border-hover)` |
| `#f0b040` | `var(--accent-hover)` |
| `#f0c040` | `var(--warning)` |
| `rgba(234, 179, 8, ...)` | `var(--warning-bg)` / `var(--warning-border)` |
| `#22d3a0` | `var(--levels-start)` |
| `#ff4444` | `var(--levels-end)` |
| `rgba(255, 255, 255, 0.75)` (peak hold) | `var(--levels-peak)` |
| `#ff8888` (failed btn hover) | `var(--failed)` |

Note: `LevelsMeter.tsx` inline styles (`--rms`, `--peak`) are dynamic data props — leave as-is.

### 2.2 Modify `clients/SourceAdminClient/index.html`

Add before `</head>` (after font `<link>` tags):
```html
<script>
  (function () {
    var t = localStorage.getItem('rzc-theme');
    var theme = (t === 'light' || t === 'dark')
      ? t
      : (window.matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light');
    document.documentElement.setAttribute('data-theme', theme);
  }());
</script>
```

---

## Wave 3 — Source Admin React wiring

### 3.1 Modify `clients/SourceAdminClient/src/App.tsx`

Wrap root JSX in `<ThemeProvider>`:
```tsx
import { ThemeProvider } from '../../shared/ThemeProvider';
// ...
return (
  <ThemeProvider>
    <CaptureFeedProvider>
      {/* existing tree */}
    </CaptureFeedProvider>
  </ThemeProvider>
);
```

### 3.2 Modify `clients/SourceAdminClient/src/components/Header.tsx`

Add `ThemeToggleButton` adjacent to status badge (before it in DOM order):

```tsx
import { useTheme } from '../../../shared/ThemeProvider';

function ThemeToggleButton() {
  const { theme, toggle } = useTheme();
  return (
    <button
      className="theme-toggle"
      onClick={toggle}
      aria-label={theme === 'dark' ? 'Switch to light theme' : 'Switch to dark theme'}
    >
      {theme === 'dark' ? <SunIcon /> : <MoonIcon />}
    </button>
  );
}
```

Add CSS for `.theme-toggle` in `index.css`:
```css
.theme-toggle {
  width: 28px;
  height: 28px;
  display: flex;
  align-items: center;
  justify-content: center;
  border: 1px solid var(--border-hi);
  border-radius: 5px;
  background: var(--bg-surface);
  color: var(--text-3);
  cursor: pointer;
  transition: border-color 0.15s, color 0.15s;
}
.theme-toggle:hover {
  border-color: var(--border-hover);
  color: var(--text);
}
```

Add two inline SVG icons (14×14) in `components/icons.tsx`:
- `SunIcon` — circle + 8 rays (Lucide sun)
- `MoonIcon` — crescent (Lucide moon)

---

## Verification

1. `cd clients/SourceAdminClient && npm run dev`
2. Open http://localhost:5173/admin (or proxied port)
3. **FOUC**: page reload — theme applies instantly, no white flash
4. **Toggle**: click ☀️/🌙 — theme switches without reload, localStorage written
5. **Persistence**: close/reopen tab — theme persists
6. **System auto-detect**: clear localStorage → reload → theme matches OS preference
7. **Dark theme visual checklist**: nav accent sky-400, buttons sky-400, status badges correct
8. **Light theme visual checklist**: white background, violet-600 accent, all forms readable, levels meter
9. **Build**: `pwsh build/publish-source.ps1` — no errors, wwwroot/admin updated

---

## Future Migration to Receiver WebClient

When the time comes — 4 files, same pattern:
- `clients/WebClient/src/index.css` → `@import '../../shared/tokens.css'`, remove old `:root`
- `clients/WebClient/index.html` → same FOUC script
- `clients/WebClient/src/App.tsx` → `<ThemeProvider>` wrap (same import)
- `clients/WebClient/src/components/Header.tsx` → `<ThemeToggleButton>` (same component)

Receiver currently uses `--accent: #1f6feb` (blue) — decision on whether to adopt violet/sky made separately at migration time.
