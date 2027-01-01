import {
  CommitJobUnreachableError,
  commitJobEnded,
  commitStatusReadLimit,
  completedCommitResponse,
  pollCommitJob,
  type CommitJobStatus
} from './background-commit.ts';
import type {LateCopiesHealth} from './storage-health.ts';
import type {PublishResponse} from '../infrastructure/portable-contracts.ts';
import {CommitCopiesRunningError, CommitInProgressError} from '../portable-request-utils.ts';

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
  /** Follows the words of Commit Complete, which also stay in Recent Activity, so it has to hold after the end too. */
  copiesPanelText =
    ' The backup and other copies are written after the records. Until they have finished, the storage status says so and another Commit has to wait.',
  copiesActionText =
    'The last Commit is still writing its backup and other copies to the system folder. You can keep editing. This action can start when they have finished.',
  copiesCommitText =
    'The last Commit is still writing its backup and other copies. Your new changes are kept on this computer. Select Commit Session again when the copies have finished.',
  copiesLogOffText =
    'Log Off: the last Commit is still writing its backup and other copies. Your new changes are committed after that. If you close this window sooner, they stay in the local copy on this computer.';
const laterChangesText = 'Changes made since then are saved on this computer and go with the next Commit.';

/** The systems whose copies a LateCopiesWatch follows now, for the windows that are not given the watch. */
const systemsWithCopies = new Set<string>();

/**
 * Asked before an action that records something first and only then asks the launcher for what has to wait, such as an
 * Outlook draft with its audit line and its entry in the user's record. The text to show, or '' when it can start.
 */
export const copiesWait = (systemId: string) => (systemsWithCopies.has(systemId) ? copiesActionText : '');
/** The same as an error, which reportOperationalError tells without an error report or an audit entry. */
export function refuseDuringCopies(systemId: string) {
  const text = copiesWait(systemId);
  if (text) throw new CommitCopiesRunningError(text);
}

/**
 * What the operator reads when the Commit has ended. final is undefined when the launcher cannot tell how. While the
 * page may edit, the launcher leaves the warnings about the copies out of the status, so those of released never hold
 * one. The backup is named only when the status has its time; the launcher does not tell of catalog copies it left to
 * the next save.
 */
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
    : {
        problem: false,
        lastBackup,
        message: `The Commit has finished.${lastBackup ? ' The backup is in the system folder.' : ''}${later}`
      };
}

type FollowedJob = {
  last: Promise<CommitJobStatus>;
  ended: Promise<void>;
  /** The status reads that failed in a row, and what is told when they reach commitStatusReadLimit. */
  reads: {failed: number; givenUp: Set<() => void>};
};
/** The heading of the notice about copies that were not written. */
export const copiesProblemTitle = 'Last Commit Needs Attention';

/** Follows the job of a system from the moment the page edits again until the job has ended. */
export class LateCopiesWatch {
  private readonly jobs = new Map<string, FollowedJob>();
  private readonly notice: (message: string, kind: 'warning' | 'error', title?: string) => void;

  /** notice shows one to the operator: an error stays until it is dismissed, a warning closes by itself. */
  constructor(notice: (message: string, kind: 'warning' | 'error', title?: string) => void) {
    this.notice = notice;
  }

  /** True while the copies of the last Commit are written, or wait to be tried again. */
  running(systemId: string) {
    return this.jobs.has(systemId);
  }

