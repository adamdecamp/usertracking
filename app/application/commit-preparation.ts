import type {SystemRecord, UserRecord} from '../domain/tracker-models.ts';
import type {StorageRoot} from '../tracker-workflow-types.ts';
import type * as EvidenceStorage from '../evidence-storage.ts';
import type {withStorageMutationTimeout} from '../system-storage.ts';
import type {editedUserEvidenceReconciliation} from './sync-user-match-application.ts';
import type {PublishResponse} from '../infrastructure/portable-contracts.ts';
import {insideArchiveTree} from '../document-renamer-utils.ts';
import {errorDetail, isMissingEvidenceError} from '../error-utils.ts';
import {stopsQueuedMoves} from '../portable-request-utils.ts';
import {commitWarningsAuditSuffix} from './system-commit-service.ts';
import {MoveAnswers} from './move-answers.ts';
import {runPendingEvidenceMoves, type PendingEvidenceOperations} from './pending-evidence-commit.ts';

/**
 * The step every publish of a system runs first (local-first PR 8h, BG-7): the file moves that record changes queued
 * (the v9 pendingEvidenceMoves) are worked out from the records and recorded through the launcher's move routes, the
 * resulting records are saved in the local copy, and those records are the ones published. page.tsx calls it from one
 * place, publishSystemWorkspace, so Commit Session, Log Off, the idle disconnect, shutdown, the switch to Read-Only,
 * a system folder change and the first map all publish a drained queue.
 *
 * With the launcher, the routes only record each move in the local copy; the copy on the system folder and the removal
 * of the old copy happen inside the Commit itself (PublishWorkspace, foreground or background job alike). It still runs
 * before commit-start, so a background job never starts while the page holds unrecorded user-scoped moves. A browser-
 * mapped folder has no launcher, and its moves are made on the folder at once, as before.
 */

/** The phase the Commit panel shows while the queued moves are recorded. */
export const queuedMovesPhase = 'Recording queued file moves';

/** The storage operations the queued moves use; page.tsx passes the real ones. */
export type QueuedMoveStorage = Pick<
  typeof EvidenceStorage,
  | 'archiveArtifactsBatch'
  | 'artifactEvidenceReference'
  | 'archiveEvidence'
  | 'relabelUserArtifacts'
  | 'restoreDisabledSaarForReactivation'
  | 'archiveAllUserEvidence'
  | 'locateEvidenceForCheck'
> & {
  withStorageMutationTimeout: typeof withStorageMutationTimeout;
  editedUserEvidenceReconciliation: typeof editedUserEvidenceReconciliation;
};

/** The runner's operations for one mapped folder. */
export function queuedMoveOperations(
  root: StorageRoot,
  storage: QueuedMoveStorage,
  actor: string,
  onProgress?: (done: number, total: number, label: string) => void
): PendingEvidenceOperations {
  const answers = new MoveAnswers();
  return {
    archiveMany: (owner, artifacts) => storage.archiveArtifactsBatch(root, owner, artifacts, answers),
    archive: async (owner, artifact) => {
      // The cast stays: artifactEvidenceReference types its user as UserRecord but reads only last, first and
      // organization, which every owner has; its parameter type belongs to evidence-storage.ts.
      const located = await storage.artifactEvidenceReference(root, owner as UserRecord, artifact);
      return storage.withStorageMutationTimeout(`Archiving ${artifact.filename}`, signal =>
        storage.archiveEvidence(
          root,
          {
            id: `commit:${owner.id}:${located.path}`,
            userId: owner.id,
            kind: artifact.kind,
            filename: artifact.filename,
            path: located.path,
            currentFilename: artifact.filename,
            sha256: artifact.sha256,
            ref: located.ref
          },
          signal,
          false,
          answers
        )
      );
    },
    relabel: async user => {
      const relabeled = await storage.relabelUserArtifacts(root, user, user, undefined, answers),
        {issueDetails, reconciledRecord} = storage.editedUserEvidenceReconciliation(
          user,
          user.artifacts,
          relabeled.moves,
          relabeled.issues,
          actor
        );
      return {user: reconciledRecord, issues: relabeled.issues.length, detail: issueDetails};
    },
    restoreSaar: user => storage.restoreDisabledSaarForReactivation(root, user, answers),
    // The cast stays: archiveAllUserEvidence types its user as UserRecord but reads only the DeletedUserEvidence
    // fields (id, names, organization, disabled, artifacts); its parameter type belongs to evidence-storage.ts.
    archiveDeletedUser: (user, systemUsers) =>
      storage.archiveAllUserEvidence(
        root,
        user as UserRecord,
        systemUsers,
        storage.locateEvidenceForCheck,
        undefined,
        answers
      ),
    movedAtOnce: () => answers.movedAtOnce,
    isArchived: insideArchiveTree,
    isMissing: isMissingEvidenceError,
    isFatal: stopsQueuedMoves,
    describe: error => errorDetail(error, 'The file could not be moved.'),
    actor,
    onProgress
  };
}

