import type {Artifact} from '../domain/tracker-models.ts';
import {errorAuditAction, errorDetail} from '../error-utils.ts';
import {atCommitCheck, atCommitSuffix, isOwnRecordAt, retargetArtifactPaths, retargetInSystem} from './move-review.ts';

/**
 * The Document Renamer's renames of PDFs on the system folder, which the launcher leaves for the next Commit (queued).
 * Commit applies the rename of a PDF a record named only while a record names the new path, so it is kept only once the
 * records follow it. The rename of a loose PDF no record was known to name (unrecorded) needs no record and is kept.
 * When the records could not be saved, every queued rename is undone at once (renamed back on the launcher), and so is
 * one of a PDF the current records dropped since the last Commit: the PDF keeps its name and no audit line or message
 * says it was renamed.
 */
export type QueuedRename = {
  from: string;
  to: string;
  cancelled?: boolean | undefined;
  unrecorded?: boolean | undefined;
  /** The Document's hashes, from the launcher's answer: a record with another hash at the old path stays as it is. */
  hashes?: string[] | undefined;
};
type RecordMove = Pick<QueuedRename, 'from' | 'to' | 'hashes'>;

const sameMovePath = (left: string | undefined, right: string) =>
  (left ?? '').replaceAll('\\', '/').toLowerCase() === right.replaceAll('\\', '/').toLowerCase();

/**
 * Points the Document's records in one system at each queued rename whose old path they name. Returns the renames the
 * records now follow (a repeat of a waiting rename the records already follow included), and the users (the same array
 * when nothing changed, so nothing needs saving).
 */
export function retargetQueuedRenames<T extends {systemId: string; artifacts: Artifact[]}>(
  users: T[],
  systemId: string,
  moves: readonly RecordMove[]
) {
  const own = users.filter(user => user.systemId === systemId),
    recorded = (path: string, {hashes}: RecordMove) =>
      own.some(user => user.artifacts.some(item => isOwnRecordAt(item, path, hashes))),
    named = moves.filter(move => recorded(move.from, move) || recorded(move.to, move));
  return {named, users: retargetInSystem(users, systemId, records => retargetArtifactPaths(records, named))};
}

/** The audit line of a queued rename that was kept. */
export const queuedRenameAudit = (move: QueuedRename) =>
  `RENAME PDF WITHOUT CONTENT CHANGE: ${move.from} renamed to ${move.to}${atCommitSuffix({queued: true, cancelled: move.cancelled})}; ${atCommitCheck({queued: true, cancelled: move.cancelled}, 'SHA-256 verified')}`;

export type QueuedRenameOutcome<T extends QueuedRename> = {
  kept: T[];
  /** Not kept, each with its audit line and the message shown on the PDF. */
  dropped: {move: T; audit: string; message: string}[];
  /** Set when the records could not be saved. */
  recordsError?: string | undefined;
};

/**
 * Points the records at the queued renames, then undoes each rename that needs a record and has none. A cancelled
 * waiting move (back to the name the system folder still holds) is kept once the records are saved, named or not:
 * nothing waits for it at Commit, and undoing it would queue the move again.
 */
export async function settleQueuedRenames<T extends QueuedRename>(
  moves: readonly T[],
  pointRecords: (moves: RecordMove[]) => Promise<readonly {from: string; to: string}[]>,
  undo: (move: T) => Promise<void>
): Promise<QueuedRenameOutcome<T>> {
  if (!moves.length) return {kept: [], dropped: []};
  let named: readonly {from: string; to: string}[] = [],
    recordsError: string | undefined;
  try {
    named = await pointRecords(moves.map(move => ({from: move.from, to: move.to, hashes: move.hashes})));
  } catch (error) {
    recordsError = errorDetail(error, 'The records could not be saved.');
  }
  const kept: T[] = [],
    dropped: QueuedRenameOutcome<T>['dropped'] = [];
  for (const move of moves) {
    const isNamed = named.some(item => sameMovePath(item.from, move.from) && sameMovePath(item.to, move.to));
    if (isNamed || ((move.cancelled || move.unrecorded) && recordsError === undefined)) {
      kept.push(move);
      continue;
    }
    const reason =
      recordsError === undefined
        ? 'the current records do not name this PDF, so Commit Session could not apply the rename'
        : `the records could not be pointed at the new name (${recordsError})`;
    try {
      await undo(move);
      dropped.push({
        move,
        audit: errorAuditAction(`Document Renamer did not rename ${move.from}.`, `${reason}; the PDF keeps its name.`),
        message: `Not renamed: ${reason}. The PDF keeps its name.`
      });
    } catch (error) {
      // Commit applies a rename that needs no record, so that one still waits.
      const applies = Boolean(move.unrecorded && !move.cancelled),
        detail = `${reason}; the waiting rename could not be undone (${errorDetail(error, 'no details')}), so Commit Session ${applies ? `will rename the PDF to ${move.to}` : 'leaves the PDF under its old name'}.`;
      dropped.push({
        move,
        audit: errorAuditAction(
          applies
            ? `Document Renamer left the rename of ${move.from} waiting for Commit.`
            : `Document Renamer did not rename ${move.from}.`,
          detail
        ),
        message: `${applies ? 'Still waiting for Commit' : 'Not renamed'}: ${detail}`
      });
    }
  }
  return {kept, dropped, recordsError};
}

/** The Document Renamer's message after renaming the selected PDFs. */
export function renamerSelectedDetail(result: {renamed: number; queued: number; cancelled: number; failures: number}) {
  const now = result.renamed - result.queued - result.cancelled,
    parts = [
      now ? `${now} SHA-256 verified` : '',
      result.queued ? `${result.queued} on the system folder at Commit, which checks the SHA-256` : '',
      result.cancelled
        ? `${result.cancelled} back to the name the system folder still holds, so nothing moves at Commit`
        : ''
    ].filter(Boolean);
  return `${result.renamed} selected PDF${result.renamed === 1 ? ' was' : 's were'} renamed${parts.length ? ` (${parts.join('; ')})` : ''}${result.failures ? `; ${result.failures} remained unchanged for review` : ''}.`;
}
