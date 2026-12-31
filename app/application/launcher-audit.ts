import {withoutPathLengthFile} from '../error-utils.ts';
import {auditEntryParts} from './audit-entry.ts';
import {waitsForCommit} from './audit-timing.ts';
import {writeBatchesWithBusyRetry} from './keyed-serial-queue.ts';

/** What the launcher takes for one line that waits for Commit: it adds the time of the work and an identifier. */
export const waitingEntryLimit = 432;

const listeners = new Set<() => void>();
/** Calls listener after lines were given to the launcher to keep for Commit; returns the end of it. */
export function onAuditLinesKept(listener: () => void) {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

// A launcher that cannot keep lines refuses the whole request with these words and writes nothing.
const cannotKeepLines = (error: unknown) =>
  error instanceof Error && error.message.includes('The audit batch must be a JSON array.');

/**
 * Gives audit lines to the launcher: those that wait for Commit to be kept on this computer (it writes them to the log
 * at once when it cannot keep them), the others to be written to the audit log now. Both are tried, the waiting ones
 * first; the first failure is thrown.
 */
export async function writeLauncherAudits(input: {
  actions: readonly string[];
  /** False when no line may wait: Read-Only, a system other than the session's own, or work the share already has. */
  mayWait: boolean;
  /** When the work was done, taken before any queue. */
  atUtc: string;
  post: (body: string[] | {atCommit: string[]; atUtc: string}) => Promise<unknown>;
  waitForIdle: () => Promise<void>;
  isBusy: (error: unknown) => boolean;
}) {
  const waiting: string[] = [],
    now: string[] = [],
    failures: unknown[] = [];
  for (const action of input.actions.map(withoutPathLengthFile))
    if (input.mayWait && waitsForCommit(action)) waiting.push(...auditEntryParts(action, waitingEntryLimit));
    else now.push(...auditEntryParts(action));
  const send = async (lines: string[], size: number, post: (batch: string[]) => Promise<unknown>) => {
    try {
      await writeBatchesWithBusyRetry(lines, size, post, input.waitForIdle, input.isBusy);
    } catch (error) {
      failures.push(error);
    }
  };
  await send(waiting, 2000, async batch => {
    try {
      await input.post({atCommit: batch, atUtc: input.atUtc});
    } catch (error) {
      if (!cannotKeepLines(error)) throw error;
      await input.post(batch);
    }
  });
  if (waiting.length) for (const listener of listeners) listener();
  await send(now, 10000, input.post);
  if (failures.length) throw failures[0];
}
