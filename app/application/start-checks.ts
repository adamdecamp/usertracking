import type {StartCheckStage, StartChecks} from '../infrastructure/portable-contracts.ts';
import type {StorageHealth} from '../tracker-workflow-types.ts';

export type {StartChecks};

/** The title of the notice about a problem the start-up checks found. */
export const startChecksNoticeTitle = 'Start-up Check';

/** A line about the start-up checks that stands while they have not passed. */
export type StartChecksLine = Required<Pick<StorageHealth, 'status' | 'message'>>;

const stageWords: Record<StartCheckStage, string> = {
  records: 'the records',
  audit: 'the audit log',
  backup: 'the backup'
};

const sentence = (text: string) => (/[.!?]$/.test(text) ? text : `${text}.`);

/**
 * The words for a confirmed problem, or null. Every request that changes records or documents in the system folder is
 * refused while it is remembered, apart from the complete check and the restores (LauncherPolicy.cs, StartChecksGated
 * and StartChecksExempt). Local saves are not. Only a complete check that passes clears it: Verify Storage, or the
 * next Full Access start.
 */
export function startChecksFinding(checks: StartChecks | null | undefined) {
  if (!checks?.failure) return null;
  return (
    `A check that finished after Full Access opened found a problem in the system folder: ` +
    `${sentence(checks.failure.message)} Your saves still go to the local copy on this computer. Commit Session and ` +
    'other changes to the records and documents in the system folder are refused, except a restore. Select Verify ' +
    'Storage to run the complete check again. If it fails, Log Off; your changes stay in the local copy. If the check ' +
    'also fails at the next Full Access start, R.A.P.T.O.R. opens Read-Only and shows the recovery choices.'
  );
}

/** What a fast start has checked, and what it left to the launcher's background run (QuickOpen in the launcher). */
export const startChecksRunning: StartChecksLine = {
  status: 'checking',
  message:
    "Full Access is open. The records file matches its checksum, and the audit-log entries added since this computer's " +
    'last check are in order. The checks of the records sections, the backup and the audit history are not finished ' +
    'yet. Commit waits for these checks.'
};

const notFinished = (reason: string): StartChecksLine => ({
  // Not 'checking', which would say that a check is running and switch the Verify Storage button off.
  status: 'error',
  message:
    `The start-up checks are not finished${reason}. Commit will run the missing checks before it copies records or ` +
    'documents to the system folder. Select Verify Storage to run the complete check now.'
});

/**
 * The line that stands after a lease renewal's report, or null when nothing is open. After a complete check
 * (deferred false) only a finding is said: that check has written its own health line.
 */
export function startChecksStanding(checks: StartChecks, deferred: boolean): StartChecksLine | null {
  const finding = startChecksFinding(checks);
  if (finding) return {status: 'error', message: finding};
  if (!deferred || checks.state === 'passed') return null;
  if (checks.state === 'running') return startChecksRunning;
  return notFinished(
    checks.state === 'unread' && checks.stage ? `: ${stageWords[checks.stage]} could not be checked just now` : ''
  );
}

/** The health line once the checks a fast start left open have passed. */
export const startChecksPassed = (checks: StartChecks) =>
  // Without a filename no backup was checked: the first records of a new system folder.
  checks.filename
    ? `Records, backup ${checks.filename} and ${checks.auditEntries} audit-log entries checked.` +
      (checks.backupRecoveryWarning && ` ${checks.backupRecoveryWarning}`)
    : 'The start-up checks are finished.';
