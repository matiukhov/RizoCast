/**
 * Network tab — RTSP configuration, HTTP listener, and secure transport (TLS).
 *
 * Does NOT need the capture catalog; gates only on config being loaded.
 *
 * TLS management (ADR-0037 / ADR-0054 / ADR-0055):
 *  - HTTPS toggle: ON → POST /api/tls/provision returns a TlsConfig block that is
 *    dropped into form state via setValue; OFF → clear tls (plaintext).
 *  - Cert mode (auto / advanced) is local UI state only (not persisted). What
 *    persists is the resulting TlsConfig. Re-seeded from the loaded block on every
 *    initial change (post-save refresh / first mount) via classifyTlsMode.
 *  - TLS is BOOT-ONLY — the host reads it once at startup; a restart is required
 *    for a cert change to take effect. A persistent warning badge signals this.
 *
 * Note: the global RTSP mount point + its URL preview were removed — under the Phase 10
 * multi-mount model each virtual device publishes at /devices/<name> (shown in the Device
 * editor), and `rtsp.mountPoint` now only names the out-of-scope IP-camera passthrough mount,
 * so a node-global "/live" URL here was misleading. Bind address, admin-UI port, and TLS are
 * merged into one "Listener & security" section (they all describe the host listener).
 */

import { useCallback, useEffect, useMemo, useState } from 'react';
import { useForm } from 'react-hook-form';
import { useProvisionTls } from '../../api/queries';
import { useStateConfig } from '../../state/StateProvider';
import type { SourceConfig, TlsConfig } from '../../api/contracts';
import { normalizeSourceConfig } from '../../lib/configDefaults';
import { ApiError } from '../../api/client';
import { InfoIcon, WarningIcon } from '../../components/icons';
import { SaveBar } from '../../components/SaveBar';
import { useSaveBar } from '../../hooks/useSaveBar';
import { pushToast } from '../../lib/toast';

/** Local UI state for the TLS cert-management mode. Not persisted. */
type TlsCertMode = 'auto' | 'advanced';

/**
 * Path stem written by the W7.5 provision endpoint (ADR-0054). Used purely to
 * classify a loaded TLS block as auto-generated vs operator-provided so the
 * radio defaults sensibly on form open — NOT load-bearing for persistence.
 */
const AUTO_TLS_PATH_STEM = 'data/certs/source-tls';

/**
 * Heuristically classify a loaded TLS block into the auto/advanced UI mode.
 * A password-less PEM under the provision path stem → auto. Anything else with
 * a non-null block → advanced. Null block (plaintext) defaults to auto so the
 * first time the operator flips HTTPS on they land in the simple path.
 */
function classifyTlsMode(tls: TlsConfig | null | undefined): TlsCertMode {
  if (
    tls?.certKind === 'pem' &&
    tls.password == null &&
    tls.certificatePath?.includes(AUTO_TLS_PATH_STEM)
  ) {
    return 'auto';
  }
  if (tls != null) return 'advanced';
  return 'auto';
}

/** Loader shell — gates on config only (no catalog needed for network settings). */
export function NetworkPage(): React.JSX.Element {
  const config = useStateConfig();

  if (config === null) {
    return <section className="page"><p className="page__hint">Connecting…</p></section>;
  }
  return (
    <section className="page">
      <NetworkForm initial={config} />
    </section>
  );
}

