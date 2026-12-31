import {PortableStorageBusyError} from '../portable-request-utils.ts';

/**
 * A save of records that a running Commit does not include. The automatic save tries it again by itself, as after any
 * answer that the storage is busy. The name stays 'Error', which errorDetail does not put before the message.
 */
export class SaveDuringCommitError extends PortableStorageBusyError {
  /**
   * stored: the documents of the change that are in the local copy already, where the Commit can find them. They come
   * last in the message, because a long message is cut at its end.
   */
  constructor(stored: readonly string[] = [], again = 'open the record again and make the change') {
    super(
      stored.length
        ? `A Commit is running, so this change was not saved. Documents already stored can reach the system folder with the Commit. When it has finished, ${again} with the same documents. Stored: ${stored.join('; ')}`
        : `A Commit is running, so this change was not saved. When the Commit has finished, ${again}.`
    );
    this.name = 'Error';
  }
}
/** Says in the refusal of a save which documents were stored for it before; any other error stays as it is. */
export const refusalAfterStoring = (error: unknown, stored: readonly {filename: string}[], again?: string) =>
  error instanceof SaveDuringCommitError
    ? new SaveDuringCommitError(
        stored.map(item => item.filename),
        again
      )
    : error;
/** Shown when an earlier save ended after the Commit had taken the records. */
export const savedBeforeCommitMessage =
  'A change was saved while the Commit was starting, so the Commit did not start. The change is kept in the local copy. Commit again to include it.';

/**
 * Keeps saves of records and Commits of the same system apart. A Commit publishes the records as they were when it was
 * selected and then loads the published ones, so a record saved in between would be lost, although its audit line is
 * written to the log with that Commit.
 */
export class CommitSaveGuard {
  private readonly commits = new Map<string, number>();
  private readonly saves = new Map<string, Set<Promise<void>>>();
  private savedChanges = 0;

  /**
   * Counts the saves that changed records. The page reads it when it renders, so it belongs to the records on the screen,
   * and gives it to a Commit of those records.
   */
  changes() {
    return this.savedChanges;
  }

  /** True while a Commit of the system runs: from its start until its records are loaded or it failed. */
  running(systemId: string) {
    return !!this.commits.get(systemId);
  }

  /** Called before a document of a change is stored: the record could not be saved, and the Commit could take the file. */
  refuseWhileRunning(systemId: string) {
    if (this.running(systemId)) throw new SaveDuringCommitError();
  }

  /** Follows a save that is not part of a Commit; a Commit that starts meanwhile waits for it. */
  async save<T extends {unchanged: boolean}>(systemId: string, saving: Promise<T>): Promise<T> {
    const saves = this.saves.get(systemId) ?? new Set<Promise<void>>(),
      ended = saving.then(
        result => {
          if (!result.unchanged) this.savedChanges++;
        },
        () => undefined
      );
    this.saves.set(systemId, saves);
    saves.add(ended);
    try {
      return await saving;
    } finally {
      saves.delete(ended);
    }
  }

  /**
   * Runs a Commit of the records that were on the screen when changes() was known. It does not start when a save since
   * then changed the records to others than those it was given (sameRecords false): it would publish without that
   * change. Such a save can still be under way or have ended already, for example while Log Off told the launcher.
   */
  async commit<T>(
    systemId: string,
    known: number,
    sameRecords: () => Promise<boolean>,
    run: () => Promise<T>
  ): Promise<T> {
    this.commits.set(systemId, (this.commits.get(systemId) ?? 0) + 1);
    try {
      await Promise.all([...(this.saves.get(systemId) ?? [])]);
      if (this.savedChanges !== known && !(await sameRecords())) throw new Error(savedBeforeCommitMessage);
      return await run();
    } finally {
      this.commits.set(systemId, (this.commits.get(systemId) ?? 1) - 1);
    }
  }
}
