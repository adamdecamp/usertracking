import type {StartCheckStage, StartChecks} from '../infrastructure/portable-contracts.ts';
import type {StorageHealth} from '../tracker-workflow-types.ts';

export type {StartChecks};

/** The title of the notice about a problem the start-up checks found. */
export const startChecksNoticeTitle = 'Start-up Check';

/**
 * A line about the start-up checks that stands while they have not passed. afterFullAccess is what stays true once Full
 * Access ended: nothing runs then, and Verify Storage and Commit are not offered.
 */
export type StartChecksLine = Required<Pick<StorageHealth, 'status' | 'message'>> & {afterFullAccess: string};

const stageWords: Record<StartCheckStage, string> = {
  records: 'the records',
  audit: 'the audit log',
  backup: 'the backup'
};

const sentence = (text: string) => (/[.!?]$/.test(text) ? text : `${text}.`);

/**
 * The words for a confirmed problem, or null. Every request that changes records or documents in the system folder at
 * once is refused while it is remembered, apart from the complete check and the restores (LauncherPolicy.cs,
 * StartChecksGated and StartChecksExempt). Local saves are not, nor is work that is left for Commit, such as a Sync
 * without Full Rescan. Only a complete check that passes clears it: Verify Storage, or the next Full Access start.
 */
export function startChecksFinding(checks: StartChecks | null | undefined) {
  if (!checks?.failure) return null;
  return (
    `A check that finished after Full Access opened found a problem in the system folder: ` +
    `${sentence(checks.failure.message)} Your saves still go to the local copy on this computer, and a normal Sync can ` +
    'still run. Commit Session, Full Rescan and any other action that changes records or documents in the system ' +
    'folder at once are refused, except a restore. Select Verify Storage to run the complete check again. If it fails, ' +
    'Log Off; your changes stay in the local copy. If the check also fails at the next Full Access start, ' +
    'R.A.P.T.O.R. opens Read-Only and shows the recovery choices.'
  );
}

// The launcher remembers a problem it found, so the next Full Access start makes the complete check
// (QuickStartRemembersNoProblem). After a fast start whose checks did not pass, the next start checks again too.
const findingAfterFullAccess = (failure: NonNullable<StartChecks['failure']>) =>
    `The last check found a problem in the system folder: ${sentence(failure.message)} The complete check runs again at ` +
    'the next Full Access start. If it fails, R.A.P.T.O.R. stays in Read-Only Access and shows the recovery choices.',
  unfinishedAfterFullAccess =
    'Full Access ended before the start-up checks were reported as finished. The system folder is checked again at the ' +
    'next Full Access start.';

/**
 * Why a Full Rescan may not start, or null when the checks have passed. It moves files in the system folder at once, so
 * the launcher refuses it until then; a Sync without Full Rescan leaves its moves for Commit. checks is undefined when
 * the launcher reported none.
 */
export function fullRescanRefusal(checks: StartChecks | undefined) {
  if (checks?.state === 'passed') return null;
  if (checks?.state === 'running')
    return 'Full Rescan starts after the start-up checks finish. A normal Sync can run now. Start Full Rescan again when the health line shows that the checks are finished.';
  return `Full Rescan cannot start because ${
    checks?.failure
      ? `a check found a problem in the system folder: ${sentence(checks.failure.message)}`
      : 'the start-up checks have not been confirmed as passed.'
  } A normal Sync can run now. Select Verify Storage to run the complete check; Full Rescan can start after it passes.`;
}

/** What a fast start has checked, and what it left to the launcher's background run (QuickOpen in the launcher). */
export const startChecksRunning: StartChecksLine = {
  status: 'checking',
  message:
    "Full Access is open. The records file matches its checksum, and the audit-log entries added since this computer's " +
    'last check are in order. The checks of the records sections, the backup and the audit history are not finished ' +
    'yet. Commit and Full Rescan wait for these checks.',
  afterFullAccess: unfinishedAfterFullAccess
};

const notFinished = (reason: string): StartChecksLine => ({
  // Not 'checking', which would say that a check is running and switch the Verify Storage button off.
  status: 'error',
  message:
    `The start-up checks are not finished${reason}. Commit will run the missing checks before it copies records or ` +
    'documents to the system folder. Full Rescan can start only after the checks pass. Select Verify Storage to run ' +
    'the complete check now.',
  afterFullAccess: unfinishedAfterFullAccess
});

/**
 * The line that stands after a lease renewal's report, or null when nothing is open. After a complete check
 * (deferred false) only a finding is said: that check has written its own health line.
 */
export function startChecksStanding(checks: StartChecks, deferred: boolean): StartChecksLine | null {
  const finding = startChecksFinding(checks);
  if (finding && checks.failure)
    return {status: 'error', message: finding, afterFullAccess: findingAfterFullAccess(checks.failure)};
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
