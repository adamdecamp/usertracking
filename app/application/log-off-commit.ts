import {oneLineText} from '../error-utils.ts';
import {
  BackgroundCommitFailedError,
  CommitJobUnreachableError,
  type BackgroundCommitRequest
} from './background-commit.ts';

/**
 * Log Off's background Commit, in audit order. attempted once the LOG OFF line for it was written, started once the
 * launcher accepted commit-start, refused when the launcher marked commit-start as refused (the Commit then ran in the
 * foreground), failed when the job ended without completing, unreachable when the launcher stopped answering after it
 * took the Commit.
 */
export type LogOffHandOff = {
  attempted: boolean;
  started: boolean;
  refused: boolean;
  failed: boolean;
  unreachable: boolean;
};

/** Writes one audit line for the system being logged off (the page warns when the write fails). */
export type LogOffAudit = (line: string) => Promise<void>;

/** The request Log Off passes to the Commit, and the state its hooks record. */
export function logOffCommitRequest(
  audit: LogOffAudit,
  onHandedOff: () => void
): {handOff: LogOffHandOff; request: BackgroundCommitRequest} {
  const handOff: LogOffHandOff = {attempted: false, started: false, refused: false, failed: false, unreachable: false};
  return {
    handOff,
    request: {
      keepSession: false,
      // The LOG OFF line goes in before commit-start: while the job publishes, the launcher refuses audit writes.
      beforeHandOff: async () => {
        handOff.attempted = true;
        await audit(
          'FULL ACCESS OPERATOR LOG OFF: starting a background Commit of the local workspace on this computer, which releases the shared-folder lock when it finishes'
        );
      },
      // commit-start refused: no job took the Commit, so this Log Off publishes in the foreground instead.
      onRefused: async reason => {
        handOff.refused = true;
        await audit(
          `FULL ACCESS OPERATOR LOG OFF: the background Commit did not start (${oneLineText(reason)}); committing in the foreground`
        );
      },
      onHandedOff: () => {
        handOff.started = true;
        onHandedOff();
      }
    }
  };
}

/**
 * After the Commit returned. Background: the LOG OFF line went in before commit-start. When the job published something
 * it wrote the COMMIT line (with the publication warnings, "job <id>") before it released the lock, so nothing more is
 * written (the queued moves' warnings are in their SESSION COMMIT FILE MOVES lines). When its publish answered noChanges
 * it wrote no COMMIT line (or, after an interrupted earlier attempt, only one with unknown counts), so this writes the
 * line that says the Commit finished and the lock was released.
 * Foreground, including after a refusal: the usual LOG OFF line, then the lease is released.
 */
export async function finishLogOffCommit(
  handOff: LogOffHandOff,
  publication: {performed: boolean; auditSuffix: string; result: {noChanges?: boolean | undefined}},
  audit: LogOffAudit,
  releaseLease: () => Promise<unknown>
) {
  if (handOff.started) {
    if (publication.result.noChanges === true)
      await audit(
        `FULL ACCESS OPERATOR LOG OFF: background Commit found no changes to publish; shared-folder lock released${publication.auditSuffix}`
      );
    return;
  }
  await audit(
    publication.performed
      ? `FULL ACCESS OPERATOR LOG OFF: local workspace published, final shared backup completed, and shared-folder lock released${publication.auditSuffix}`
      : `FULL ACCESS OPERATOR LOG OFF: protected local status confirmed no pending database, evidence, or recovery changes; shared-folder lock released${publication.auditSuffix}`
  );
  await releaseLease();
}

/**
 * The Commit at Log Off failed. A commit-start that failed without a refusal (no answer, a busy queue, a lost lease, or
 * a failure whose job state the launcher could not report) gets the "did not start" line; after a refusal its own line
 * is already written, and the foreground publish failed like any other.
 */
export async function failLogOffCommit(handOff: LogOffHandOff, error: unknown, audit: LogOffAudit) {
  handOff.failed = handOff.started && error instanceof BackgroundCommitFailedError;
  handOff.unreachable = handOff.started && error instanceof CommitJobUnreachableError;
  if (handOff.attempted && !handOff.started && !handOff.refused)
    await audit(
      'FULL ACCESS OPERATOR LOG OFF: the background Commit did not start; local changes stay in the local copy'
    );
}
