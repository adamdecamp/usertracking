import type {SaarRequest} from '../domain/saar-requests.ts';

/**
 * How a SAAR batch saves. Each row is still saved locally on its own, so a later failure never loses an earlier row,
 * but its audit line is gathered instead of written: the audit log lives in the system folder, and one write per row
 * made a batch of 50 files wait on 50 network writes.
 */
export type SaarBatchSaves = {
  /** Saves the whole request list locally and puts the row's audit line (as it will be written) into `deferred`. */
  save: (requests: SaarRequest[], audit: string, deferred: string[]) => Promise<void>;
  /** Writes the gathered audit lines to the audit log in one batch. */
  auditBatch: (lines: string[]) => Promise<void>;
};

/**
 * Runs one batch with `apply` as its per-row save, then writes every gathered audit line in one batch. The lines are
 * written even when the run stops partway, so each row that was saved is audited.
 */
export async function withSaarAuditBatch<T>(
  saves: SaarBatchSaves,
  run: (apply: (requests: SaarRequest[], audit: string) => Promise<void>) => Promise<T>
): Promise<T> {
  const lines: string[] = [];
  try {
    return await run((requests, audit) => saves.save(requests, audit, lines));
  } finally {
    if (lines.length) await saves.auditBatch(lines);
  }
}
