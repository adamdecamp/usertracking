import type {AuditView} from '../tracker-workflow-types';
import {waitingAuditWords} from '../application/waiting-audit';
import {
  recoveryAction,
  recoveryDetail,
  recoveryNeedsRetry,
  recoveryRunState,
  recoveryStage,
  recoveryTime
} from '../application/recovery-wording';
import type {ReconciliationIssue} from '../workflow-utils';
import type {OperatorDirectoryEntry} from '../infrastructure/portable-contracts';
import type {CatalogRecoveryStatus, RecoveryCenterController, RecoveryStatus} from './useRecoveryCenter';
import {AccessibleModal} from './AccessibleModal';
import {StatusLine} from './StatusLine';
import {MoveReviewSection} from './RecoveryPanel';
import {WaitingAuditLines} from './WaitingAuditLines';
import type {MoveReviewItem} from '../application/move-review.ts';

export function RecoveryCenterModal({
  status,
  catalog,
  loading,
  error,
  canWrite,
  onRetrySync,
  onDefer,
  onRestorePrevious,
  onDownload,
  moveReviews = [],
  onRetryMove = () => undefined,
  onDismissMove = () => undefined
}: {
  status: RecoveryStatus | null;
  catalog: CatalogRecoveryStatus | null;
  loading: boolean;
  error: string;
  canWrite: boolean;
  onRetrySync: () => void;
  onDefer: (key: string) => void;
  moveReviews?: MoveReviewItem[] | undefined;
  onRetryMove?: ((item: MoveReviewItem) => void) | undefined;
  onDismissMove?: ((item: MoveReviewItem) => void) | undefined;
  onRestorePrevious: () => void;
  onDownload: () => void;
}) {
  const pending = status?.retryQueue.filter(item => item.state === 'pending') ?? [],
    byOrganization = new Map<string, number>();
  for (const item of pending) {
    const organization = item.organization || 'System-Wide';
    byOrganization.set(organization, (byOrganization.get(organization) ?? 0) + 1);
  }
  return (
    <>
      <p className="eyebrow">Status</p>
      <h2>Recovery Center</h2>
      <p className="hint">
        Shows the last operation, any actions waiting to retry, and whether the records saved before the latest Commit
        or restore can be brought back. Recovery never deletes evidence.
      </p>
      {loading && <div className="empty">Checking Recovery Status…</div>}
      {error && (
        <p className="restore-warning">
          <b>Recovery Status Failed:</b> {error}
        </p>
      )}
      {status && !loading && (
        <>
          <div className="audit-summary">
            <span>
              <b>{recoveryRunState(status.recoveryRun?.state)}</b>Last Operation
            </span>
            <span>
              <b>{pending.length}</b>Waiting to Retry
            </span>
            <span>
              <b>{catalog?.previous ? 'Available' : 'Not Yet Available'}</b>Earlier Records
            </span>
          </div>
          {status.recoveryRun && (
            <div className="provenance-grid">
              <span>
                Operation<b>{recoveryAction(status.recoveryRun.action)}</b>
              </span>
              <span>
                Stage<b>{recoveryStage(status.recoveryRun.stage)}</b>
              </span>
              <span>
                Organization<b>{status.recoveryRun.organization || 'System-Wide'}</b>
              </span>
              <span>
                Last Updated<b>{recoveryTime(status.recoveryRun.updatedAtUtc)}</b>
              </span>
              <span className="span2">
                Detail<small>{recoveryDetail(status.recoveryRun.state, status.recoveryRun.message)}</small>
              </span>
            </div>
          )}
          {byOrganization.size > 0 && (
            <div className="audit-list">
              {Array.from(byOrganization).map(([organization, count]) => (
                <article key={organization}>
                  <div>
                    <strong>{organization}</strong>
                    <small>
                      {count} Pending Action{count === 1 ? '' : 's'}
                    </small>
                  </div>
                  {pending
                    .filter(item => (item.organization || 'System-Wide') === organization)
                    .map(item => (
                      <p key={item.key}>
                        {recoveryAction(item.action)}: {item.message}{' '}
                        {canWrite && (
                          <button type="button" onClick={() => onDefer(item.key)}>
                            Defer
                          </button>
                        )}
                      </p>
                    ))}
                </article>
              ))}
            </div>
          )}
          {moveReviews.length > 0 && (
            <MoveReviewSection
              items={moveReviews}
              canWrite={canWrite}
              onRetry={onRetryMove}
              onDismiss={onDismissMove}
            />
          )}
          <div className="message-actions">
            <button
              type="button"
              className={recoveryNeedsRetry(status.recoveryRun?.state, pending.length) ? 'primary' : undefined}
              disabled={!canWrite}
              onClick={onRetrySync}
            >
              Retry Through Sync
            </button>
            <button type="button" disabled={!canWrite || !catalog?.previous} onClick={onRestorePrevious}>
              Restore Earlier Records
            </button>
            <button type="button" onClick={onDownload}>
              Download Recovery Report
            </button>
          </div>
          <p className="hint">
            Restoring the earlier records never moves or deletes evidence. Retry Through Sync picks up where any
            unfinished actions stopped, reusing the work already done.
          </p>
        </>
      )}
    </>
  );
}
export function RecoveryCenterLayer({
  recovery,
  canWrite,
  onRetrySync
}: {
  recovery: RecoveryCenterController;
  canWrite: boolean;
  onRetrySync: () => void;
}) {
  // The Recovery Center button sits in the storage status row; this layer only shows the window.
  return (
    <>
      {recovery.open && (
        <AccessibleModal label="Recovery Center" onClose={recovery.close}>
          <RecoveryCenterModal
            status={recovery.status}
            catalog={recovery.catalog}
            loading={recovery.loading}
            error={recovery.error}
            canWrite={canWrite}
            onRetrySync={() => {
              recovery.close();
              onRetrySync();
            }}
            onDefer={key => void recovery.defer(key)}
            moveReviews={recovery.moveReviews}
            onRetryMove={item => void recovery.retryMove(item)}
            onDismissMove={item => void recovery.dismissMove(item)}
            onRestorePrevious={() => void recovery.restorePrevious()}
            onDownload={recovery.download}
          />
        </AccessibleModal>
      )}
    </>
  );
}

