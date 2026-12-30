import type {PublishResponse, WorkspaceStatusResponse} from '../infrastructure/portable-contracts.ts';
import {waitingFilesText} from './commit-waiting.ts';

/**
 * What a Commit tells the operator: while it runs, on the status line, and when it ends. Audit lines kept on this
 * computer wait for Commit too (PortableWaitingAudit.cs), so a Commit can have only those to write, and one that
 * succeeded can leave some waiting (waitingAudit of the launcher's answer).
 */
export const auditLinesWaitText = 'Audit lines wait for the next Commit.';

const nothingLeftText = 'No record or document changes were left to commit.';

const plural = (count: number, one: string, many: string) => (count === 1 ? one : many);

/**
 * What this Commit has to do, before it starts. recordsSaved: the launcher has these exact records in its local copy.
 * auditOnly: only audit lines wait.
 */
export function commitWorkWords(
  status: Pick<
    WorkspaceStatusResponse,
    | 'dirty'
    | 'metadataCurrent'
    | 'evidenceWorkPending'
    | 'pendingEvidenceCount'
    | 'pendingFileCount'
    | 'pendingSaarCopyCount'
    | 'moveAuditPending'
  >,
  recordsSaved: boolean
): {preparing: string; committing: string; saving: string; auditOnly?: true} {
  if (status.evidenceWorkPending)
    return {
      preparing: `${status.pendingEvidenceCount} indexed evidence file${plural(status.pendingEvidenceCount, ' is', 's are')} pending or recovery work is required.`,
      committing: 'Copying and verifying pending evidence before committing the records.',
      saving: 'Committing pending evidence and record changes to the system folder…'
    };
  if (
    status.moveAuditPending &&
    !status.pendingFileCount &&
    recordsSaved &&
    status.dirty === false &&
    status.metadataCurrent
  )
    return {
      preparing: 'Only audit lines wait for Commit; evidence files are not processed.',
      committing: 'Writing the waiting audit lines to the audit log.',
      saving: 'Writing the waiting audit lines to the audit log…',
      auditOnly: true
    };
  return {
    preparing: status.pendingFileCount
      ? `Waiting in the local copy: ${waitingFilesText(status.pendingFileCount, status.pendingSaarCopyCount)}; evidence files are not processed.`
      : 'Only records changed; evidence files are not processed.',
    committing: 'Committing the changed records and backup without scanning evidence.',
    saving: 'Committing record changes to the system folder…'
  };
}

/** The answer of a Commit that the page ends itself, because nothing waits in the local copy. */
export function nothingToPublishResponse(
  status: Pick<WorkspaceStatusResponse, 'saved' | 'backup'>,
  stateHash: string
): PublishResponse {
  return {
    saved: status.saved,
    backup: status.backup,
    unchanged: true,
    noChanges: true,
    evidenceFastPath: true,
    stateHash,
    publishedFiles: 0,
    completedFiles: 0,
    completionErrors: [],
    compressedForPublication: 0,
    deferredLocalPdfs: 0,
    reusedFiles: 0,
    archivedConflicts: 0
  };
}

/** The status line after a foreground Commit. */
export function publishedMessage(result: PublishResponse): string {
  if (result.noChanges)
    return `${
      result.waitingAudit === 'waiting'
        ? auditLinesWaitText
        : result.waitingAudit === 'written'
          ? 'The waiting audit lines were written to the audit log.'
          : 'No changes to commit.'
    } Records and evidence files were not changed.`;
  if (result.evidenceFastPath)
    return result.unchanged && (result.publishedReports ?? 0) + (result.publishedErrorReports ?? 0)
      ? 'Waiting reports were copied to the system folder. No record or evidence changes needed committing.'
      : 'Record changes were committed. No evidence files needed processing.';
  const {
      publishedFiles = 0,
      completedFiles = 0,
      deferredLocalPdfs = 0,
      compressedForPublication = 0,
      reusedFiles = 0,
      archivedConflicts = 0
    } = result,
    warnings = result.completionErrors?.length ?? 0;
  return [
    'Session committed to the system folder.',
    `${publishedFiles} verified evidence file${plural(publishedFiles, '', 's')} copied to the system folder; ${completedFiles} local cop${plural(completedFiles, 'y was', 'ies were')} moved to Complete.`,
    compressedForPublication
      ? `${compressedForPublication} associated PDF${plural(compressedForPublication, ' was', 's were')} validated and zipped locally before upload.`
      : '',
    reusedFiles ? `${reusedFiles} existing shared ZIP${plural(reusedFiles, ' was', 's were')} reused.` : '',
    archivedConflicts
      ? `${archivedConflicts} routed or conflicting file cop${plural(archivedConflicts, 'y was', 'ies were')} preserved with a review filename.`
      : '',
    warnings
      ? `${warnings} local warning${plural(warnings, ' needs', 's need')} review. The Commit to the system folder succeeded.`
      : '',
    deferredLocalPdfs
      ? `${deferredLocalPdfs} unfinished local PDF${plural(deferredLocalPdfs, ' remains', 's remain')} available for Sync review.`
      : ''
  ]
    .filter(Boolean)
    .join(' ');
}

/** The status line after a background Commit. */
export function backgroundPublishedMessage(result: PublishResponse): string {
  if (!result.noChanges) return 'Session committed to the system folder in the background.';
  // A job that took over from one that stopped can find the records already committed, so no more is said.
  return result.waitingAudit ? publishedMessage(result) : nothingLeftText;
}

/** The change indicator after a Commit Session that succeeded. */
export function committedChanges(result: Pick<PublishResponse, 'saved' | 'waitingAudit'>) {
  const waiting = result.waitingAudit === 'waiting',
    state: 'pending' | 'clean' = waiting ? 'pending' : 'clean';
  return {
    state,
    databaseChangePending: false,
    pendingEvidenceCount: 0,
    lastCommittedAt: result.saved,
    ...(waiting ? {message: auditLinesWaitText} : {})
  };
}

/**
 * How a Commit Session that changed no records or documents ends. A background Commit (handedOff) ends only once every
 * waiting line is in the audit log; it has waitingAudit only when nothing but audit lines waited before it
 * (completedCommitResponse). warning: the launcher's reason, for lines that still wait.
 */
export function nothingCommittedWords(
  result: Pick<PublishResponse, 'waitingAudit'>,
  handedOff: boolean,
  warning: string
): {title: string; detail: string} {
  if (result.waitingAudit === 'waiting')
    return {
      title: 'Audit Lines Still Waiting',
      detail: `There were no record or document changes to commit. ${auditLinesWaitText}${warning}`
    };
  if (result.waitingAudit === 'written')
    return {
      title: 'Commit Complete',
      detail:
        'There were no record or document changes to commit. The waiting audit lines were written to the audit log.'
    };
  return {
    title: 'No Pending Changes',
    detail: handedOff
      ? `${nothingLeftText} Any audit lines that waited are in the audit log.`
      : 'There were no changes to commit. The system folder was not opened.'
  };
}
