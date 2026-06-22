/**
 * Thin wrapper that subscribes the WS levels channel for one device and exposes the latest
 * reading via a render prop. The WS-push path (ADR-0065) replaces the old 5 Hz poll loop;
 * subscribe/unsubscribe lifecycle is managed by {@link useDeviceLevels}.
 */

import type { DeviceLevelsResponse } from '../../api/contracts';
import { useDeviceLevels } from '../../state/StateProvider';

interface DeviceLevelsPollProps {
  /** Device name — maps to the WS levels subscription. */
  deviceName: string;
  /**
   * Render-prop called with the latest pushed levels (or null while the device is idle /
   * not yet streaming). The component itself renders nothing.
   */
  render: (levels: DeviceLevelsResponse | null) => React.ReactNode;
}

/**
 * Subscribes to per-device audio levels via the state WS and passes the latest
 * {@link DeviceLevelsResponse} (or null) to `render`. Subscription is ref-counted by
 * {@link useDeviceLevels} — mount subscribes, unmount unsubscribes.
 */
export function DeviceLevelsPoll({ deviceName, render }: DeviceLevelsPollProps): React.JSX.Element {
  const levels = useDeviceLevels(deviceName);
  // eslint-disable-next-line react/jsx-no-useless-fragment
  return <>{render(levels)}</>;
}
