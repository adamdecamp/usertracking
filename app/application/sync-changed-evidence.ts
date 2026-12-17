import {withoutReworkMarker} from '../rework-marker.ts';
import type {UserRecord} from '../domain/tracker-models.ts';
import type {SyncCandidate} from '../tracker-workflow-types.ts';
import {newestMatch} from '../user-status-utils.ts';
import {canonicalArtifactKind} from '../filename-utils.ts';

/**
 * "Changed since recorded": a file Sync found under the exact filename already recorded for a user, whose bytes differ
 * from the recorded SHA-256. Sync compares only hashes it already holds from this run's content check, so it reads no
 * file to decide this.
 */
export const changedSinceRecordedLabel =
  'Changed since recorded: same filename, different content. Open the file before you record it.';

type RecordedArtifact = {filename: string; sha256?: string | undefined};
type CheckedDigest = {containerSha256: string};

const sha256Pattern = /^[a-f0-9]{64}$/i;

/**
 * True only when the recorded artifact is a .pdf with a valid SHA-256 and this Sync's digest for the file holds a
 * different file hash. A record without a SHA-256, a file this Sync did not check, and a .zip record (whose recorded
 * hash is of the archive, not the PDF) are never flagged.
 */
export function changedSinceRecorded(artifact: RecordedArtifact | undefined, digest: CheckedDigest | undefined) {
  if (!artifact || !digest) return false;
  if (!artifact.filename.toLowerCase().endsWith('.pdf')) return false;
  const recorded = artifact.sha256 ?? '';
  if (!sha256Pattern.test(recorded) || !sha256Pattern.test(digest.containerSha256)) return false;
  return recorded.toLowerCase() !== digest.containerSha256.toLowerCase();
}

// Sync reads a marked file under its unmarked name and flags it only when that name equals the newest record's
// filename exactly, so the key keeps the filename's case.
const recheckKey = (systemId: string, filename: string) => `${systemId}|${filename}`;

/**
 * Filenames, per information system, of every recorded .pdf with a valid SHA-256. Sync flags a file only against the
 * newest record, but which record is newest can change during a Sync (an archived newer record drops out), so older
 * records are kept too; each costs at most one extra read. Built once per Sync.
 */
export function recordedPdfRecheckKeys(users: readonly UserRecord[]): ReadonlySet<string> {
  const keys = new Set<string>();
  for (const user of users)
    for (const artifact of user.artifacts)
      if (artifact.filename.toLowerCase().endsWith('.pdf') && sha256Pattern.test(artifact.sha256 ?? ''))
        keys.add(recheckKey(user.systemId, artifact.filename));
  return keys;
}

/**
 * True when Sync must read this file even though it looks unchanged since the last Sync. Digests last one Sync, so a
 * skipped file has none and its "Changed since recorded" row would show on one Sync only. Reading every file whose
 * unmarked name is exactly a recorded .pdf with a SHA-256 keeps the row coming back until the operator records
 * or replaces the file.
 */
export function contentRecheckDue(keys: ReadonlySet<string>, systemId: string, filename: string) {
  return filename.toLowerCase().endsWith('.pdf') && keys.has(recheckKey(systemId, withoutReworkMarker(filename)));
}

/** The candidate's contentChanged value when its file changed since it was recorded, otherwise undefined. */
export function contentChangedFrom(
  artifact: RecordedArtifact | undefined,
  digest: CheckedDigest | undefined
): {recordedSha256: string} | undefined {
  return artifact?.sha256 && changedSinceRecorded(artifact, digest)
    ? {recordedSha256: artifact.sha256.toLowerCase()}
    : undefined;
}

/**
 * True when the candidate is a .pdf and the recorded artifact is the ZIP of a PDF with exactly this name (case
 * ignored), as Commit and Sync compression name it: X.pdf is recorded as X.pdf.zip. The record holds no PDF hash, so
 * this compares names only.
 */
export function committedNamesake(artifact: {filename: string} | undefined, filename: string) {
  return (
    !!artifact &&
    filename.toLowerCase().endsWith('.pdf') &&
    artifact.filename.toLowerCase() === `${filename}.zip`.toLowerCase()
  );
}

/** The candidate's committedNamesake value when the recorded artifact is the ZIP of this PDF, otherwise undefined. */
export function committedNamesakeFrom(
  artifact: {filename: string} | undefined,
  filename: string
): {recordedFilename: string} | undefined {
  return artifact && committedNamesake(artifact, filename) ? {recordedFilename: artifact.filename} : undefined;
}

export const committedNamesakeLabel = (recordedFilename: string) =>
  `A ZIP of a PDF with this name is already recorded: ${recordedFilename}. Open both files before you record it.`;

/**
 * The newest match, except that when it is the recorded ZIP itself (case ignored), a PDF with the same name wins. Both
 * carry the same filename date and newestMatch keeps the first of equal dates, so without this a recorded X.pdf.zip
 * listed before a re-sent X.pdf would hide the PDF from the review.
 */