export function ReconciliationModal({
  issues,
  loading,
  error,
  reportGenerating,
  reportStatus,
  onGenerateReport,
  savedAt,
  onRunAgain
}: {
  issues: ReconciliationIssue[];
  loading: boolean;
  error: string;
  reportGenerating: boolean;
  reportStatus: string;
  onGenerateReport: () => void;
  savedAt?: string;
  onRunAgain?: () => void;
}) {
  const high = issues.filter(issue => issue.severity === 'High').length;
  return (
    <>
      <p className="eyebrow">Reports &amp; Oversight</p>
      <h2>Reconciliation Center</h2>
      <p className="hint">
        Checks evidence listed in the records for the same filename in more than one place, duplicate users or email
        addresses, changed files, and conflicting account status or organization. Missing requirements are not listed
        here; normal compliance reporting shows them. Unrecorded files, REWORK files, and anything in Archive are
        skipped. No files or records are changed.
      </p>
      {savedAt && !loading && (
        <div className="message-actions">
          <p className="renamer-message">
            <b>Saved Results:</b> from {new Date(savedAt).toLocaleString()}. Changes made since then are not reflected.
          </p>
          {onRunAgain && (
            <button type="button" onClick={onRunAgain}>
              Run Reconciliation Again
            </button>
          )}
        </div>
      )}
      {loading && <div className="empty">Checking Recorded Evidence…</div>}
      {error && (
        <p className="restore-warning">
          <b>Reconciliation Failed:</b> {error}
        </p>
      )}
      {!loading && !error && (
        <>
          <div className="audit-summary">
            <span>
              <b>{issues.length}</b>Total Issues
            </span>
            <span>
              <b>{high}</b>High Priority
            </span>
            <span>
              <b>{issues.length - high}</b>Review
            </span>
          </div>
          <button type="button" className="primary full" disabled={reportGenerating} onClick={onGenerateReport}>
            {reportGenerating ? 'Generating Reconciliation Report…' : 'Generate PDF Report'}
          </button>
          <StatusLine message={reportStatus} />
          <div className="reconciliation-list">
            {issues.map(issue => (
              <article key={issue.id} className={issue.severity.toLowerCase()}>
                <div>
                  <strong>{issue.category}</strong>
                  <span className={`status ${issue.severity === 'High' ? 'overdue' : 'due'}`}>{issue.severity}</span>
                </div>
                <p>{issue.summary}</p>
                <small>
                  {issue.detail}
                  {issue.path && (
                    <>
                      <br />
                      <code>{issue.path}</code>
                    </>
                  )}
                </small>
              </article>
            ))}
            {!issues.length && (
              <div className="empty">No file collisions, duplicate records, or data conflicts were found.</div>
            )}
          </div>
        </>
      )}
    </>
  );
}

