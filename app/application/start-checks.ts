import type {StartCheckStage, StartChecks} from '../infrastructure/portable-contracts.ts';
import type {StorageHealth} from '../tracker-workflow-types.ts';

export type {StartChecks};

/** The title of the notice about a problem the start-up checks found. */
export const startChecksNoticeTitle = 'Start-up Check';

/** What the page has already shown: the last state it took over, and the finding whose notice it showed ('' for none). */
export type StartChecksShown = {state: StartChecks['state'] | ''; finding: string};
export const nothingShownYet: StartChecksShown = {state: '', finding: ''};

export type StartChecksUpdate = {
  /** For the next renewal. */
  shown: StartChecksShown;
  /** The new health line, or null to leave it as it is. */
  health: Pick<StorageHealth, 'status' | 'message' | 'lastBackup'> | null;
  /** For replaceNotice: the notice to show, '' to close the one shown, undefined to change nothing. */
  notice: string | undefined;
};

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

const notFinished = (reason: string) =>
  `The start-up checks are not finished${reason}. Commit will run the missing checks before it copies records or ` +
  'documents to the system folder. Select Verify Storage to run the complete check now.';

function healthLine(
  checks: StartChecks,
  opened: {auditEntries: number} | null,
  before: StartChecksShown['state']
): StartChecksUpdate['health'] {
  const finding = startChecksFinding(checks);
  if (finding) return {status: 'error', message: finding};
  // A start that made the complete check has said so on the health line, and there is nothing to add.
  if (!opened) return null;
  if (checks.state === 'running')
    return {
      status: 'checking',
      message:
        `Full Access is open. The records checksum and ${opened.auditEntries} audit-log entries are in order. The ` +
        'checks of the records sections, the backup and the audit history are not finished yet. Commit waits for ' +
        'these checks.'
    };
  // Not 'checking', which would say that a check is running and switch the Verify Storage button off.
  if (checks.state === 'unread')
    return {
      status: 'error',
      message: notFinished(checks.stage ? `: ${stageWords[checks.stage]} could not be checked just now` : '')
    };
  if (checks.state === 'none') return {status: 'error', message: notFinished('')};
  // Told once: a later save, Commit or Verify writes its own health line. After a finding, the complete check that
  // cleared it has written one. Without a filename no backup was checked (the first records of a new system folder).
  if (before === 'passed' || before === 'failed' || !checks.filename) return null;
  return {
    status: 'healthy',
    lastBackup: checks.backup,
    message:
      `Records, backup ${checks.filename} and ${checks.auditEntries} audit-log entries checked.` +
      (checks.backupRecoveryWarning && ` ${checks.backupRecoveryWarning}`)
  };
}

/**
 * What one lease renewal's report of the start-up checks changes on the page. Call it after each renewal the launcher
 * answered, with `shown` from the call before.
 *
 * - opened: what a start that left checks to the background had checked, or null after a complete check. With null
 *   only a finding is shown.
 * - healthStatus: the health line's status now. While a save is running the line is left alone, and the result is
 *   shown at the next renewal.
 *
 * A finding's notice is shown once. The health line repeats it at every renewal, because another action may have
 * replaced it while the problem still stands. When the launcher no longer reports the finding, the notice is closed.
 */
export function startChecksUpdate(
  checks: StartChecks | null | undefined,
  shown: StartChecksShown,
  opened: {auditEntries: number} | null,
  healthStatus?: StorageHealth['status']
): StartChecksUpdate {
  if (!checks) return {shown, health: null, notice: undefined};
  const saving = healthStatus === 'saving',
    finding = checks.failure ? `${checks.failure.atUtc} ${checks.failure.stage} ${checks.failure.message}` : '';
  return {
    shown: {state: saving ? shown.state : checks.state, finding},
    health: saving ? null : healthLine(checks, opened, shown.state),
    notice: finding === shown.finding ? undefined : (startChecksFinding(checks) ?? '')
  };
}
