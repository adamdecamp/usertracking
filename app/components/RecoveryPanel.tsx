import {useState} from 'react';

export type RestoreCandidate = {
  filename: string;
  created?: string | undefined;
  systemName?: string | undefined;
  userCount?: number | undefined;
  valid: boolean;
  error?: string | undefined;
};
export type RestoreDrillResult = {
  healthy: boolean;
  filename: string;
  created: string;
  systemName: string;
  userCount: number;
  contentHash: string;
  testedAtUtc: string;
  nonDestructive: true;
};

export function RestoreModal({
  candidates,
  loading,
  saving,
  drill,
  drillLoading,
  onDrill,
  onRestore
}: {
  candidates: RestoreCandidate[];
  loading: boolean;
  saving: boolean;
  drill: RestoreDrillResult | null;
  drillLoading: boolean;
  onDrill: (filename: string) => void;
  onRestore: (filename: string) => void;
}) {
  const [selected, setSelected] = useState(''),
    chosen = candidates.find(item => item.filename === selected && item.valid);
  return (
    <>
      <p className="eyebrow">System Tools</p>
      <h2>Restore Backup</h2>
      <p className="hint">
        Select a backup. It is checked again for damage or changes just before it is restored. Run Test Restore first:
        it rebuilds the backup in memory to confirm it is usable, without changing current records.
      </p>
      {loading ? (
        <div className="empty">Verifying Available Backups…</div>
      ) : (
        <div className="backup-list">
          {candidates.map(item => (
            <label className={item.valid ? '' : 'invalid'} key={item.filename}>
              <input
                type="radio"
                name="backup"
                disabled={!item.valid || saving || drillLoading}
                checked={selected === item.filename}
                onChange={() => setSelected(item.filename)}
              />
              <span>
                <strong>
                  {item.valid && item.created ? new Date(item.created).toLocaleString() : 'Invalid Backup'}
                </strong>
                <small>
                  {item.valid ? `${item.systemName} · ${item.userCount} Users` : item.error}
                  <br />
                  {item.filename}
                </small>
              </span>
              <b>{item.valid ? 'Verified' : 'Unavailable'}</b>
            </label>
          ))}
          {!candidates.length && (
            <div className="empty">No versioned backups are available for this information system yet.</div>
          )}
        </div>
      )}
      {drill && (
        <div className="audit-summary">
          <span>
            <b>Passed</b>Test Restore
          </span>
          <span>
            <b>{drill.userCount}</b>Users Found
          </span>
          <span>
            <b>{new Date(drill.testedAtUtc).toLocaleString()}</b>Tested
          </span>
        </div>
      )}
      <button
        className="full"
        disabled={!chosen || saving || drillLoading}
        onClick={() => chosen && onDrill(chosen.filename)}
      >
        {drillLoading ? 'Testing Restore…' : 'Test Restore (No Changes)'}
      </button>
      <p className="restore-warning">
        Restoring replaces the selected system&apos;s current records with the chosen backup. Evidence files are not
        deleted.
      </p>
      <div className="dialog-actions">
        <button
          className="primary full"
          disabled={!chosen || saving || drillLoading}
          onClick={() => chosen && onRestore(chosen.filename)}
        >
          {saving ? 'Backing Up Current Data and Restoring…' : 'Restore Selected Backup'}
        </button>
      </div>
    </>
  );
}
