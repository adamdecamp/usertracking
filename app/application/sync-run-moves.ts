import type {PendingSync, SyncNewUser} from '../tracker-workflow-types.ts';
import {CommitInProgressError, PortableStorageBusyError, SessionLeaseLostError} from '../portable-request-utils.ts';
import {evidenceMoveBatchSize, evidenceMoveOutcomes} from './evidence-move-batch.ts';
import {clearLastResult, savedReviewLabel, type LastResultsRequest, type SavedLastResults} from './last-results.ts';

/**
 * The file moves of a Full Rescan run and its Sync review (local-first PR 9d). A move the run queues for a recorded
 * file is held by the launcher while the saved review can still be applied, so a Commit leaves it waiting
 * (portable-launcher/PortableSyncRun.cs). The hold ends with the saved review: every place where the page drops a
 * review clears the saved copy, and a Sync does not start while an older one is still there. No run queues a move yet
 * (PR 9e), so `PendingSync.queuedMoves` is empty until then.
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
