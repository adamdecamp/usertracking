import {commitJobEnded, pollCommitJob, type CommitJobStatus} from './background-commit.ts';
import type {LateCopiesHealth} from './storage-health.ts';
import {CommitInProgressError} from '../portable-request-utils.ts';

/**
 * Editing while a background Commit writes its late copies (PortableCommitEarlyEditing.cs). Once the records and the
 * COMMIT line are in the system folder, the launcher gives Full Access back to the page that selected Commit Session
 * (`editing` of commit-status). The backup and the other copies follow while the operator works. What is saved
 * meanwhile goes to the local copy only and with the next Commit; whatever else writes the system folder waits for the
 * end. The launcher refuses it too, so these texts only say it before a window opens or a request is made.
 */
export const copiesRunningText =
    'The records are committed. You can keep working. The backup and other copies are still being written to the system folder.',
  copiesPausedText =
    'The records are committed. The backup and other copies could not be finished yet, and R.A.P.T.O.R. tries again on its own. You can keep editing; another Commit can start when they have finished.',
  /** Follows the words of Commit Complete. */
  copiesPanelText =
    ' The backup and other copies are still being written. Another Commit can start when they have finished.',
  copiesActionText =
    'The last Commit is still writing its backup and other copies to the system folder. You can keep editing. This action can start when they have finished.',
  copiesCommitText =
    'The last Commit is still writing its backup and other copies. Your new changes are kept on this computer. Select Commit Session again when the copies have finished.',
  copiesLogOffText =
    'Log Off: the last Commit is still writing its backup and other copies. Your new changes are committed after that. If you close this window sooner, they stay in the local copy on this computer.';
const copiesDoneText = 'The Commit has finished. The backup and other copies are in the system folder.',
  laterChangesText = 'Changes made since then are saved on this computer and go with the next Commit.';

/** What the operator reads when the Commit has ended. final is undefined when the launcher cannot tell how. */
export function copiesEndHealth(
  released: CommitJobStatus,
  final: CommitJobStatus | undefined,
  changed: boolean
): LateCopiesHealth {
  const later = changed ? ` ${laterChangesText}` : '',
    lastBackup = final?.summary.backup || undefined;
  if (final?.outcome !== 'completed')
    return {
      problem: true,
      lastBackup,
      message:
        `The records are committed, but R.A.P.T.O.R. could not confirm the backup and other copies. ${final?.error ?? ''}`.trim() +
        later
    };
  const warnings = final.warnings.filter(warning => !released.warnings.includes(warning));
  return warnings.length
    ? {problem: true, lastBackup, message: `The Commit has finished. ${warnings.join(' ')}${later}`}
    : {problem: false, lastBackup, message: copiesDoneText + later};
}

/** Follows the job of a system from the moment the page edits again until the job has ended. */
export class LateCopiesWatch {
  private readonly jobs = new Map<string, Promise<void>>();
  private readonly warn: (message: string) => void;

  /** warn shows a notice to the operator. */
  constructor(warn: (message: string) => void) {
    this.warn = warn;
  }

  /** True while the copies of the last Commit are written, or wait to be tried again. */
  running(systemId: string) {
    return this.jobs.has(systemId);
  }

  /** Asked before an action that writes the system folder, or reads what is being written. True, with a notice, when it has to wait. */
  waits(systemId: string, text = copiesActionText) {
    const waits = this.running(systemId);
    if (waits) this.warn(text);
    return waits;
  }

  /**
   * True when a renewal failed only because the Commit still runs: its run lost the lock file of the system folder, for
   * example in a sleep, and the next one takes it again and gives Full Access back.
   */
  holdsUp(systemId: string, error: unknown) {
    return error instanceof CommitInProgressError && this.running(systemId);
  }

  /** What Commit Complete adds while the copies still run. */
  note(systemId: string) {
    return this.running(systemId) ? copiesPanelText : '';
  }

  /** Resolves when no copies are written any more, whatever became of them. */
  async ended(systemId: string) {
    await this.jobs.get(systemId);
  }

  /**
   * released: the status that gave Full Access back. The reads go on for as long as the launcher does not answer: it
   * holds the job, and the next answer tells how it stands. changes counts the saves that changed records.
   */
  follow(
    systemId: string,
    released: CommitJobStatus,
    options: {
      read: () => Promise<CommitJobStatus>;
      delay: (ms: number) => Promise<void>;
      changes: () => number;
      copiesShown: (systemId: string, text: string) => void;
      copiesEnded: (systemId: string, end: LateCopiesHealth) => void;
    }
  ) {
    const changes = options.changes();
    let shown = '';
    const show = (status: CommitJobStatus) => {
      const text = status.outcome === 'paused' ? copiesPausedText : copiesRunningText;
      if (text !== shown) options.copiesShown(systemId, text);
      shown = text;
    };
    show(released);
    this.jobs.set(
      systemId,
      pollCommitJob(released.jobId, options.read, {
        delay: options.delay,
        maxFailedReads: Infinity,
        onStatus: status => {
          if (!commitJobEnded(status, released.jobId)) show(status);
        }
      })
        .catch(() => undefined)
        .then(final => {
          this.jobs.delete(systemId);
          const end = copiesEndHealth(released, final, options.changes() !== changes);
          options.copiesEnded(systemId, end);
          if (end.problem) this.warn(end.message);
        })
    );
  }
}

/**
 * Log Off while the copies are written. The records on the screen are saved once, since the automatic save may not have
 * run yet and ends with the session; then it waits. hold keeps the launcher open until its background job has the final
 * Commit, or the caller calls what this returns.
 */
export async function logOffAfterCopies(
  copies: LateCopiesWatch,
  systemId: string,
  request: {onHandedOff?: (() => void) | undefined},
  options: {hold: () => Promise<() => void>; save: () => Promise<unknown>; say: (text: string) => void}
): Promise<() => void> {
  if (!copies.running(systemId)) return () => undefined;
  let release: (() => void) | undefined = await options.hold();
  const done = () => {
      release?.();
      release = undefined;
    },
    handedOff = request.onHandedOff;
  request.onHandedOff = () => {
    done();
    handedOff?.();
  };
  try {
    await options.save();
    options.say(copiesLogOffText);
  } catch {
    // The final Commit saves the same records; what the window says already does not promise that they are saved.
  }
  await copies.ended(systemId);
  return done;
}

/** The audit line of a window that closes without a Commit. copiesRunning: the last Commit has not ended. */
export const closedWithoutCommitAudit = (copiesRunning: boolean, reason: string) =>
  copiesRunning
    ? `FULL ACCESS APPLICATION SHUTDOWN: the records of the last Commit are in the system folder and its remaining copies were still being written; changes made since stay in the local copy for the next Commit; reason ${reason}`
    : `FULL ACCESS APPLICATION SHUTDOWN: no Commit was started; local changes stay in the local copy for the next Commit; reason ${reason}`;