export function AuditLogModal({
  view,
  loading,
  error,
  onExportReceipt
}: {
  view: AuditView | null;
  loading: boolean;
  error: string;
  onExportReceipt: () => void;
}) {
  const waiting = view ? waitingAuditWords(view) : undefined;
  return (
    <>
      <p className="eyebrow">Reports &amp; Oversight</p>
      <h2>Audit Log</h2>
      <p className="hint">
        The whole log is checked for tampering before entries are shown. Viewing the log does not add an audit entry.
      </p>
      {loading && <div className="empty">Verifying Audit Log…</div>}
      {error && (
        <p className="restore-warning">
          <b>Integrity Check Failed:</b> {error}
        </p>
      )}
      {view && !loading && !error && (
        <>
          <div className="audit-summary">
            <span>
              <b>{view.entries}</b>Total Entries
            </span>
            <span>
              <b>{view.files}</b>Daily Files
            </span>
            <span>
              <b>{view.lastTimestamp ? new Date(view.lastTimestamp).toLocaleString() : '—'}</b>Latest Entry
            </span>
          </div>
          <button type="button" className="primary full" onClick={onExportReceipt}>
            Export Independent Audit Receipt
          </button>
          <p className="hint">
            Keep the receipt outside the system folder. An auditor can later compare it with the audit log to confirm
            that earlier entries were not changed or removed.{waiting && ` ${waiting.receipt}`}
          </p>
          {waiting && (
            <>
              <WaitingAuditLines words={waiting} lines={view.waiting ?? []} />
              <h3>Verified Entries</h3>
            </>
          )}
          {view.recent.length ? (
            <div className="audit-list">
              {view.recent.map(entry => (
                <article key={entry.entryHash}>
                  <div>
                    <strong>
                      #{entry.sequence} · {new Date(entry.timestampUtc).toLocaleString()}
                    </strong>
                    <small>{entry.actor}</small>
                  </div>
                  <p>{entry.action}</p>
                  <code>{entry.entryHash}</code>
                </article>
              ))}
            </div>
          ) : (
            <div className="empty">No audit entries have been recorded for this information system.</div>
          )}
          {view.entries > view.recent.length && (
            <p className="hint">
              Showing the newest {view.recent.length} of {view.entries} verified entries.
            </p>
          )}
        </>
      )}
    </>
  );
}

export function OperatorDirectoryModal({
  operators,
  loading,
  error
}: {
  operators: OperatorDirectoryEntry[];
  loading: boolean;
  error: string;
}) {
  return (
    <>
      <p className="eyebrow">User Administration</p>
      <h2>Operator Directory</h2>
      <p className="hint">
        Names and Windows IDs come from this system&apos;s verified audit log. This list cannot be edited.
      </p>
      {loading && <div className="empty">Verifying Operator Directory…</div>}
      {error && (
        <p className="restore-warning">
          <b>Operator Directory Failed:</b> {error}
        </p>
      )}
      {!loading && !error && (
        <>
          {operators.length ? (
            <div className="audit-list operator-directory-list">
              {operators.map(operator => (
                <article key={operator.windowsUser.toUpperCase()}>
                  <div>
                    <strong>{operator.fullName || 'Full Name Not Yet Registered'}</strong>
                    <code>{operator.windowsUser}</code>
                  </div>
                  <p>
                    First Seen: {new Date(operator.firstSeenUtc).toLocaleString()}
                    <br />
                    Last Seen: {new Date(operator.lastSeenUtc).toLocaleString()}
                  </p>
                  <small>
                    {operator.auditEntries.toLocaleString()} Verified Audit Entr
                    {operator.auditEntries === 1 ? 'y' : 'ies'}
                  </small>
                </article>
              ))}
            </div>
          ) : (
            <div className="empty">No operators have been recorded for this information system.</div>
          )}
          <p className="hint">
            A missing name is added the next time that operator opens this version of R.A.P.T.O.R. and enters a full
            name.
          </p>
        </>
      )}
    </>
  );
}
