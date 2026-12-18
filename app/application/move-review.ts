import type {Artifact} from '../domain/tracker-models.ts';
import {
  objectValue,
  optionalNumber,
  optionalString,
  stringValue,
  type RuntimeDecoder
} from '../infrastructure/runtime-decoders.ts';
import type {PublishMoves} from '../infrastructure/portable-contracts.ts';

/**
 * File moves of committed Documents are applied at Commit (portable-launcher/PortableShareMovesCommit.cs). A move the
 * Commit could not do is left for review in the Recovery Center: Try Again arms it for the next Commit, and the page
 * then points the records at the intended path; Keep Where It Is drops the review.
 */
export type MoveReviewItem = {
  key: string;
  kind: 'move' | 'old-copy' | 'retire-pending';
  path: string;
  intended: string;
  action: string;
  reason: string;
  atUtc?: string | undefined;
  attempts?: number | undefined;
};

const kinds = ['move', 'old-copy', 'retire-pending'] as const;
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

export type MoveRetryResponse = {from: string; to: string};
export const decodeMoveRetry: RuntimeDecoder<MoveRetryResponse> = value => {
  const context = 'File move retry',
    record = objectValue(value, context);
  return {from: stringValue(record.from, context, '$.from', 1000), to: stringValue(record.to, context, '$.to', 1000)};
};

const samePath = (left: string | undefined, right: string) =>
  (left ?? '').replaceAll('\\', '/').toLowerCase() === right.replaceAll('\\', '/').toLowerCase();

/** Points every artifact recorded at `from` at `to` (path and filename). Returns the same array when nothing matched. */
export function retargetArtifactPath<T extends {artifacts: Artifact[]}>(users: T[], from: string, to: string): T[] {
  const filename = to.split('/').pop() ?? to;
  let changed = false;
  const next = users.map(user => {
    if (!user.artifacts.some(artifact => samePath(artifact.path, from))) return user;
    changed = true;
    return {
      ...user,
      artifacts: user.artifacts.map(artifact =>
        samePath(artifact.path, from) ? {...artifact, path: to, filename} : artifact
      )
    };
  });
  return changed ? next : users;
}

/** The COMMIT line's moves part; the launcher's background line uses the same words (ShareMoveAuditSuffix). */
export function commitMovesAuditSuffix(moves: PublishMoves | undefined) {
  if (!moves || !(moves.applied || moves.healed || moves.reviewed || moves.oldCopies)) return '';
  return `; file moves: ${moves.applied} applied, ${moves.healed} restored from the local copy, ${moves.reviewed} left for review, ${moves.oldCopies} old copies left in place`;
}

/** The foreground Commit's audit batch: the COMMIT line with its moves part, then the launcher's per-move lines. */
export function commitAuditBatch(line: string, moves: PublishMoves | undefined, details: string) {
  return [`${line}${commitMovesAuditSuffix(moves)}${details ? `; ${details}` : ''}`, ...(moves?.auditLines ?? [])];
}

export const moveReviewRetryAudit = (item: MoveReviewItem, to: string) =>
  `FILE MOVE REVIEW RETRY: ${item.path} → ${to} (${item.action}) armed again for the next Commit`;
export const moveReviewDismissAudit = (item: MoveReviewItem) =>
  `FILE MOVE REVIEW DISMISS: ${item.path} kept in place (${item.action}: ${item.reason})`;