export function preferCommittedNamesake<T>(
  match: T | undefined,
  possible: readonly T[],
  artifact: {filename: string} | undefined,
  kind: string,
  nameOf: (item: T) => string
) {
  if (!match || !artifact || nameOf(match).toLowerCase() !== artifact.filename.toLowerCase()) return match;
  return (
    newestMatch(
      possible.filter(item => committedNamesake(artifact, nameOf(item))),
      kind,
      nameOf
    ) ?? match
  );
}

/**
 * Adds a SAAR gate row unless a row with its id is already listed, so the first file wins. Two exceptions replace the
 * listed row: a row for the same file (the required-document pass runs first and lists a bare row without the SAAR's
 * roles, Official Email, affiliations and provenance, which would otherwise wait for the next Sync), and a re-sent
 * X.pdf flagged as a committed namesake, which replaces a row for the recorded X.pdf.zip itself (case ignored), so the
 * ZIP cannot hide the PDF, as preferCommittedNamesake does for the existing-user gate.
 */
export function addSaarCandidate(candidates: SyncCandidate[], row: SyncCandidate) {
  const index = candidates.findIndex(candidate => candidate.id === row.id);
  if (index < 0) candidates.push(row);
  else if (
    candidates[index]?.path === row.path ||
    (row.committedNamesake &&
      candidates[index]?.filename.toLowerCase() === row.committedNamesake.recordedFilename.toLowerCase())
  )
    candidates[index] = row;
}

/**
 * The matched updates a Sync review starts with checked. A "Changed since recorded" row starts unchecked, so keeping
 * the recorded version is the default, and so do a row whose PDF shares its name with a recorded ZIP and a row that
 * needs a separate Re-enable approval. A SAAR for an In Progress user also starts unchecked: its SAAR belongs to the
 * open SAAR request, and a partly signed copy with a canonical name must not be filed silently. An unchecked row also
 * leaves its ZIP optional.
 */
export function initiallyApprovedCandidateIds(
  candidates: readonly Pick<SyncCandidate, 'id' | 'userId' | 'kind' | 'contentChanged' | 'committedNamesake'>[],
  reactivationCandidateIds: ReadonlySet<string>,
  inProgressUserIds: ReadonlySet<string> = new Set()
) {
  return candidates
    .filter(
      candidate =>
        !reactivationCandidateIds.has(candidate.id) &&
        !candidate.contentChanged &&
        !candidate.committedNamesake &&
        !inProgressSaarCandidate(candidate, inProgressUserIds)
    )
    .map(candidate => candidate.id);
}

/** A SAAR row for an In Progress user (manifest v14). */
export function inProgressSaarCandidate(
  candidate: Pick<SyncCandidate, 'userId' | 'kind'>,
  inProgressUserIds: ReadonlySet<string>
) {
  return inProgressUserIds.has(candidate.userId) && canonicalArtifactKind(candidate.kind) === 'SAAR';
}

/** Shown on a SAAR row for an In Progress user, which starts unchecked. */
export const inProgressSaarLabel =
  'For the open SAAR request: starts unchecked. Check it only for the completed SAAR, then choose Close Out in SAAR Requests.';

type RecordedUser = {
  id: string;
  organization: string;
  artifacts: readonly {kind: string; filename: string; sha256?: string | undefined}[];
};

/**
 * One audit line for each approved "Changed since recorded" row whose new version was verified and recorded. A row
 * whose file failed verification, or that turned out to hold the recorded content after all, gets no line.
 */
export function changedVersionAuditLines(
  candidates: readonly SyncCandidate[],
  approvedIds: ReadonlySet<string>,
  verifiedArtifactKeys: ReadonlySet<string>,
  recordedUsers: readonly RecordedUser[],
  canonicalKind: (kind: string) => string = kind => kind
) {
  const usersById = new Map(recordedUsers.map(user => [user.id, user])),
    lines: string[] = [];
  for (const candidate of candidates) {
    const before = candidate.contentChanged?.recordedSha256;
    if (!before || !approvedIds.has(candidate.id)) continue;
    if (!verifiedArtifactKeys.has(`${candidate.userId}:${candidate.kind}`)) continue;
    // The apply may also compress the approved PDF for the database, so the record can now name the .pdf.zip.
    const names = new Set([candidate.filename.toUpperCase(), `${candidate.filename}.zip`.toUpperCase()]),
      user = usersById.get(candidate.userId),
      artifact = user?.artifacts.find(
        item => canonicalKind(item.kind) === candidate.kind && names.has(item.filename.toUpperCase())
      ),
      after = artifact?.sha256?.toLowerCase();
    if (!user || !after || after === before.toLowerCase()) continue;
    lines.push(
      `SYNC RECORDED CHANGED VERSION: ${candidate.filename} (${candidate.organization ?? user.organization}); recorded SHA-256 ${before} replaced by ${after} after operator approval`
    );
  }
  return lines;
}
