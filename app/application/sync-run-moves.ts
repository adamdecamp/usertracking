import type {Artifact} from '../domain/tracker-models.ts';
import type {CollisionStage, PendingSync, ScanRejection, SyncNewUser} from '../tracker-workflow-types.ts';
import {CommitInProgressError, PortableStorageBusyError, SessionLeaseLostError} from '../portable-request-utils.ts';
import {evidenceMoveBatchSize, evidenceMoveOutcomes} from './evidence-move-batch.ts';
import {isOwnRecordAt} from './move-review.ts';
import {clearLastResult, savedReviewLabel, type LastResultsRequest, type SavedLastResults} from './last-results.ts';

/**
 * The file moves of a Full Rescan run and its Sync review (local-first PR 9d and 9e). The run's moves wait for Commit.
 * One of a recorded file is held by the launcher while the saved review can still be applied, so a Commit leaves it waiting
 * (portable-launcher/PortableSyncRun.cs). The hold ends with the saved review: every place where the page drops a
 * review clears the saved copy, and a Sync does not start while an older one is still there.
 */

/** A Sync does not start with this: a new run's moves could be held by the older review. */
export const syncReviewNotClearedMessage = 'The saved Sync review could not be cleared. Try again.';

/**
 * The error a Sync stops with when that clear failed. A lost lease keeps its own error, which blocks the session until
 * the operator reconnects, and a busy launcher or a running Commit says what to wait for.
 */
export const syncReviewNotCleared = (cause: unknown) =>
  cause instanceof SessionLeaseLostError ||
  cause instanceof CommitInProgressError ||
  cause instanceof PortableStorageBusyError
    ? cause
    : new Error(syncReviewNotClearedMessage, {cause});

/** A Commit cancels the file moves of a review that was not saved. */
export const reviewNotSavedMessage =
  'The Full Rescan review was not saved on this computer, so apply it before you Commit or close this window.';

/** Apply refused the review: something it was about to record has neither a waiting move nor a file behind it. */
export const queuedMoveGoneMessage =
  'A file move this review relied on is no longer waiting. The review was discarded without changing anything. Run Sync again to review current evidence.';

const pathKey = (path: string) => path.replaceAll('\\', '/').toLowerCase();

/**
 * The paths Apply is about to record that the review got from the answer of a queued move: those in its user records,
 * of the approved candidates, of the users it adds and of the collisions the operator decided.
 */
export function recordedQueuedPaths(
  review: Pick<PendingSync, 'queuedMoves' | 'users' | 'candidates' | 'collisionCandidates'>,
  approvedIds: ReadonlySet<string>,
  added: readonly SyncNewUser[],
  decided: Pick<ReadonlyMap<string, unknown>, 'has'>
): string[] {
  if (!review.queuedMoves?.length) return [];
  const recorded = new Set(
    [
      ...[...review.users, ...added.map(item => item.record)].flatMap(user => user.artifacts.map(item => item.path)),
      ...review.candidates.filter(item => approvedIds.has(item.id)).map(item => item.path),
      ...review.collisionCandidates
        .filter(item => decided.has(item.id))
        .flatMap(item => [item.incoming.path, item.existing.path])
    ].flatMap(path => (path ? [pathKey(path)] : []))
  );
  return [...new Map(review.queuedMoves.map(path => [pathKey(path), path])).entries()]
    .filter(([key]) => recorded.has(key))
    .map(([, path]) => path);
}

/**
 * Asks the launcher whether each path has a waiting move or a file behind it (confirm-move, an item of the evidence
 * batch that changes nothing). Throws when one could not be checked.
 */
export async function queuedMovesStand(request: LastResultsRequest | undefined, paths: readonly string[]) {
  for (let start = 0; request && start < paths.length; start += evidenceMoveBatchSize) {
    const batch = paths.slice(start, start + evidenceMoveBatchSize),
      response = await request('evidence-batch', {
        method: 'POST',
        headers: {'Content-Type': 'application/json'},
        body: JSON.stringify(batch.map(path => ({action: 'confirm-move', path})))
      });
    for (const outcome of evidenceMoveOutcomes(
      await response.json(),
      batch.length,
      (value: {confirmed?: unknown}) => value.confirmed === true
    )) {
      if (!outcome.ok) throw outcome.error;
      if (!outcome.value) return false;
    }
  }
  return true;
}

/**
 * A saved Sync review that no longer matches the records can never be applied, and its run's moves must not stay held
 * by it, so its saved copy is cleared and it is no longer listed. One that cannot be cleared now stays listed for its
 * summary, and is tried again the next time the saved results are read.
 */
