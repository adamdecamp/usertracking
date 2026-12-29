import type {Artifact, ChangeRecord, UserRecord} from '../domain/tracker-models';
import type {SyncCandidate, SyncNewUser} from '../tracker-workflow-types';
import {canonicalArtifactKind, parseDate} from '../filename-utils.ts';
import {normalizeAffiliatedOrganizations} from '../affiliated-organization-utils.ts';
import {statusFor} from '../user-status-utils.ts';

export type RelabeledArtifactMove = {before: Artifact; after: Artifact};
export type RelabeledArtifactIssue = {artifact: Artifact; reason: string};
/** A matched document under its new name that the records of its user leave out. */
export type UnrecordedMatch = {artifact: Artifact; target: UserRecord};

export function editedUserEvidenceReconciliation(
  savedRecord: UserRecord,
  priorArtifacts: Artifact[],
  moves: RelabeledArtifactMove[],
  issues: RelabeledArtifactIssue[],
  actor: string,
  timestamp = new Date().toISOString()
) {
  const issueDetails = `${issues
    .slice(0, 10)
    .map(issue => `${issue.artifact.filename}: ${issue.reason}`)
    .join(
      ' | '
    )}${issues.length > 10 ? ` | ${issues.length - 10} additional file${issues.length - 10 === 1 ? '' : 's'} listed in Reconciliation` : ''}`;
  const artifacts = priorArtifacts.map(artifact => moves.find(move => move.before === artifact)?.after ?? artifact);
  const evidenceRecord: ChangeRecord = {
    timestamp,
    actor,
    action: 'Reconcile Edited User Evidence',
    description: [
      moves.length
        ? `Relabeled ${moves.length} associated evidence file${moves.length === 1 ? '' : 's'}.`
        : 'No associated evidence files were relabeled.',
      issues.length
        ? `${issues.length} file${issues.length === 1 ? ' remains' : 's remain'} associated at the prior filename or location for Reconciliation.`
        : ''
    ]
      .filter(Boolean)
      .join(' '),
    rolesBefore: [...savedRecord.roles],
    rolesAfter: [...savedRecord.roles],
    files: moves.map(move => move.after.filename)
  };
  return {
    issueDetails,
    reconciledRecord: {...savedRecord, artifacts, changes: [...(savedRecord.changes ?? []), evidenceRecord]}
  };
}

export function retryableSyncCandidates(
  pending: SyncCandidate[],
  matched: SyncCandidate[],
  approved: Set<string>,
  failedArtifactKeys: Set<string>
) {
  const failed = (candidate: SyncCandidate) =>
    failedArtifactKeys.has(`${candidate.userId}:${canonicalArtifactKind(candidate.kind)}`);
  return [...pending.filter(candidate => approved.has(candidate.id) && failed(candidate)), ...matched.filter(failed)];
}

/**
 * A file that could not be marked REWORK stays on its record. A matched document of that type which is not newer is
 * taken out of the updates again; its filename is returned, and the file is added to `unrecorded` (found in `moves`).
 */
export function dropMatchesBehindUnreworked(
  updates: Map<string, SyncCandidate[]>,
  matched: readonly SyncCandidate[],
  users: readonly UserRecord[],
  unreworkedPaths: readonly string[],
  moves: readonly RelabeledArtifactMove[] = [],
  unrecorded: UnrecordedMatch[] = []
) {
  const kept = new Set(unreworkedPaths.map(pathKey)),
    dropped = matched.filter(candidate =>
      users
        .find(user => user.id === candidate.userId)
        ?.artifacts.some(
          artifact =>
            canonicalArtifactKind(artifact.kind) === candidate.kind &&
            !!artifact.path &&
            kept.has(pathKey(artifact.path)) &&
            documentTime(artifact.filename) >= documentTime(candidate.filename)
        )
    );
  for (const [userId, candidates] of updates)
    updates.set(
      userId,
      candidates.filter(candidate => !dropped.includes(candidate))
    );
  for (const candidate of dropped) {
    const artifact = moves.find(move => !!candidate.path && move.after.path === candidate.path)?.after,
      target = users.find(user => user.id === candidate.userId);
    if (artifact && target) unrecorded.push({artifact, target});
  }
  return dropped.map(candidate => candidate.filename);
}

/**
 * Once Apply has saved its records: names to storage each renamed file that they leave out, so that a rename which
 * waits for Commit (its path is in `queued`) is still made there. Not before: a match that Apply did not record, as
 * it failed, is left for review at Commit. A file that could not be named is taken out of `queued` and gets a line.
 */
export async function leaveMatchesUnrecorded(
  unrecorded: readonly UnrecordedMatch[],
  queued: Set<string>,
  leave: (artifact: Artifact, target: UserRecord) => Promise<void>
) {
  const failures: string[] = [];
  let atCommit = 0,
    renamed = 0;
  for (const {artifact, target} of unrecorded) {
    const waits = !!artifact.path && queued.has(artifact.path);
    try {
      if (waits) await leave(artifact, target);
      if (waits) atCommit++;
      else renamed++;
    } catch (error) {
      queued.delete(artifact.path ?? '');
      failures.push(
        `${artifact.filename}: the rename waits for Commit and is left for review there (${error instanceof Error ? error.message : String(error)})`
      );
    }
  }
  const count = (value: number) => `${value} matched document${value === 1 ? '' : 's'}`,
    summary = [
      renamed ? `${count(renamed)} ${renamed === 1 ? 'was' : 'were'} renamed but not recorded` : '',
      atCommit ? `${count(atCommit)} ${atCommit === 1 ? 'is' : 'are'} renamed at Commit and not recorded` : ''
    ].filter(Boolean);
  return {
    failures,
    /** For the Apply audit line. */
    audit:
      renamed + atCommit
        ? ` (${renamed + atCommit} matched document(s) renamed for their user and not recorded: the user has one as new or newer${atCommit ? `; ${atCommit} of them at Commit` : ''})`
        : '',
    /** For the completion text. */
    summary: summary.length ? ` ${summary.join(', and ')}, because the user has one that is as new or newer.` : ''
  };
}

