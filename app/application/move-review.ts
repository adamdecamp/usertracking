import type {Artifact} from '../domain/tracker-models.ts';
import {
  objectValue,
  optionalNumber,
  optionalString,
  stringValue,
  type RuntimeDecoder
} from '../infrastructure/runtime-decoders.ts';

/**
 * File moves of committed Documents are applied at Commit (portable-launcher/PortableShareMovesCommit.cs). A move the
 * Commit could not do is left for review in the Recovery Center: Try Again arms it for the next Commit, and the page
 * then points the Document's records at the intended path; Keep Where It Is drops the review, and the page points
 * records of the Document that a failed Commit left at the intended path back at the file. Both answers give the
 * Document's hashes, so a record of another Document at the same path is left alone. The launcher writes the Commit's own file move audit lines
 * (PortableShareMovesAudit.cs), so no caller of a Commit has to. The same list carries unarchived PDFs a Commit did not
 * copy to the system folder (kind unarchive, PortableUnarchiveReview.cs): Dismiss removes the PDF from the local copy.
 * One whose record cannot be read (action unarchive-unreadable) names no ZIP.
 */
export type MoveReviewItem = {
  key: string;
  kind: 'move' | 'old-copy' | 'retire-pending' | 'unarchive';
  path: string;
  intended: string;
  action: string;
  reason: string;
  atUtc?: string | undefined;
  attempts?: number | undefined;
};

const kinds = ['move', 'old-copy', 'retire-pending', 'unarchive'] as const;
const isKind = (value: string): value is MoveReviewItem['kind'] => (kinds as readonly string[]).includes(value);

export const decodeMoveReviewList: RuntimeDecoder<MoveReviewItem[]> = value => {
  const context = 'File move review',
    input = objectValue(value, context).items;
  if (!Array.isArray(input) || input.length > 10000) throw new Error(`${context} returned an invalid list.`);
  return input.map((entry, index) => {
    const item = objectValue(entry, context, `$.items[${index}]`),
      path = `$.items[${index}]`,
      kind = stringValue(item.kind, context, `${path}.kind`, 30);
    if (!isKind(kind)) throw new Error(`${context} returned an invalid kind.`);
    return {
      key: stringValue(item.key, context, `${path}.key`, 1000),
      kind,
      path: stringValue(item.path, context, `${path}.path`, 1000),
      intended: stringValue(item.intended, context, `${path}.intended`, 1000),
      action: stringValue(item.action, context, `${path}.action`, 30),
      reason: stringValue(item.reason, context, `${path}.reason`, 500),
      atUtc: optionalString(item, 'atUtc', context, 50),
      attempts: optionalNumber(item, 'attempts', context)
    };
  });
};

/**
 * Where the page points the Document's records: `from` lists every path it points at `to` (the reviewed path, and
 * the planned archive name a Commit gave up for a free _N, the launcher's alsoFrom, which a request built before that
 * Commit may still name), and `hashes` are the Document's, so only its own records follow.
 */
export type MoveRetargetResponse = {from: string[]; to: string; hashes: string[]};
const retarget = (record: Record<string, unknown>, context: string): MoveRetargetResponse => {
  const also = optionalString(record, 'alsoFrom', context, 1000);
  if (!Array.isArray(record.sha256) || !record.sha256.length || record.sha256.length > 1000)
    throw new Error(`${context} returned an invalid list of hashes.`);
  return {
    from: [stringValue(record.from, context, '$.from', 1000), ...(also === undefined ? [] : [also])],
    to: stringValue(record.to, context, '$.to', 1000),
    hashes: record.sha256.map((hash, index) => stringValue(hash, context, `$.sha256[${index}]`, 64))
  };
};

/** Try Again: the armed move's new path. */
export const decodeMoveRetry: RuntimeDecoder<MoveRetargetResponse> = value =>
  retarget(objectValue(value, 'File move retry'), 'File move retry');

/** Keep Where It Is: where this Document's records go back to; undefined when the launcher has nothing to change. */
export const decodeMoveDismiss: RuntimeDecoder<MoveRetargetResponse | undefined> = value => {
  const context = 'File move dismissal',
    record = objectValue(value, context);
  return record.from === undefined ? undefined : retarget(record, context);
};

const samePath = (left: string | undefined, right: string) =>
  (left ?? '').replaceAll('\\', '/').toLowerCase() === right.replaceAll('\\', '/').toLowerCase();

