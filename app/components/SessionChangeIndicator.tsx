export type SessionChangeSummary = {
  state: 'checking' | 'clean' | 'pending' | 'committing' | 'attention' | 'unavailable';
  databaseChangePending?: boolean | undefined;
  pendingEvidenceCount?: number | undefined;
  /** Reports and error reports in the local copy that the next Session Commit copies to the system folder. */
  pendingFileCount?: number | undefined;
  interruptedRecovery?: boolean | undefined;
  lastCommittedAt?: string | undefined;
  message?: string | undefined;
};

export function SessionChangeIndicator({summary}: {summary: SessionChangeSummary}) {
  const label =
    summary.state === 'clean'
      ? 'No Local Changes'
      : summary.state === 'pending'
        ? 'Changes Pending Commit'
        : summary.state === 'committing'
          ? 'Commit in Progress'
          : summary.state === 'attention'
            ? 'Commit Recovery Needed'
            : summary.state === 'checking'
              ? 'Checking Local Changes'
              : 'Commit Status Unavailable';
  const detail =
    summary.message ??
    (summary.state === 'pending'
      ? `${summary.databaseChangePending ? 'Record changes pending' : 'Records unchanged'} · ${summary.pendingEvidenceCount ?? 0} document${summary.pendingEvidenceCount === 1 ? '' : 's'} pending${summary.pendingFileCount ? ` · ${summary.pendingFileCount} report${summary.pendingFileCount === 1 ? '' : 's'} waiting` : ''}`
      : summary.state === 'clean' && summary.lastCommittedAt
        ? `Committed ${new Date(summary.lastCommittedAt).toLocaleString()}`
        : '');
  return (
    <div className={`session-change-indicator ${summary.state}`} role="status">
      <span />
      <div>
        <strong>{label}</strong>
        {detail && <small>{detail}</small>}
      </div>
    </div>
  );
}
