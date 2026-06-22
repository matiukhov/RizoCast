/**
 * Device-scoped MJPEG preview image (ADR-0057 (d), W10.10 J2). Thin wrapper over the shared
 * {@link PreviewImage} engine, bound to GET /api/devices/{name}/preview — the composited, PROCESSED
 * device output (post blur/overlay, after voice-anon/burst). The teardown contract (Chrome multipart
 * socket cancel on unmount) lives in PreviewImage.
 */

import { PreviewImage } from '../../components/PreviewImage';

interface DevicePreviewImageProps {
  /** Device name segment — maps to GET /api/devices/{deviceName}/preview. */
  deviceName: string;
}

/** Renders the device's composited preview stream via the shared {@link PreviewImage}. */
export function DevicePreviewImage({ deviceName }: DevicePreviewImageProps): React.JSX.Element {
  return <PreviewImage endpoint={`/api/devices/${deviceName}/preview`} label={deviceName} />;
}
