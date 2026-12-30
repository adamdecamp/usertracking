import type {AuditViewResponse} from '../infrastructure/launcher-response-decoders.ts';

/**
 * What the Audit Log window says about the lines that wait on this computer (AddWaitingAudit in
 * PortableWaitingAuditShown.cs). Nothing when none waits, in browser mode, and from an older launcher.
 */
export type WaitingAuditWords = {
  title: string;
  /** Where the lines are and when they are written. */
  note: string;
  /** Added to the text about the receipt. */
  receipt: string;
  /** Set when more lines wait than the launcher sends. */
  more?: string;
};

// The end that the launcher gives a line of the operator's own work. A line about a file move has none.
const workTime = / \(done \d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ\)$/;
// AppendLeftWorkAudit (after a start) and AppendStartedWithWaitingAudit (a restore or reset) write only those lines.
const ownWorkNote =
  ' The time after “done” is when the work was done, in UTC. Lines with that time can be written sooner: after the next start with Full Access, when nothing else waits for Commit, or just before a restore or reset replaces uncommitted changes.';
const receipt = 'The receipt does not cover lines that are waiting for Commit.';

export function waitingAuditWords(
  view: Pick<AuditViewResponse, 'waitingCount' | 'waiting'>
): WaitingAuditWords | undefined {
  const {waitingCount: count, waiting = []} = view;
  if (!count) return undefined;
  if (count < 0)
    return {
      title: 'Waiting for Commit',
      note: 'R.A.P.T.O.R. could not read whether audit lines are waiting for Commit on this computer. To check again, close this window and open it again.',
      receipt
    };
  const number = count.toLocaleString();
  return {
    title: `Waiting for Commit (${number})`,
    note: `${
      count === 1
        ? 'This line is kept protected on this computer and may not be in the audit log yet. The next Commit from this computer writes it there.'
        : 'These lines are kept protected on this computer and may not be in the audit log yet. The next Commit from this computer writes them there.'
    }${waiting.some(line => workTime.test(line.action)) ? ownWorkNote : ''}`,
    receipt,
    ...(count > waiting.length ? {more: `Showing the newest ${waiting.length} of ${number} waiting lines.`} : {})
  };
}