/** Whether the artifact is recorded at `path` and is the Document's: with `hashes`, one with another hash is not. */
export const isOwnRecordAt = (artifact: Artifact, path: string, hashes?: readonly string[]) =>
  samePath(artifact.path, path) &&
  (!hashes || !artifact.sha256 || hashes.some(hash => hash.toLowerCase() === artifact.sha256?.toLowerCase()));

/**
 * Points every artifact recorded at `from` (one path or several) at `to` (path and filename). With `hashes`, an
 * artifact recorded with another hash belongs to another Document and is left alone. Returns the same array when
 * nothing matched.
 */
export function retargetArtifactPath<T extends {artifacts: Artifact[]}>(
  users: T[],
  from: string | readonly string[],
  to: string,
  hashes?: string[]
): T[] {
  const filename = to.split('/').pop() ?? to,
    sources = typeof from === 'string' ? [from] : from,
    matches = (artifact: Artifact) => sources.some(source => isOwnRecordAt(artifact, source, hashes));
  let changed = false;
  const next = users.map(user => {
    if (!user.artifacts.some(matches)) return user;
    changed = true;
    return {
      ...user,
      artifacts: user.artifacts.map(artifact => (matches(artifact) ? {...artifact, path: to, filename} : artifact))
    };
  });
  return changed ? next : users;
}

export const moveReviewRetryAudit = (item: MoveReviewItem, to: string) =>
  `FILE MOVE REVIEW RETRY: ${item.path} → ${to} (${item.action}) armed again for the next Commit`;
/**
 * The dismiss line claims only what the review knows: Commit did not copy a listed PDF (the reason says why, and the
 * ZIP may be gone), and of one whose record cannot be read nothing more than that.
 */
export const moveReviewDismissAudit = (item: MoveReviewItem) =>
  item.kind !== 'unarchive'
    ? `FILE MOVE REVIEW DISMISS: ${item.path} kept in place (${item.action}: ${item.reason})`
    : item.action === 'unarchive-unreadable'
      ? `UNARCHIVE REVIEW DISMISS: ${item.path} removed from the local copy (${item.reason})`
      : `UNARCHIVE REVIEW DISMISS: ${item.path} removed from the local copy; Commit did not copy it to the system folder (${item.reason})`;

/**
 * What the launcher said of a move of a committed file. queued: only the local records changed, and the move waits for
 * the next Commit (a repeat of a waiting move says so too). cancelled: a waiting move was undone, back to the path the
 * file never left on the system folder, so nothing moves or is hashed.
 */
export type AtCommitState = {queued?: boolean | undefined; cancelled?: boolean | undefined};

/**
 * The suffix an audit line for a committed file gets: its move is queued for the system folder, where Commit applies
 * it or leaves it for review (Commit's own line says which), or it never happens.
 */
export const atCommitSuffix = (state: AtCommitState) =>
  state.cancelled
    ? ' (waiting move cancelled; the system folder still holds the file there)'
    : state.queued
      ? ' (queued for the system folder at Commit)'
      : '';

/**
 * The check an audit line names: `verified` for a move made now, `atCommit` for a queued one, whose SHA-256 is
 * checked on the system folder only when Commit applies it, and none for a cancelled one.
 */
export const atCommitCheck = (state: AtCommitState, verified: string, atCommit = 'SHA-256 checked at Commit') =>
  state.cancelled ? 'no SHA-256 check needed' : state.queued ? atCommit : verified;

/**
 * Applies `retarget` to the records of one system only. Artifact paths are relative to the system folder, so the same
 * path in another system names another Document. Returns the same array when nothing changed.
 */
export function retargetInSystem<T extends {systemId: string}>(
  users: T[],
  systemId: string,
  retarget: (own: T[]) => T[]
): T[] {
  const own = users.filter(user => user.systemId === systemId),
    next = retarget(own);
  if (next === own) return users;
  const replaced = new Map(own.map((user, index) => [user, next[index] ?? user]));
  return users.map(user => replaced.get(user) ?? user);
}

/** retargetArtifactPath for several moves in turn (the Document Renamer's queued renames). */
export const retargetArtifactPaths = <T extends {artifacts: Artifact[]}>(
  users: T[],
  moves: readonly {from: string; to: string; hashes?: string[] | undefined}[]
): T[] => moves.reduce((current, move) => retargetArtifactPath(current, move.from, move.to, move.hashes), users);