export async function withoutStaleSyncReview(
  request: LastResultsRequest,
  saved: SavedLastResults
): Promise<{saved: SavedLastResults; notice: string}> {
  if (!saved.sync) return {saved, notice: ''};
  try {
    await clearLastResult(request, 'sync');
  } catch {
    return {saved, notice: ''};
  }
  return {
    saved: {...saved, sync: null},
    notice: `The saved ${savedReviewLabel(saved.sync)} was discarded because records changed after it was saved. Run Sync again to review current evidence.`
  };
}

/** What a finished Commit says of the moves it left waiting for the open review; empty when there are none. */
export const heldMovesNote = (count = 0) =>
  count > 0 ? ` ${count} file move${count === 1 ? ' waits' : 's wait'} for the open Sync review.` : '';

/**
 * A Sync that ends early: what becomes of the moves it queued. The launcher may finish a batch the page left. A Full
 * Rescan that starts before a Commit cancels those whose files the records still name at the old place, and the moves
 * back from the Archive that no record follows, in the folders it covers (the settle step, local-first PR 9f and 9h).
 */
export const queuedMovesStopNote =
  ' File moves already queued are cancelled or applied at the next Commit, or cancelled before that by a Full Rescan that covers their folder.';

/**
 * What a Sync that ends early says of the saved records. recorded: a Full Rescan with the launcher first ran the file
 * moves that record changes had queued and saved the records that gave (local-first PR 9f), so the records were saved
 * once before the scan. refused: the start-up checks have not passed, so the launcher did not take the Sync; nothing
 * failed, and refusedPhase is its title.
 */
export const syncEndedEarly = (recorded: boolean) =>
  recorded
    ? {
        stopped:
          'Sync was stopped. Recording queued file moves ran first and saved the records. No scan results were applied.',
        paused:
          'Sync paused because Full Access was lost. Recording queued file moves ran first and saved the records. After that the saved records were not replaced.',
        failed:
          'Sync failed. Recording queued file moves ran first and saved the records. After that the saved records were not replaced.',
        refusedPhase: 'Sync stopped',
        refused:
          'Sync stopped. Recording queued file moves ran first and saved the records. No scan results were applied.'
      }
    : {
        stopped: 'Sync was stopped. No scan results or record changes were applied.',
        paused: 'Sync paused because Full Access was lost. The saved records were not replaced.',
        failed: 'Sync failed. The saved records were not replaced.',
        refusedPhase: 'Sync not started',
        refused: 'Sync not started. No scan results or record changes were applied.'
      };

/**
 * A Full Rescan goes on when a queued request could not be run: the request stays in the system's queue, and the next
 * Commit or Full Rescan runs it again. Empty when none stayed.
 */
export function queuedMovesKeptWarning(
  systems: readonly {id: string; pendingEvidenceMoves?: readonly unknown[] | undefined}[],
  systemId: string
) {
  const count = systems.find(item => item.id === systemId)?.pendingEvidenceMoves?.length ?? 0;
  return count
    ? `${count} queued file move request${count === 1 ? '' : 's'} could not be recorded and stay${count === 1 ? 's' : ''} queued for the next Commit or Full Rescan. This Full Rescan continues.`
    : '';
}

/**
 * No Sync starts while a Commit runs: before the run's review is saved nothing holds its moves, so that Commit would
 * cancel them. A Commit does not start while a Sync runs (`commitSession`).
 */
export const syncBusyMessage = 'Wait for the current Commit or record change to finish, then start Sync.';

/**
 * Apply kept the incoming file: its place is free only once a Commit has archived the other one. In the organize step
 * the kept file has the shared name already and only its folder differs, which the Document Renamer does not change.
 */
export const keptAfterCommitMessage = (stage: CollisionStage) =>
  stage === 'Document-Type Organization'
    ? 'The other file is archived at Commit. The file you kept stays in its current folder until then; the next Full Rescan after that Commit puts it into its document-type folder.'
    : 'The other file is archived at Commit. The file you kept has its current name until then; the next Full Rescan or the Document Renamer after that Commit gives it the shared name.';

/** The reason listed for a file that wants a name which a move of the same run frees at Commit. */
const nameFreeAfterCommitMessage = (stage: CollisionStage, name: string) =>
  `Another file has the name ${name} until the next Commit moves it, so this file was left unchanged. After that Commit, the next Full Rescan ${
    stage === 'Document-Type Organization'
      ? 'can move this file into its document-type folder.'
      : 'or the Document Renamer can give this file the name.'
  }`;

/** atCommit: the launcher leaves a move on the system folder for Commit; a folder mapped in the browser has none. */
export const organizingEvidenceDetail = (atCommit: boolean) =>
  `${
    atCommit
      ? 'Accepted evidence goes into its document-type folder; a file on the system folder moves at Commit.'
      : 'Moving accepted evidence into document-type folders.'
  } Corrected files that pass every rule lose the REWORK marker.`;

type MoveResult = {
  path: string;
  collisionPath?: string | undefined;
  queued?: boolean | undefined;
  cancelled?: boolean | undefined;
  hashes?: string[] | undefined;
};

