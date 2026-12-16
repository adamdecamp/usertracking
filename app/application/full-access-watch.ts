import type {FullAccessWatch} from '../infrastructure/portable-contracts.ts';

export type {FullAccessWatch};

/** What each loss reason means, in the words of the warning. */
export const fullAccessLossCause: Record<string, string> = {
  'taken-over': 'another Full Access session took over this information system',
  'fence-missing': 'the Full Access record in the system folder is missing',
  'lock-lost': "this computer's lock on the system folder was closed"
};

const clockTime = (when: Date) => when.toLocaleTimeString([], {hour: '2-digit', minute: '2-digit'});

/**
 * The warning to show while Full Access is lost, or null. Saves keep going to the local copy because they make no
 * system-folder check; Commit Session and every other change to the system folder are refused by the launcher's
 * fresh check until this computer holds Full Access again.
 */
export function fullAccessLostWarning(watch: FullAccessWatch | null | undefined, formatTime = clockTime) {
  if (watch?.state !== 'lost') return null;
  const when = new Date(watch.lostAtUtc ?? watch.checkedAtUtc),
    time = Number.isNaN(when.getTime()) ? 'an unknown time' : formatTime(when),
    cause = fullAccessLossCause[watch.reason ?? ''] ?? 'the Full Access check failed';
  return (
    `Full Access was lost at ${time}: ${cause}. Your saves still go to the local copy on this computer and are kept ` +
    'there. Commit Session and other changes to the system folder will be refused until this computer has Full ' +
    'Access again.'
  );
}
