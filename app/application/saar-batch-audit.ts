import type {SaarRequest} from '../domain/saar-requests.ts';
import type {SaarUserPatch} from './saar-in-progress-lifecycle.ts';

/**
 * How a SAAR batch saves. Each row is still saved locally on its own, so a later failure never loses an earlier row,
 * but its audit line is gathered instead of written: the audit log lives in the system folder, and one write per row
 * made a batch of 50 files wait on 50 network writes.
 */
export type SaarBatchSaves = {
  /**
   * Saves the whole request list locally, with the row's user change (a new person's In Progress record) when it has
   * one, and puts the row's audit line (as it will be written) into `deferred`.
   */
  save: (requests: SaarRequest[], audit: string, deferred: string[], patch?: SaarUserPatch) => Promise<void>;
  /** Writes the gathered audit lines to the audit log in one batch. */
  auditBatch: (lines: string[]) => Promise<void>;
};

/**
 * Gathered audit lines are written every this many saved rows, so a window that closes or crashes mid-batch leaves at
 * most this many saved rows without their audit line, while a batch of 50 still makes five audit writes instead of 50.
 */
export const saarAuditChunk = 10;

/**
 * Runs one batch with `apply` as its per-row save. The gathered audit lines are written every `saarAuditChunk` saved
 * rows and once more when the run finishes or stops on an error. If the window closes mid-batch, the rows saved since
 * the last write (at most `saarAuditChunk`) have no audit line; each entry carries the time it was written, not the
 * time its row was saved.
 */
export async function withSaarAuditBatch<T>(
  saves: SaarBatchSaves,
  run: (apply: (requests: SaarRequest[], audit: string, patch?: SaarUserPatch) => Promise<void>) => Promise<T>
): Promise<T> {
  const lines: string[] = [];
  // splice takes the lines out before the write starts, so a line is never written twice.
  const flush = async () => {
    if (lines.length) await saves.auditBatch(lines.splice(0));
  };
  try {
    return await run(async (requests, audit, patch) => {
      await saves.save(requests, audit, lines, patch);
      if (lines.length >= saarAuditChunk) await flush();
    });
  } finally {
    await flush();
  }
}