function NetworkForm({ initial }: { initial: SourceConfig }): React.JSX.Element {
  const normalizedInitial = useMemo(() => normalizeSourceConfig(initial), [initial]);

  const { register, watch, setValue, reset, getValues, formState: { isDirty } } =
    useForm<SourceConfig>({ defaultValues: normalizedInitial });

  useEffect(() => { reset(normalizedInitial); }, [normalizedInitial, reset]);

  const subscribe = useCallback((cb: () => void) => watch(cb), [watch]);
  const { countdown, setCountdown, isPending, doSave, onCancel } =
    useSaveBar(getValues, isDirty, reset, normalizedInitial, subscribe);

  const provisionTls = useProvisionTls();

  const bindAddress = watch('rtsp.bindAddress');
  const tls = watch('tls');
  const tlsCertKind = watch('tls.certKind');

  // Username / password are only meaningful for Basic auth; Anonymous disables them so the
  // operator can't enter credentials that the RTSP server would ignore (auth.mode contract).
  const credentialsAnonymous = watch('rtsp.credentials.mode') === 'anonymous';

  // Re-seed cert mode from the on-disk block on every initial change (ADR-0054).
  const [tlsCertMode, setTlsCertMode] = useState<TlsCertMode>(() => classifyTlsMode(initial.tls));
  useEffect(() => { setTlsCertMode(classifyTlsMode(initial.tls)); }, [initial.tls]);

  // HTTPS master toggle: ON → auto-provision a self-signed cert; OFF → clear tls.
  const onToggleHttps = (enabled: boolean) => {
    if (enabled) {
      onProvisionAuto();
    } else {
      setValue('tls', null, { shouldDirty: true });
    }
  };

  // Provision a self-signed cert server-side and drop the returned TlsConfig into
  // form state. The normal dirty→countdown→save then persists it. ADR-0054.
  const onProvisionAuto = () => {
    provisionTls.mutate(undefined, {
      onSuccess: (block) => {
        if (block === undefined) {
          pushToast('error', 'Cert generation failed', 'Empty response from /api/tls/provision');
          return;
        }
        setTlsCertMode('auto');
        setValue('tls', block, { shouldDirty: true });
      },
      onError: (err) => {
        const detail = err instanceof ApiError ? err.message : String(err);
        pushToast('error', 'Cert generation failed', detail);
      },
    });
  };

  // Switch cert mode. INTO advanced: seed a sane TlsConfig object so the
  // register('tls.*') nested fields have an object to bind to (RHF nested-path
  // requirement). INTO auto: re-provision so tls holds a fresh generated block.
  const onSelectCertMode = (mode: TlsCertMode) => {
    if (mode === 'advanced') {
      setTlsCertMode('advanced');
      if (classifyTlsMode(tls) !== 'advanced') {
        setValue('tls', { certKind: 'pfx', certificatePath: '', keyPath: null, password: null }, { shouldDirty: true });
      }
      return;
    }
    // mode === 'auto': only (re)provision when actually transitioning from advanced.
    // Guard avoids discarding a good generated cert on a redundant same-value click.
    if (tlsCertMode !== 'auto') {
      onProvisionAuto();
    }
  };

  return (
    <form className="settings-form" onSubmit={(e) => e.preventDefault()}>

      {/* ── Listener & security (bind address + admin UI port + TLS) ───── */}
      {/*
        These three describe the one host listener, so they share a section:
         - Bind address: RTSP server + HTTP/S listener bind to the same interface (ADR-0055
           unified secure-mode). One field writes both rtsp.bindAddress + listener.bindAddress.
         - Admin UI port: the HTTP/S listener port (distinct from the RTSP port above).
         - TLS: boot-only (ADR-0037/0054) — the host reads it once at startup; a save alone
           does not switch the transport, the operator must restart (warning badge below).
      */}
      <fieldset className="form-section">
        <legend>Listener &amp; security</legend>

        <label className="field">
          <span>
            Bind address{' '}
            <InfoIcon title="Network interface for both the RTSP server and the HTTP/S listener. Use 0.0.0.0 to accept connections on all interfaces, or 127.0.0.1 to restrict to loopback only." />
          </span>
          <input
            type="text"
            placeholder="127.0.0.1"
            value={bindAddress}
            onChange={(e) => {
              const v = e.target.value;
              setValue('rtsp.bindAddress', v, { shouldDirty: true });
              setValue('listener.bindAddress', v, { shouldDirty: true });
            }}
          />
        </label>

        <label className="field">
          <span>Admin UI port</span>
          <input type="number" {...register('listener.port', { valueAsNumber: true })} />
        </label>

        <label className="checkbox">
          <input
            type="checkbox"
            checked={tls != null}
            disabled={provisionTls.isPending}
            onChange={(e) => onToggleHttps(e.target.checked)}
          />
          <span>Enable HTTPS / WSS / RTSPS</span>
        </label>
        <small className="field__hint">
          Serves the admin UI + Source API over HTTPS, runtime-status over WSS, and RTSP over RTSPS.
          Takes effect only after restarting Source.Host.
        </small>
        {provisionTls.isPending && (
          <small className="field__hint">Generating self-signed certificate…</small>
        )}

        {tls != null && (
          <fieldset className="form-subsection">
            <legend>Certificate</legend>
            {/* Cert mode is local UI state — what persists is the resulting TlsConfig (ADR-0054). */}
            <label className="radio">
              <input
                type="radio"
                name="tls-cert-mode"
                checked={tlsCertMode === 'auto'}
                disabled={provisionTls.isPending}
                onChange={() => onSelectCertMode('auto')}
              />{' '}
              Automatic (self-signed, generated)
            </label>
            <label className="radio">
              <input
                type="radio"
                name="tls-cert-mode"
                checked={tlsCertMode === 'advanced'}
                disabled={provisionTls.isPending}
                onChange={() => onSelectCertMode('advanced')}
              />{' '}
              Provide my own certificate (advanced)
            </label>

            {tlsCertMode === 'auto' ? (
              <>
                <label className="field">
                  <span>Certificate path</span>
                  <input type="text" readOnly value={tls.certificatePath} className="field__readonly" />
                </label>
                <button
                  type="button"
                  className="btn"
                  disabled={provisionTls.isPending}
                  onClick={onProvisionAuto}
                >
                  {provisionTls.isPending ? 'Generating…' : 'Regenerate'}
                </button>
                <small className="field__hint">
                  Self-signed → browsers show a security warning until the certificate is trusted on each viewing machine.
                </small>
              </>
            ) : (
              <>
                <label className="field">
                  <span>Certificate kind</span>
                  <select {...register('tls.certKind')}>
                    <option value="pfx">PFX (PKCS#12 bundle)</option>
                    <option value="pem">PEM (cert + key)</option>
                  </select>
                </label>
                <label className="field">
                  <span>Certificate path</span>
                  <input type="text" placeholder="data/certs/source.pfx" {...register('tls.certificatePath')} />
                </label>
                {/* PEM splits cert + private key into two files; keyPath is meaningful only for PEM. */}
                {tlsCertKind === 'pem' && (
                  <label className="field">
                    <span>Private key path</span>
                    <input type="text" placeholder="data/certs/source-key.pem" {...register('tls.keyPath')} />
                  </label>
                )}
                {/* PFX may be password-protected; the password is an indirect secret ref, never stored in config. */}
                {tlsCertKind === 'pfx' && (
                  <label className="field">
                    <span>Password</span>
                    <input type="text" {...register('tls.password')} />
                  </label>
                )}
              </>
            )}

            {/* Boot-only hint — always visible while TLS is on. */}
            <div className="field__warning" role="status">
              <WarningIcon />
              <span>
                After saving, restart <strong>Source.Host</strong> for HTTPS / WSS / RTSPS to take effect.
              </span>
            </div>
          </fieldset>
        )}
      </fieldset>

      {/* ── RTSP ──────────────────────────────────────────────────────── */}
      {/* The single shared GStreamer RTSP server (port + auth). Mount point + URL preview were
          removed: under Phase 10 multi-mount, virtual devices publish at /devices/<name> (shown in
          the Device editor), so a node-global "/live" URL was misleading. The bind address lives in
          the "Listener & security" section above (it is shared with the HTTP/S listener). */}
      <fieldset className="form-section">
        <legend>RTSP</legend>
        <label className="field">
          <span>Port</span>
          <input type="number" min={1} max={65535} {...register('rtsp.port', { valueAsNumber: true })} />
        </label>
        <fieldset className="form-subsection">
          <legend>Credentials</legend>
          <label className="radio">
            <input type="radio" value="anonymous" {...register('rtsp.credentials.mode')} /> Anonymous
          </label>
          <label className="radio">
            <input type="radio" value="basic" {...register('rtsp.credentials.mode')} /> Basic
          </label>
          {/* Username/Password are only shown for Basic auth — Anonymous has no credentials to enter
              (the RTSP server ignores them). register() still binds them so a mode flip preserves
              previously-typed values until save. */}
          {!credentialsAnonymous && (
            <>
              <label className="field">
                <span>Username</span>
                <input type="text" {...register('rtsp.credentials.username')} />
              </label>
              <label className="field">
                <span>Password</span>
                <input type="text" {...register('rtsp.credentials.password')} />
              </label>
            </>
          )}
        </fieldset>
      </fieldset>

      <SaveBar
        isDirty={isDirty}
        isPending={isPending}
        countdown={countdown}
        onSaveNow={() => { setCountdown(null); doSave(); }}
        onStartCountdown={() => setCountdown(15)}
        onCancel={onCancel}
      />
    </form>
  );
}