export type QueuedMovesResult = {systems: SystemRecord[]; users: UserRecord[]; warnings: string[]};

/**
 * Runs the queued moves of systemId, saves the result in the local copy (save), then writes one audit batch (audit),
 * and returns the records to publish. With nothing queued it returns the records as given and saves nothing. A fatal
 * error (a lost lease, or a refusal because of the start-up checks) stops before anything is saved or published, so
 * the whole queue is kept; a file the route finds missing is reported and its request dropped; any other problem keeps
 * the request in the queue. fullRescan: a Full Rescan runs the queue, not a Commit (runPendingEvidenceMoves).
 */
export async function drainQueuedEvidenceMoves(input: {
  systemId: string;
  systems: SystemRecord[];
  users: UserRecord[];
  operations: () => PendingEvidenceOperations;
  save: (systems: SystemRecord[], users: UserRecord[]) => Promise<void>;
  /** movedAtOnce: a file can have been moved in the system folder already, so the lines cannot wait for the Commit. */
  audit: (lines: string[], movedAtOnce: boolean) => Promise<void>;
  fullRescan?: boolean | undefined;
}): Promise<QueuedMovesResult> {
  const system = input.systems.find(item => item.id === input.systemId);
  if (!system?.pendingEvidenceMoves?.length) return {systems: input.systems, users: input.users, warnings: []};
  const result = await runPendingEvidenceMoves(system, input.users, input.operations(), input.fullRescan),
    systems = input.systems.map(item => (item.id === input.systemId ? result.system : item));
  await input.save(systems, result.users);
  if (result.audit.length) await input.audit(result.audit, result.movedAtOnce);
  return {systems, users: result.users, warnings: result.warnings};
}

/** A publish result with the warnings of the queued moves it ran first (for the COMMIT and shutdown audit lines). */
export type PreparedPublishResponse = PublishResponse & {moveWarnings?: string[] | undefined};

export const withMoveWarnings = (result: PublishResponse, warnings: string[]): PreparedPublishResponse =>
  warnings.length ? {...result, moveWarnings: warnings} : result;

/**
 * What a publish that has no Commit line of its own (the switch to Read-Only, a system folder change, the first map)
 * tells about its warnings: the queued moves' warnings and the Commit's local warnings. auditSuffix is added to the
 * path's audit line in the form of the Commit line; message ends the text the user sees. Both are empty without any.
 * lineLength: the length of that audit line, for one that can be long (commitWarningsAuditSuffix).
 */
export function publishWarnings(result: PreparedPublishResponse, lineLength?: number) {
  const moves = result.moveWarnings ?? [],
    errors = result.completionErrors ?? [],
    count = moves.length + errors.length,
    details = [...moves, ...errors].slice(0, 3).join(' | ');
  return {
    count,
    auditSuffix: commitWarningsAuditSuffix(moves, errors, result.commitTimes, lineLength),
    message: count ? ` ${count} warning${count === 1 ? ' needs' : 's need'} review: ${details}` : ''
  };
}
