/**
 * Which audit lines wait for Commit. A line about work that is only in the local copy waits there with the work, and
 * Commit writes it just before the records it explains (PortableWaitingAudit.cs). Every other line is written to the
 * audit log in the system folder at once, so a name that is not listed here is slower but never late: a session, a
 * Commit, a restore of a backup, an Outlook draft, an export, a report, an error, and all other file work.
 *
 * Add a name only when everything it says is in the local copy until Commit.
 */
export const actionsThatWait: ReadonlySet<string> = new Set([
  // Users.
  'EDIT USER INFORMATION',
  'MODIFY USER',
  'APPROVE COMPLIANCE EXCEPTION',
  'RECORD TRAINING COMPLETION',
  'REVOKE COMPLIANCE EXCEPTION',
  'ADD USER',
  'ADD USER WITH MISSING EVIDENCE OVERRIDE',
  'DELETE USER REQUEST',
  'DELETE USER COMPLETE',
  // The system record and its organizations.
  'EDIT SYSTEM',
  'CREATE ORGANIZATION FOLDER',
  // Approved filename patterns.
  'RECOGNITION ALIAS APPROVED',
  'RECOGNITION ALIAS EDITED',
  'RECOGNITION ALIAS REVOKED',
  // SAAR requests. SAAR DRAFT PREPARED is not one of them: the draft is already open in Outlook.
  'SAAR REQUEST STARTED',
  'SAAR REQUEST STARTED FROM RECEIVED SAAR',
  'SAAR REQUEST CLOSED',
  'SAAR REQUEST CANCELLED',
  'SAAR REQUEST IN PROGRESS USER',
  'SAAR COPY ADDED',
  'SAAR INGESTED ALREADY STORED',
  'SAAR INGESTED LINKED',
  // File moves that record changes queued, unless one was made in the system folder at once (movedAtOnce).
  'SESSION COMMIT FILE MOVES',
  'FULL RESCAN QUEUED FILE MOVES',
  // What Archive preflight queued or extracted into the local copy. Its lines about anything it did in the system
  // folder are given with atOnce (writePreflightAudits).
  'ARCHIVE PREFLIGHT',
  'UNACCEPTED FILE FORMAT',
  // A move back from the Archive that a Full Rescan queued, in the same way (writeRecoveryAudits).
  'RESTORE ACTIVE ASSOCIATED EVIDENCE',
  // Answers to moves that Commit left for review.
  'FILE MOVE REVIEW RETRY',
  'FILE MOVE REVIEW DISMISS',
  'UNARCHIVE REVIEW DISMISS',
  // The records name another version of a file; the file itself did not change.
  'SYNC RECORDED CHANGED VERSION'
]);

/** The name of an action is the text before its first colon. */
export const waitsForCommit = (action: string) => {
  const colon = action.indexOf(':');
  return colon > 0 && actionsThatWait.has(action.slice(0, colon).trim());
};
