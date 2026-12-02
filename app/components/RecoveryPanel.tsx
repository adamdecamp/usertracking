import {useState} from 'react';

export type RestoreCandidate = {
  filename: string;
  created?: string;
  systemName?: string;
  userCount?: number;
  valid: boolean;
  error?: string;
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
      <p className="eyebrow">Verified Recovery</p>
      <h2>Restore Backup</h2>
      <p className="hint">
        Select a full database snapshot. Its SHA-256 checksum and internal content hash are verified again immediately
        before restoration. Run the non-destructive drill first to reconstruct and validate the snapshot entirely in
        memory without changing live records.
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
            <b>Passed</b>Restore Drill
          </span>
          <span>
            <b>{drill.userCount}</b>Users Reconstructed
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
        {drillLoading ? 'Running Non-Destructive Drill…' : 'Run Non-Destructive Restore Drill'}
      </button>
      <p className="restore-warning">
        Restoring replaces the selected system&apos;s current database records with the chosen snapshot. Evidence files
        are not deleted.
      </p>
      <button
        className="primary full"
        disabled={!chosen || saving || drillLoading}
        onClick={() => chosen && onRestore(chosen.filename)}
      >
        {saving ? 'Backing Up Current Data and Restoring…' : 'Restore Selected Backup'}
      </button>
    </>
  );
}
