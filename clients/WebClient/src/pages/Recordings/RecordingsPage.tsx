import { ApiError, useRecordings } from '../../api/queries';
import { ErrorCode } from '../../api/contracts';
import { useReceiverRuntimeStatus } from '../../hooks/useReceiverRuntimeStatus';
import { formatBytes, formatLocalDateTime, formatLocalTime } from '../../lib/format';

/**
 * Recordings table. Active rows (<c>finalizedAt === null</c>) render with a
 * "recording" badge + dimmed size column; finalized rows show the formatted
 * size + a download link.
 *
 * <para>
 * <b>SizeBytes=0 workaround.</b> On Windows, <c>FileInfo.Length</c> reads cached
 * directory metadata that does NOT refresh while the filesink holds the file
 * handle open — so the active recording reports <c>sizeBytes=0</c> for its
 * entire duration. We don't try to show a stale zero; size column for the
 * active row renders as an em-dash. Once <c>runtime/stop</c> closes the handle,
 * the next poll picks up the real size. See master-tracker.md Phase 2 ledger
 * 2026-05-18 "FIX#2" entry for context.
 * </para>
 *
 * <para>
 * <b>Download safety.</b> Browser downloads only finalized rows — Windows holds
 * an exclusive write lock on the active file, so a download attempt would 423
 * anyway and confuse the operator.
 * </para>
 */
export function RecordingsPage(): React.JSX.Element {
  const { status: runtime } = useReceiverRuntimeStatus();
  const recordingState = runtime?.recording.state;
  const { data, isLoading, error } = useRecordings(recordingState);

  if (error instanceof ApiError && error.code === ErrorCode.RecordingRootMissing) {
    return (
      <div className="page-section">
        <div className="banner">Recording root does not exist on disk. Configure it in the Settings tab.</div>
      </div>
    );
  }

  if (isLoading) {
    return <div className="page-section">Loading recordings…</div>;
  }

  if (!data || data.length === 0) {
    return <div className="page-section">No recordings yet.</div>;
  }

  return (
    <div className="page-section">
      <h2>Recordings</h2>
      <table className="recordings">
        <thead>
          <tr>
            <th>File</th>
            <th>Created</th>
            <th>Status</th>
            <th>Size</th>
            <th></th>
          </tr>
        </thead>
        <tbody>
          {data.map((r) => {
            const active = r.finalizedAt === null;
            const href = `/${r.relativePath}`;
            return (
              <tr key={r.relativePath} className={active ? 'active' : ''}>
                <td>{r.name}</td>
                <td>{formatLocalDateTime(r.createdAt)}</td>
                <td>
                  {active
                    ? <span className="badge-active">recording</span>
                    : <span className="badge-finalized">finalized {formatLocalTime(r.finalizedAt)}</span>}
                </td>
                <td>{active ? <span className="dim">—</span> : formatBytes(r.sizeBytes)}</td>
                <td>{active ? null : <a href={href} download>download</a>}</td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
}