  /** Asked before an action that writes the system folder, or reads what is being written. True, with a notice, when it has to wait. */
  waits(systemId: string, text = copiesActionText) {
    const waits = this.running(systemId);
    if (waits) this.notice(text, 'warning');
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

  /**
   * Resolves when no copies are written any more, whatever became of them. It is what a final Commit waits for, so it
   * throws CommitJobUnreachableError once the launcher has not answered for as many reads in a row as a Commit allows.
   */
  async ended(systemId: string) {
    const job = this.jobs.get(systemId);
    if (!job) return;
    const {reads} = job;
    if (reads.failed >= commitStatusReadLimit) throw new CommitJobUnreachableError();
    await new Promise<void>((resolve, reject) => {
      const giveUp = () => reject(new CommitJobUnreachableError());
      reads.givenUp.add(giveUp);
      void job.ended.then(resolve);
    });
  }

  /**
   * The answer of a Commit that Log Off joined before it gave Full Access back: once the copies are written, the one the
   * ended job gives, with its warnings about them. It throws when the job did not complete, as without early editing.
   */
  async joined(systemId: string, result: PublishResponse): Promise<PublishResponse> {
    const job = this.jobs.get(systemId);
    if (!job) return result;
    await this.ended(systemId);
    return {...completedCommitResponse(await job.last), waitingAudit: result.waitingAudit};
  }

  /**
   * released: the status that gave Full Access back. The reads go on for as long as the launcher does not answer: it
   * holds the job, and the next answer tells how it stands. Only what waits for the end (ended) gives up. changes counts
   * the saves that changed records.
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
    const reads: FollowedJob['reads'] = {failed: 0, givenUp: new Set()},
      read = async () => {
        try {
          const status = await options.read();
          reads.failed = 0;
          return status;
        } catch (error) {
          reads.failed += 1;
          if (reads.failed === commitStatusReadLimit) {
            for (const giveUp of reads.givenUp) giveUp();
            reads.givenUp.clear();
          }
          throw error;
        }
      };
    const last = pollCommitJob(released.jobId, read, {
      delay: options.delay,
      maxFailedReads: Infinity,
      onStatus: status => {
        if (!commitJobEnded(status, released.jobId)) show(status);
      }
    });
    systemsWithCopies.add(systemId);
    this.jobs.set(systemId, {
      last,
      reads,
      ended: last
        .catch(() => undefined)
        .then(final => {
          this.jobs.delete(systemId);
          systemsWithCopies.delete(systemId);
          const end = copiesEndHealth(released, final, options.changes() !== changes);
          options.copiesEnded(systemId, end);
          if (end.problem) this.notice(end.message, 'error', copiesProblemTitle);
        })
    });
  }
}

/**
 * Log Off while a Commit of the system still runs, or writes its copies. hold keeps the launcher open until its
 * background job has the final Commit, or the caller calls what this returns: the launcher was told to close already.
 * While the copies are written, the records on the screen are saved once, since the automatic save may not have run yet
 * and ends with the session; then it waits. Before that (committing) nothing can be saved, and the final Commit waits for
 * the running one by itself. It throws when the launcher stopped answering while the copies were written (ended).
 */
export async function logOffAfterCopies(
  copies: LateCopiesWatch,
  systemId: string,
  request: {onHandedOff?: (() => void) | undefined},
  options: {
    committing: boolean;
    hold: () => Promise<() => void>;
    save: () => Promise<unknown>;
    say: (text: string) => void;
  }
): Promise<() => void> {
  if (!options.committing && !copies.running(systemId)) return () => undefined;
  // Asked now: when the copies begin later, the records of this render are older than the ones the page then loaded.
  const copying = copies.running(systemId);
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
  if (!copying) return done;
  try {
    await options.save();
    options.say(copiesLogOffText);
  } catch {
    // The final Commit saves the same records, or refuses them when another save changed the records since (save asks
    // that first). What the window says already does not promise that they are saved.
  }
  try {
    await copies.ended(systemId);
  } catch (error) {
    done();
    throw error;
  }
  return done;
}

/**
 * The audit line of a window that closes without a Commit. copiesRunning: the last Commit has not ended. A browser that
 * ends the page at once never sends it, with or without copies; the launcher gives Full Access up by itself then
 * (NotePageClosed in PortableCommitEarlyEditing.cs).
 */
export const closedWithoutCommitAudit = (copiesRunning: boolean, reason: string) =>
  copiesRunning
    ? `FULL ACCESS APPLICATION SHUTDOWN: the records of the last Commit are in the system folder and its remaining copies were still being written; changes made since stay in the local copy for the next Commit; reason ${reason}`
    : `FULL ACCESS APPLICATION SHUTDOWN: no Commit was started; local changes stay in the local copy for the next Commit; reason ${reason}`;