export function successfulMatchedProfileCount(candidates: SyncCandidate[], verifiedArtifactKeys: Set<string>) {
  return new Set(
    candidates
      .filter(candidate => verifiedArtifactKeys.has(`${candidate.userId}:${canonicalArtifactKind(candidate.kind)}`))
      .map(candidate => candidate.userId)
  ).size;
}

// As scanPathKey in system-storage.ts, which the tests cannot load on its own.
const pathKey = (path: string) => path.replaceAll('\\', '/').toUpperCase();
const documentTime = (filename: string) => parseDate(filename)?.getTime() ?? -Infinity;

/**
 * Renames each matched person's files to the chosen user and returns them as document updates. A file is recorded only
 * when it is newer than the document of its type that the user has, that `approved` is about to record, or that another
 * match brought; `older` lists the others, which only get their new name, and `unrecorded` has them for
 * leaveMatchesUnrecorded.
 */
export async function applyConfirmedUserMatches({
  items,
  users,
  approved,
  reworkPaths,
  relabel,
  emailAccepted,
  onProgress
}: {
  items: SyncNewUser[];
  users: UserRecord[];
  /** The document updates approved in the same review. */
  approved: readonly SyncCandidate[];
  /** The files the same review marks REWORK, which leave the record. */
  reworkPaths: readonly string[];
  relabel: (
    previous: UserRecord,
    next: UserRecord
  ) => Promise<{moves: RelabeledArtifactMove[]; issues: RelabeledArtifactIssue[]}>;
  emailAccepted: (email: string) => boolean;
  onProgress?: (item: SyncNewUser, target?: UserRecord) => void;
}) {
  const failures: string[] = [],
    remaining: SyncNewUser[] = [],
    moves: RelabeledArtifactMove[] = [],
    candidates: SyncCandidate[] = [],
    older: string[] = [],
    unrecorded: UnrecordedMatch[] = [],
    reworked = new Set(reworkPaths.map(pathKey)),
    leaveOut = (artifact: Artifact | undefined, target: UserRecord) => {
      if (!artifact) return;
      older.push(artifact.filename);
      unrecorded.push({artifact, target});
    };
  for (const item of items) {
    const target = users.find(user => user.id === item.matchToUserId);
    if (!target) {
      failures.push(
        `${item.record.last}, ${item.record.first}: the selected existing user record is no longer available.`
      );
      remaining.push({...item, matchToUserId: undefined, confirmedNewUser: false});
      onProgress?.(item);
      continue;
    }
    const result = await relabel(item.record, {
      ...target,
      roles: item.record.roles,
      privilegedTypes: item.record.privilegedTypes
    });
    moves.push(...result.moves);
    for (const move of result.moves) {
      const kind = canonicalArtifactKind(move.after.kind),
        preview = {
          ...target,
          artifacts: [...target.artifacts.filter(artifact => canonicalArtifactKind(artifact.kind) !== kind), move.after]
        },
        isSaar = kind === 'SAAR',
        sameDocument = (candidate: SyncCandidate) => candidate.userId === target.id && candidate.kind === kind,
        rivals = [
          // The record may still hold this very file under its old name.
          ...target.artifacts.filter(
            artifact =>
              canonicalArtifactKind(artifact.kind) === kind &&
              !(artifact.path
                ? reworked.has(pathKey(artifact.path)) || pathKey(artifact.path) === pathKey(move.before.path ?? '')
                : artifact.filename.toUpperCase() === move.before.filename.toUpperCase())
          ),
          ...approved.filter(sameDocument),
          ...candidates.filter(sameDocument)
        ];
      if (rivals.some(rival => documentTime(rival.filename) >= documentTime(move.after.filename))) {
        leaveOut(move.after, target);
        continue;
      }
      const replaced = candidates.findIndex(sameDocument);
      if (replaced >= 0) {
        const [candidate] = candidates.splice(replaced, 1);
        leaveOut(moves.find(made => made.after.path === candidate?.path)?.after, target);
      }
      candidates.push({
        id: `identity-match:${item.id}:${kind}`,
        userId: target.id,
        kind,
        filename: move.after.filename,
        path: move.after.path ?? '',
        status: statusFor(preview, kind),
        organization: target.organization,
        ...(isSaar
          ? {
              roles: item.record.roles,
              privilegedTypes: item.record.privilegedTypes,
              affiliatedOrganizations: normalizeAffiliatedOrganizations([
                ...target.affiliatedOrganizations,
                ...item.record.affiliatedOrganizations
              ]),
              extractionProvenance: item.record.extractionProvenance,
              ...(!target.email.trim() && emailAccepted(item.record.email) ? {email: item.record.email} : {})
            }
          : {})
      });
    }
    if (result.issues.length) {
      const issueArtifacts = new Set(result.issues.map(issue => issue.artifact));
      remaining.push({
        ...item,
        record: {...item.record, artifacts: item.record.artifacts.filter(artifact => issueArtifacts.has(artifact))}
      });
      failures.push(
        `${item.record.last}, ${item.record.first} → ${target.last}, ${target.first}: ${result.issues.map(issue => `${issue.artifact.filename}: ${issue.reason}`).join(' | ')}`
      );
    }
    onProgress?.(item, target);
  }
  return {failures, remaining, moves, candidates, older, unrecorded};
}
