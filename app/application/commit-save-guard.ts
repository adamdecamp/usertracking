import {PortableStorageBusyError} from '../portable-request-utils.ts';

/**
 * A save of records that a running Commit does not include. The automatic save tries it again by itself, as after any
 * answer that the storage is busy. The name stays 'Error', which errorDetail does not put before the message.
 */
export class SaveDuringCommitError extends PortableStorageBusyError {
  constructor() {
    super(
      'A Commit is running, so this change was not saved. When the Commit has finished, open the record again and make the change.'
    );
    this.name = 'Error';
  }
}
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
  private readonly saves = new Map<string, Set<Promise<boolean>>>();

  /** True while a Commit of the system runs: from its start until its records are loaded or it failed. */
  running(systemId: string) {
    return !!this.commits.get(systemId);
  }

  /** Follows a save that is not part of a Commit; a Commit that starts meanwhile waits for it. */
  async save<T extends {unchanged: boolean}>(systemId: string, saving: Promise<T>): Promise<T> {
    const saves = this.saves.get(systemId) ?? new Set<Promise<boolean>>(),
      changed = saving.then(
        result => !result.unchanged,
        () => false
      );
    this.saves.set(systemId, saves);
    saves.add(changed);
    try {
      return await saving;
    } finally {
      saves.delete(changed);
    }
  }

  /**
   * Runs a Commit. It does not start when a save that was under way changed the records to others than those it was
   * given (sameRecords false): it would publish without that change.
   */
  async commit<T>(systemId: string, sameRecords: () => Promise<boolean>, run: () => Promise<T>): Promise<T> {
    this.commits.set(systemId, (this.commits.get(systemId) ?? 0) + 1);
    try {
      const changed = await Promise.all([...(this.saves.get(systemId) ?? [])]);
      if (changed.includes(true) && !(await sameRecords())) throw new Error(savedBeforeCommitMessage);
      return await run();
    } finally {
      this.commits.set(systemId, (this.commits.get(systemId) ?? 1) - 1);
    }
  }
}
