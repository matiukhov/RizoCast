import { useEffect, useState } from 'react';
import { useForm } from 'react-hook-form';
import {
  ApiError,
  useProvisionTls,
  useReceiverConfig,
  useUpdateReceiverConfig,
} from '../../api/queries';
import { ErrorCode, type ReceiverConfig, type TlsConfig } from '../../api/contracts';
import { pushToast } from '../../lib/toast';

/**
 * Receiver config editor. Mirrors SourceAdminClient's SettingsForm pattern:
 * react-hook-form drives state plumbing, server validates at <c>runtime/start</c>
 * preflight (no zod resolver — ADR-0010).
 *
 * <para>
 * <b>409 <c>config_write_locked</c></b> means the Receiver's runtime is currently
 * <c>starting</c>/<c>running</c>/<c>stopping</c> and config writes are temporarily
 * forbidden (Source applies the same gate). UI surfaces this as a warning toast
 * — operator stops the runtime first, then re-saves.
 * </para>
 *
 * <para>
 * <b>Source link — host + ports, NOT full URLs (ADR-0055).</b> The operator types
 * the Source host + (advanced) API/RTSP ports; the device (and its /devices/&lt;name&gt;
 * mount) is chosen on the Playback tab and resolved per-start from Source by name
 * (ADR-0044), not configured here. The connection
 * <i>scheme</i> (http/https, rtsp/rtsps) is NOT asked for — it is derived from the
 * unified <b>Secure transport</b> toggle below (<c>tls != null</c>), the same flag
 * that switches the Receiver's own UI/API to https/wss. This is the "one denominator"
 * unification: enabling secure transport makes the Receiver serve over https/wss AND
 * connect to Source over https/rtsps (assumes Source is also TLS — ADR-0055).
 * </para>
 *
 * <para>
 * <b>Listener editable (boot-only); Auth read-only.</b> <c>listener.bindAddress</c> +
 * <c>listener.port</c> are editable in their own fieldset but are bound once at host startup,
 * so a Receiver.Host restart is required after saving them (a persistent banner says so — same
 * boot-only contract as TLS). <c>auth</c> stays a Phase 2 placeholder, not surfaced.
 * </para>
 *
 * <para>
 * <b>Why split into Outer + Inner.</b> <c>useForm&lt;ReceiverConfig&gt;</c>'s
 * <c>defaultValues</c> is invariant — under <c>exactOptionalPropertyTypes: true</c>
 * we cannot pass <c>undefined</c> while the upstream <c>useQuery</c> is still
 * loading. Splitting lets the inner component receive a non-null
 * <c>ReceiverConfig</c> as a normal prop, which collapses the generic inference
 * for <c>handleSubmit</c>.
 * </para>
 */
export function SettingsPage(): React.JSX.Element {
  const { data: cfg, isLoading } = useReceiverConfig();
  if (isLoading || !cfg) {
    return <div className="page-section">Loading config…</div>;
  }
  // `key={JSON.stringify(cfg)}` would force a remount on every server-side
  // normalization round-trip — we don't want that, the form's own useEffect
  // handles re-seeding after save. So mount once per fetched config.
  return <SettingsForm initial={cfg} />;
}

/** TLS cert-management mode shown in the Settings form. Local UI state only (NOT persisted —
 *  what persists is the resulting {@link TlsConfig}); see ADR-0054. */
type TlsCertMode = 'auto' | 'advanced';

/**
 * Path stem the W7.5 provision endpoint writes its self-signed PEM under (ADR-0054). Used purely
 * to classify a loaded TLS block as auto-generated vs operator-provided so the radio defaults
 * sensibly on form open — NOT load-bearing for persistence. Matches the Receiver's own
 * auto-generated cert stem — the Receiver provisions `data/certs/receiver-tls.{pem,key}`
 * (W7.6 / ADR-0055), distinct from the Source's `source-tls` stem.
 */
const AUTO_TLS_PATH_STEM = 'data/certs/receiver-tls';

