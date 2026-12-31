import {useState} from 'react';
import type {MoveReviewItem} from '../application/move-review.ts';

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
  guided,
  drill,
  drillLoading,
  onDrill,
  onRestore
}: {
  candidates: RestoreCandidate[];
  loading: boolean;
  saving: boolean;
  guided: boolean;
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
        deleted.{' '}
        {guided
          ? 'Uncommitted changes on this computer are combined with the backup; if they cannot be, you are asked first.'
          : 'Uncommitted changes to records on this computer are replaced too; a copy is kept in Recovery Archives on this computer.'}
      </p>
      <div className="dialog-actions">
        <button
          className="primary full"
          disabled={!chosen || saving || drillLoading}
          onClick={() => chosen && onRestore(chosen.filename)}
        >
          {saving ? 'Restoring…' : 'Restore Selected Backup'}
        </button>
      </div>
    </>
  );
}

const moveActionLabels: Record<string, string> = {
  archive: 'Archive',
  relabel: 'Relabel',
  organize: 'Organize',
  rename: 'Rename',
  'restore-saar': 'Restore SAAR',
  restore: 'Restore from Archive',
  rework: 'Rework',
  'old-copy-left': 'Old Copy Left',
  'retire-skipped': 'Old Copy Still Named',
  retire: 'Old Copy Waiting',
  unarchive: 'Unarchive'
};

/**
 * The Recovery Center's file move items (portable-launcher/PortableShareMovesRetire.cs). A move not done at Commit can
 * be tried again at the next Commit or kept where it is; an old copy left on the system folder can only be dismissed,
 * because the records already name the new path; an old copy still waiting is removed at the next Commit. An unarchived
 * PDF a Commit did not copy (its ZIP was no longer in an Archive folder or not on the system folder) can be discarded
 * from the local copy.
 */
export function MoveReviewSection({
  items,
  canWrite,
  onRetry,
  onDismiss
}: {
  items: MoveReviewItem[];
  canWrite: boolean;
  onRetry: (item: MoveReviewItem) => void;
  onDismiss: (item: MoveReviewItem) => void;
}) {
  const moves = items.filter(item => item.kind === 'move'),
    oldCopies = items.filter(item => item.kind !== 'move' && item.kind !== 'unarchive'),
    unarchived = items.filter(item => item.kind === 'unarchive');
  return (
    <div className="audit-list">
      {moves.length > 0 && (
        <article>
          <div>
            <strong>File Moves Not Done at Commit</strong>
            <small>
              {moves.length} File{moves.length === 1 ? '' : 's'} Left in Place
            </small>
          </div>
          {moves.map(item => (
            <p key={item.key}>
              {moveActionLabels[item.action] ?? item.action}: {item.path} → {item.intended}. {item.reason}.{' '}
              {canWrite && (
                <>
                  <button type="button" onClick={() => onRetry(item)}>
                    Try Again at Next Commit
                  </button>{' '}
                  <button type="button" onClick={() => onDismiss(item)}>
                    Keep Where It Is
                  </button>
                </>
              )}
            </p>
          ))}
        </article>
      )}
      {oldCopies.length > 0 && (
        <article>
          <div>
            <strong>Old Copies Left on the System Folder</strong>
            <small>
              {oldCopies.length} Old Cop{oldCopies.length === 1 ? 'y' : 'ies'}
            </small>
          </div>
          {oldCopies.map(item => (
            <p key={`${item.kind}:${item.key}:${item.path}`}>
              {moveActionLabels[item.action] ?? item.action}: {item.path} (records name {item.intended}). {item.reason}
              {item.kind === 'retire-pending' ? ` (${item.attempts ?? 0} of 5 attempts).` : '.'}{' '}
              {canWrite && item.kind === 'old-copy' && (
                <button type="button" onClick={() => onDismiss(item)}>
                  Dismiss
                </button>
              )}
            </p>
          ))}
        </article>
      )}
      {unarchived.length > 0 && (
        <article>
          <div>
            <strong>Unarchived PDFs Not Copied at Commit</strong>
            <small>
              {unarchived.length} PDF{unarchived.length === 1 ? '' : 's'} in the Local Copy
            </small>
          </div>
          {unarchived.map(item => (
            <p key={item.key}>
              {item.path} (from {item.intended}). {item.reason}.{' '}
              {canWrite && (
                <button type="button" onClick={() => onDismiss(item)}>
                  Discard Local PDF
                </button>
              )}
            </p>
          ))}
        </article>
      )}
    </div>
  );
}
