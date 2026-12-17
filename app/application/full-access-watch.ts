import type {FullAccessWatch} from '../infrastructure/portable-contracts.ts';

export type {FullAccessWatch};

/** What each loss reason means, in the words of the warning. A missing record is not a loss (it reports unknown). */
export const fullAccessLossCause: Record<string, string> = {
  'taken-over': 'another Full Access session took over this information system',
  'lock-lost': "this computer's lock on the system folder was closed"
};

const clockTime = (when: Date) => when.toLocaleTimeString([], {hour: '2-digit', minute: '2-digit'});

/**
 * The warning to show while Full Access is lost, or null. Saves keep going to the local copy because they make no
 * system-folder check; Commit Session and every other change to the system folder are refused by the launcher's
 * fresh check. This page cannot take Full Access back, so the warning names the way out: Log Off keeps the changes in
 * the local copy (a refused Commit at Log Off leaves them there), and the next Full Access start on this computer
 * brings them forward onto the newest records before editing opens, stopping for review when the same record changed
 * in both places (PortableStorage.cs, MergeLocalWorkspaceDatabase).
 */
export function fullAccessLostWarning(watch: FullAccessWatch | null | undefined, formatTime = clockTime) {
  if (watch?.state !== 'lost') return null;
  const when = new Date(watch.lostAtUtc ?? watch.checkedAtUtc),
    time = Number.isNaN(when.getTime()) ? 'an unknown time' : formatTime(when),
    cause = fullAccessLossCause[watch.reason ?? ''] ?? 'the Full Access check failed';
  return (
    `Full Access was lost at ${time}: ${cause}. Your saves still go to the local copy on this computer, but Commit ` +
    'Session and other changes to the system folder will be refused. Log Off to end this session; your changes stay ' +
    'in the local copy. When Full Access is free, open this information system with Full Access again on this ' +
    'computer: R.A.P.T.O.R. brings your saved changes forward before editing opens and stops for review if the same ' +
    'record was changed in both places.'
  );
}