/**
 * Heuristically classify a loaded TLS block into the auto/advanced UI mode (ADR-0054). A
 * password-less PEM under the provision path stem is treated as the auto-generated self-signed
 * cert; anything else with a non-null block is an operator-provided (advanced) cert. Null block
 * (plaintext) defaults to 'auto' so the first time the operator flips secure transport on they land
 * in the simple path.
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

function SettingsForm({ initial }: { initial: ReceiverConfig }): React.JSX.Element {
  const mutation = useUpdateReceiverConfig();
  const provisionTls = useProvisionTls();
  const { register, handleSubmit, watch, setValue, reset, formState: { isDirty } } =
    useForm<ReceiverConfig>({ defaultValues: initial });

  // Secure transport (TLS, ADR-0037/0054/0055). `tls != null` ⇒ HTTPS/WSS/RTSPS enabled — the
  // unified flag drives BOTH the Receiver's own listener AND the scheme of the built Source link.
  // The whole TlsConfig object round-trips through the form (it lives in defaultValues), so the
  // toggle just sets/clears the block via setValue({shouldDirty}); no per-field save wiring needed.
  const tls = watch('tls');
  // certKind drives advanced-mode field visibility (keyPath for pem, password for pfx).
  const tlsCertKind = watch('tls.certKind');

  // TLS cert-management mode — local UI state only (NOT persisted; what persists is the resulting
  // TlsConfig). Re-seeded from the loaded block whenever `initial` changes (first mount) via
  // classifyTlsMode so the radio reflects whatever's on disk. ADR-0054.
  const [tlsCertMode, setTlsCertMode] = useState<TlsCertMode>(() => classifyTlsMode(initial.tls));
  useEffect(() => { setTlsCertMode(classifyTlsMode(initial.tls)); }, [initial.tls]);

  const onSubmit = (values: ReceiverConfig) => {
    mutation.mutate(values, {
      onSuccess: () => {
        pushToast('success', 'Saved');
        // Re-seed defaultValues to the just-saved values so isDirty clears and
        // the save bar slides away (RHF keeps isDirty true until reset).
        reset(values);
      },
      onError: (err) => {
        if (err instanceof ApiError && err.code === ErrorCode.ConfigWriteLocked) {
          pushToast('warning', 'Cannot save while runtime is active', 'Stop the Receiver runtime first.');
        } else {
          const detail = err instanceof ApiError
            ? `${err.code ?? 'error'}: ${err.message}`
            : (err as Error).message;
          pushToast('error', 'Save failed', detail);
        }
      },
    });
  };

  // Turning secure transport ON: provision a self-signed cert server-side (ADR-0054) and drop the
  // returned block into form state — the normal Save then persists it. Explicit user action. On
  // failure leave the toggle off (do NOT set tls) and toast.
  const onProvisionAuto = () => {
    provisionTls.mutate(undefined, {
      onSuccess: (block) => {
        // Endpoint always returns the block on 200; guard the union member from apiPost<T>.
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

  // Secure-transport master toggle: ON → auto-provision (default mode); OFF → clear tls (plaintext).
  const onToggleSecure = (enabled: boolean) => {
    if (enabled) {
      onProvisionAuto();
    } else {
      setValue('tls', null, { shouldDirty: true });
    }
  };

  // Switch cert mode. INTO advanced from a null/auto block: seed a sane object first so the
  // register('tls.*') nested fields have an object to bind to (RHF nested-path requirement).
  // INTO auto from advanced: re-provision so tls holds a fresh generated block. ADR-0054.
  const onSelectCertMode = (mode: TlsCertMode) => {
    if (mode === 'advanced') {
      setTlsCertMode('advanced');
      if (classifyTlsMode(tls) !== 'advanced') {
        setValue(
          'tls',
          { certKind: 'pfx', certificatePath: '', keyPath: null, password: null },
          { shouldDirty: true },
        );
      }
      return;
    }
    // mode === 'auto'. Only (re)provision when actually transitioning from advanced. Controlled
    // radios don't fire onChange when already selected, but guard explicitly so a future refactor
    // can't silently discard a good generated cert on a redundant click — the Regenerate button is
    // the explicit re-generation action.
    if (tlsCertMode !== 'auto') {
      onProvisionAuto();
    }
  };

  return (
    <form className="settings-form" onSubmit={handleSubmit(onSubmit)}>
      <fieldset>
        <legend>Source link</legend>
        <label>
          Host
          <input type="text" placeholder="127.0.0.1" {...register('source.host')} />
        </label>
        <small className="dim">
          Scheme (http/https, rtsp/rtsps) follows the Secure transport toggle.
        </small>
        {/* Ports are "advanced" — the defaults (5444 / 8554) match the Source listener + RTSP
            defaults, so the everyday operator only edits Host. The device (and its /devices/<name>
            mount) is no longer configured here — it is chosen on the Playback tab and resolved
            per-start from Source by name (ADR-0044). Collapsed into a <details> to keep the common
            path uncluttered. */}
        <details>
          <summary className="dim">Advanced (ports)</summary>
          <label>
            API port
            <input
              type="number"
              min={1}
              max={65535}
              placeholder="5444"
              {...register('source.apiPort', { valueAsNumber: true })}
            />
          </label>
          <label>
            RTSP port
            <input
              type="number"
              min={1}
              max={65535}
              placeholder="8554"
              {...register('source.rtspPort', { valueAsNumber: true })}
            />
          </label>
        </details>
        {/* No credentials block — the Receiver no longer stores RTSP credentials in
            its config (SourceLinkConfig has host/apiPort/rtspPort only). They are
            resolved live from Source at connect time, so there is nothing to enter here. */}
      </fieldset>

      <fieldset>
        <legend>Recording</legend>
        <label>
          <input type="checkbox" {...register('recording.enabled')} /> Enable
        </label>
        <label>
          Container
          <select {...register('recording.container')}>
            <option value="matroska">matroska (default)</option>
            <option value="mp4-fragmented">mp4-fragmented</option>
          </select>
        </label>
        <label>
          Root (under wwwroot/)
          <input type="text" {...register('recording.root')} />
        </label>
      </fieldset>

      <fieldset>
        <legend>LL-DASH</legend>
        <label>
          <input type="checkbox" {...register('dash.enabled')} /> Enable
        </label>
        <label>
          Root (under wwwroot/)
          <input type="text" {...register('dash.root')} />
        </label>
        <label>
          Segment duration (ms)
          <input type="number" {...register('dash.segmentDurationMs', { valueAsNumber: true })} />
        </label>
        <label>
          {/* Live-edge latency target (ms). Drives the MPD suggestedPresentationDelay +
              Latency target, which dash.js follows. Default 3200 (= 2× segment duration,
              two-segment margin). Raise (e.g. 4000) for passthrough/high-jitter cameras where
              the budget underruns — chunk-mode=2 trades latency for smoothness. Must exceed the
              keyframe-aligned segment duration (= camera GOP in passthrough). */}
          Live latency target (ms)
          <input type="number" {...register('dash.liveDelayMs', { valueAsNumber: true })} />
        </label>
        <label>
          Time-shift buffer (s)
          <input type="number" {...register('dash.timeShiftBufferDepthSeconds', { valueAsNumber: true })} />
        </label>
      </fieldset>

      {/*
        Listener (Admin UI / API). bindAddress + port are read once when Kestrel binds at host
        startup, so changing them needs a Receiver.Host restart (boot-only, like TLS) — the banner
        says so. Every OTHER setting applies via Save (PUT updates the live config) + a runtime
        stop/start, with no host restart.
      */}
      <fieldset>
        <legend>Listener (Admin UI / API)</legend>
        <label>
          Bind address
          <input type="text" {...register('listener.bindAddress')} />
        </label>
        <label>
          Port
          <input type="number" {...register('listener.port', { valueAsNumber: true })} />
        </label>
        <div className="banner banner--info">
          After saving, restart <strong>Receiver.Host</strong> for a new bind address / port to
          take effect (the listener is bound once at startup).
        </div>
      </fieldset>

      {/*
        Secure transport (TLS, ADR-0037/0054/0055). The toggle flips the whole `tls` block:
        ON → auto-provision a self-signed cert server-side (POST /api/tls/provision) and stash the
        returned TlsConfig in form state; OFF → null (plaintext). This is the UNIFIED secure-mode
        flag — it switches the Receiver's own UI/API to https/wss AND the built Source link to
        https/rtsps (ADR-0055). TLS is BOOT-ONLY — the host reads it once at startup, so a Receiver
        restart is required after saving (persistent hint below).
      */}
      <fieldset>
        <legend>Secure transport (TLS)</legend>
        <label>
          <input
            type="checkbox"
            checked={tls != null}
            disabled={provisionTls.isPending}
            onChange={(e) => onToggleSecure(e.target.checked)}
          />{' '}
          Enable HTTPS / WSS / RTSPS
        </label>
        <small className="dim">
          Serves this Receiver's UI over HTTPS + runtime-status over WSS, and connects to Source
          over HTTPS / RTSPS. Assumes Source is also running with secure transport on.
          Auto mode generates a password-less self-signed certificate — browsers warn until you
          trust it.
        </small>
        {provisionTls.isPending && (
          <small className="dim">Generating self-signed certificate…</small>
        )}

        {tls != null && (
          <fieldset>
            <legend>Certificate</legend>
            {/*
              Cert mode is local UI state (NOT persisted) — what persists is the resulting TlsConfig.
              Auto = the generated self-signed cert; Advanced = operator brings their own (ADR-0054).
            */}
            <label>
              <input
                type="radio"
                name="tls-cert-mode"
                checked={tlsCertMode === 'auto'}
                disabled={provisionTls.isPending}
                onChange={() => onSelectCertMode('auto')}
              />{' '}
              Automatic (self-signed, generated)
            </label>
            <label>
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
                <label>
                  Generated certificate path
                  <input type="text" readOnly value={tls.certificatePath} />
                </label>
                <button
                  type="button"
                  className="btn"
                  disabled={provisionTls.isPending}
                  onClick={onProvisionAuto}
                >
                  {provisionTls.isPending ? 'Generating…' : 'Regenerate'}
                </button>
                <small className="dim">
                  Self-signed → browsers show a security warning until the certificate is trusted on
                  each viewing machine.
                </small>
              </>
            ) : (
              <>
                <label>
                  Certificate kind
                  <select {...register('tls.certKind')}>
                    <option value="pfx">PFX (PKCS#12 bundle)</option>
                    <option value="pem">PEM (cert + key)</option>
                  </select>
                </label>
                <label>
                  Certificate path
                  <input
                    type="text"
                    placeholder="data/certs/receiver.pfx"
                    {...register('tls.certificatePath')}
                  />
                </label>
                {/* PEM splits cert + private key into two files; PFX bundles them, so keyPath
                    is meaningful only for PEM. */}
                {tlsCertKind === 'pem' && (
                  <label>
                    Private key path
                    <input
                      type="text"
                      placeholder="data/certs/receiver-key.pem"
                      {...register('tls.keyPath')}
                    />
                  </label>
                )}
                {/* A PFX bundle may be password-protected; the password is referenced indirectly
                    (env / secret ref) — never stored in the config. PEM here is generated
                    password-less so this field is shown only for PFX. */}
                {tlsCertKind === 'pfx' && (
                  <label>
                    Password
                    <input
                      type="text"
                      {...register('tls.password')}
                    />
                  </label>
                )}
              </>
            )}

            {/*
              Boot-only hint — always visible while TLS is on. TLS is read once at host startup
              (ADR-0037), so a save alone does not switch the transport; the operator must restart.
            */}
            <div className="banner banner--info">
              After saving, restart <strong>Receiver.Host</strong> for HTTPS / WSS / RTSPS to take
              effect (TLS is read once at startup).
            </div>
          </fieldset>
        )}
      </fieldset>

      {/* Fixed save bar — slides in from the viewport bottom on the first dirty
          edit (ported from SourceAdminClient). Cancel reverts to the last-saved
          values via RHF reset; Save submits the full document (PUT /api/config). */}
      <div className={`save-bar ${isDirty ? 'save-bar--visible' : ''}`}>
        <div className="save-bar__inner">
          <span className="save-bar__status">{isDirty ? 'unsaved changes' : ''}</span>
          <button
            type="button"
            className="btn"
            onClick={() => reset()}
            disabled={mutation.isPending || !isDirty}
          >
            Cancel
          </button>
          <button type="submit" className="btn btn--primary" disabled={mutation.isPending || !isDirty}>
            {mutation.isPending ? 'Saving…' : 'Save'}
          </button>
        </div>
      </div>
    </form>
  );
}
