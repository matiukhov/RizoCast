import { useEffect } from 'react';

/**
 * Sets `document.title` to the given string while the caller is mounted, so the
 * browser tab reflects the active section — e.g. "RizoCast Receiver - Playback"
 * or "RizoCast Source - Hardware". Shared by both operator surfaces
 * (SourceAdminClient, WebClient); each app derives the string from its own nav
 * module (see <app>/src/nav.ts → titleForPath). The static <title> in index.html
 * stays as the pre-React fallback shown before the first paint.
 */
export function useDocumentTitle(title: string): void {
  useEffect(() => {
    document.title = title;
  }, [title]);
}
