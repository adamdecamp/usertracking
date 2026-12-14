import type {StorageHealth} from '../tracker-workflow-types';
import {SessionChangeIndicator, type SessionChangeSummary} from './SessionChangeIndicator';

const title = (status: StorageHealth['status']) =>
  status === 'healthy'
    ? 'Storage Healthy'
    : status === 'saving'
      ? 'Saving…'
      : status === 'checking'
        ? 'Checking Storage…'
        : status === 'error'
          ? 'Storage Needs Attention'
          : 'Folder Not Mapped';
const when = (value?: string) => (value ? new Date(value).toLocaleString() : '—');

/**
 * The dashboard's status line: local changes waiting to be committed, then the
 * mapped folder's storage status, times and tools. An organization snapshot has
 * no local changes, storage, backups, or Sync, so it gets one plain explanation
 * instead.
 */
export function StorageHealthCard({
  health,
  changes,
  snapshot,
  canVerify,
  verifyDisabled,
  onVerify,
  recoveryDisabled,
  onRecovery
}: {
  health: StorageHealth;
  changes: SessionChangeSummary;
  snapshot: boolean;
  canVerify: boolean;
  verifyDisabled: boolean;
  onVerify: () => void;
  recoveryDisabled?: boolean;
  onRecovery?: () => void;
}) {
  if (snapshot)
    return (
      <section className="storage-health snapshot" role="status">
        <div className="health-summary">
          <span className="health-dot" />
          <div>
            <strong>Organization Status File · Read Only</strong>
            <small>{health.message} To work with live records, Log Off and map the information system folder.</small>
          </div>
        </div>
      </section>
    );
  const message =
    health.message ??
    (health.status === 'unmapped'
      ? 'Map this system folder to enable protected storage.'
      : 'Database, Checksum, and Backup Status');
  return (
    <section className={`storage-health status-line ${health.status}`} aria-label="Status">
      <SessionChangeIndicator summary={changes} />
      <div className="health-summary">
        <span className="health-dot" />
        <div>
          <strong>{title(health.status)}</strong>
          <small title={message}>{message}</small>
        </div>
      </div>
      <div className="health-times">
        <span>
          Last Saved<b>{when(health.lastSaved)}</b>
        </span>
        <span>
          Last Backup<b>{when(health.lastBackup)}</b>
        </span>
        <span>
          Last Sync<b>{when(health.lastSync)}</b>
        </span>
      </div>
      {(canVerify || onRecovery) && (
        <div className="health-actions">
          {canVerify && (
            <button disabled={verifyDisabled} onClick={onVerify}>
              Verify Storage
            </button>
          )}
          {onRecovery && (
            <button disabled={recoveryDisabled} onClick={onRecovery}>
              Recovery Center
            </button>
          )}
        </div>
      )}
    </section>
  );
}