/**
 * The records follow a file whose move into its document-type folder waits for Commit: its name does not change, so the
 * review has no row for it, and a Commit cancels a move that the records do not follow. Only the path changes, and only
 * in the file's own records (by its hashes). A renamed file keeps its record: the review offers the new name. Returns
 * the same array when nothing changed.
 */
export function followOrganizedFile<T extends {artifacts: Artifact[]}>(users: T[], from: string, result: MoveResult) {
  if (!result.queued || result.collisionPath) return users;
  const own = (artifact: Artifact) => isOwnRecordAt(artifact, from, result.hashes);
  return users.some(user => user.artifacts.some(own))
    ? users.map(user =>
        user.artifacts.some(own)
          ? {
              ...user,
              artifacts: user.artifacts.map(artifact => (own(artifact) ? {...artifact, path: result.path} : artifact))
            }
          : user
      )
    : users;
}

/**
 * What a Sync's automatic steps did. `apply` gives a file its new path (`rename`) and keeps the path of a move that
 * waits for Commit, for `PendingSync.queuedMoves`. `audits` are the lines not written yet: each group of steps writes
 * them when it ends (`write`), and the Sync once more in the end, so a stop in between loses none. `archived` takes the
 * line of a flattened SAAR and, when its archive waits for Commit, the path it had. Such a file is counted once, also when
 * it was renamed before; Apply does not record it, so it is not in `PendingSync.queuedMoves`. `queued` takes the moves
 * that Archive recovery and Archive preflight queued before the scan: the record follows its file, and Apply checks it.
 *
 * The launcher answers with a collision for a name that a waiting move still has on the system folder. When the move is
 * one of this run, the two files will not share a name after the Commit, so there is nothing to decide: `waitsForName`
 * is true and `withWaitingNames` lists the file, in place of its earlier rows. A file that a later step of the run
 * takes out of the scan (`gone`: a flattened SAAR that was archived, at once or at Commit) was not left unchanged, so it
 * loses that row.
 */
export function syncRunMoves<Item extends {path: string}, Result extends MoveResult>(
  rename: (item: Item, result: Result) => void,
  append: (lines: string[], systemId: string) => Promise<void>
) {
  const queued = new Map<string, string>(),
    archives = new Set<string>(),
    leaving = new Set<string>(),
    waiting = new Map<string, ScanRejection>(),
    audits: string[] = [],
    recorded = new Set<string>(),
    // A name that a file got from an earlier move of the run was never on the system folder. The records may give one
    // from before the scan, though, and the launcher then keeps it for that file until the Commit.
    leaves = (path: string) => {
      if (!queued.has(pathKey(path)) || recorded.has(pathKey(path))) leaving.add(pathKey(path));
    };
  return {
    audits,
    queued: (moves: readonly {from: string; to: string}[]) => {
      for (const {from, to} of moves) {
        leaves(from);
        queued.set(pathKey(to), to);
        recorded.add(pathKey(to));
      }
    },
    apply: (item: Item, result: Result) => {
      if (!result.collisionPath) {
        if (result.queued && !result.cancelled) leaves(item.path);
        queued.delete(pathKey(item.path));
        leaving.delete(pathKey(result.path));
        if (result.queued && !result.cancelled) queued.set(pathKey(result.path), result.path);
      }
      rename(item, result);
    },
    archived: (line: string, waitingFrom?: string) => {
      audits.push(line);
      if (waitingFrom === undefined) return;
      leaves(waitingFrom);
      archives.add(pathKey(waitingFrom));
    },
    waitsForName: (stage: CollisionStage, incoming: {path: string; filename: string}, target: string) => {
      if (!leaving.has(pathKey(target))) return false;
      const nameOf = (path: string) => path.split(/[\\/]/).pop();
      waiting.set(pathKey(incoming.path), {
        filename: nameOf(incoming.path) ?? incoming.filename,
        path: incoming.path,
        reason: nameFreeAfterCommitMessage(stage, nameOf(target) ?? target)
      });
      return true;
    },
    gone: (paths: Iterable<string>) => {
      for (const path of paths) waiting.delete(pathKey(path));
    },
    withWaitingNames: (rejected: ScanRejection[]) =>
      waiting.size
        ? [...rejected.filter(item => !item.path || !waiting.has(pathKey(item.path))), ...waiting.values()]
        : rejected,
    write: async (systemId: string) => {
      const lines = audits.splice(0);
      if (lines.length) await append(lines, systemId);
    },
    /** `PendingSync.queuedMoves`, absent when no move waits. */
    review: () => (queued.size ? {queuedMoves: [...queued.values()]} : {}),
    summary: () => {
      const moves = new Set([...queued.keys(), ...archives]).size;
      return moves
        ? ` ${moves} file move${moves === 1 ? ' on the system folder waits' : 's on the system folder wait'} for Commit.`
        : '';
    }
  };
}
