import { useAdminConnections, useConnection, useEverConnected } from '../state/StateProvider';

/**
 * Host-wide admin-connections status bar, rendered above the route content so it survives tab
 * navigation. Shows the number of admin browsers currently connected to the state WebSocket
 * (ADR-0065), and the disconnect banner while the WS is not open. The Pipeline/Viewers content
 * was removed here and will surface on the per-device cards instead.
 *
 * The disconnect banner persists for the WHOLE non-open period ('connecting' AND 'closed') to
 * avoid layout flicker on reconnect retries (the reconnect loop toggles between those two states).
 */
export function CaptureStatusBar(): React.JSX.Element | null {
  const connection = useConnection();
  const everConnected = useEverConnected();
  const adminConnections = useAdminConnections();

  if (connection !== 'open') {
    return (
      <div className="banner banner--error banner--with-spinner app-disconnected" role="alert">
        <span className="spinner spinner--sm" aria-hidden="true" />
        <span>{everConnected ? 'Disconnected from the Source — reconnecting…' : 'Connecting to the Source…'}</span>
      </div>
    );
  }

  return (
    <div className="capture-status-bar capture-status-bar--info">
      <div className="capture-status-bar__inner">
        <span className="capture-status-bar__admin-connections">
          Admin connections: <strong>{adminConnections}</strong>
        </span>
      </div>
    </div>
  );
}
