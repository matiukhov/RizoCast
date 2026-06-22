/**
 * Copy text to the clipboard with a legacy fallback.
 *
 * Why: `navigator.clipboard` is only exposed in *secure contexts* (HTTPS or
 * `localhost`). The Source admin UI is routinely served over plain HTTP on a
 * LAN IP (e.g. `http://192.168.x.x:5444/admin`), where `navigator.clipboard`
 * is `undefined` — so the modern path alone left operators with a dead
 * "Copy mount URL" button. We fall back to a hidden-`<textarea>` +
 * `document.execCommand('copy')`, which still works in insecure contexts.
 *
 * Returns a promise resolving `true` on success, `false` if both paths fail
 * (caller decides how to surface "copy the URL manually").
 */
export async function copyText(text: string): Promise<boolean> {
  // Modern path: only available (and only permitted) in secure contexts.
  if (navigator.clipboard !== undefined && window.isSecureContext) {
    try {
      await navigator.clipboard.writeText(text);
      return true;
    } catch {
      // Permission denied or transient failure — fall through to legacy path.
    }
  }
  return legacyCopy(text);
}

/** Hidden-textarea + execCommand('copy') fallback for insecure (HTTP) contexts. */
function legacyCopy(text: string): boolean {
  const ta = document.createElement('textarea');
  ta.value = text;
  // Keep it out of the layout/viewport so focusing it doesn't scroll the page.
  ta.style.position = 'fixed';
  ta.style.top = '-9999px';
  ta.style.left = '-9999px';
  ta.setAttribute('readonly', '');
  document.body.appendChild(ta);
  try {
    ta.select();
    ta.setSelectionRange(0, text.length);
    return document.execCommand('copy');
  } catch {
    return false;
  } finally {
    document.body.removeChild(ta);
  }
}
