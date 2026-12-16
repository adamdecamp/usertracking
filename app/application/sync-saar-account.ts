import type {ReworkRetentionResult} from '../evidence-storage.ts';
import {
  canonicalArtifactKind,
  disabledSaarFilename,
  evidenceFilenamePassesStorageGate,
  filenameMatchesKind
} from '../filename-utils.ts';
import type {SyncCandidate} from '../tracker-workflow-types.ts';

/**
 * Adds the SAAR candidate Sync built from the SAAR itself (roles, privileged types, Official Email, affiliations and
 * extraction provenance). The required-document pass runs first and may already hold a bare candidate with the same id
 * for the same file; that one is replaced so the SAAR's details are not dropped until the next Sync. A candidate for a
 * different file is left as it is.
 */
export function placeSaarCandidate(candidates: SyncCandidate[], candidate: SyncCandidate) {
  const index = candidates.findIndex(item => item.id === candidate.id);
  if (index < 0) candidates.push(candidate);
  else if (candidates[index]?.path === candidate.path) candidates[index] = candidate;
}

/**
 * DISABLED SAARs that this Sync's Archive preflight moved to a SAAR Archive from an organization folder. Sync's
 * account-state check skips the SAAR Archive, so without these a DISABLED SAAR dropped at the organization folder would
 * be archived without Sync ever offering to disable the user. Each entry gives the archived path and the folder path
 * the file was moved from, which decides its organization.
 */
export function preflightArchivedDisabledSaars(
  moved: ReworkRetentionResult['moved'],
  skipFolderPath: (path: string) => boolean
) {
  return moved.flatMap(item => {
    const filename = item.source.replaceAll('\\', '/').split('/').pop() ?? '';
    return item.bucket === 'Permanent SAAR' &&
      filenameMatchesKind(filename, 'SAAR') &&
      disabledSaarFilename(filename) &&
      !skipFolderPath(item.source)
      ? [{path: item.archived, folderPath: item.source, filename}]
      : [];
  });
}

/**
 * The storage gate for Sync's account-state check. The gate compares a file with its canonical name, which never
 * carries the DISABLED marker, so a canonical DISABLED SAAR (Last_First_(ORG)_GEN_SAAR_DISABLED_DDMMMYYYY) is checked
 * under the same name without the marker. Any other file goes through the gate unchanged.
 */
export function accountStateSaarPassesStorageGate(filename: string, organization?: string) {
  const checked = disabledSaarFilename(filename) ? filename.replace(/_SAAR_DISABLED_/i, '_SAAR_') : filename;
  return evidenceFilenamePassesStorageGate(checked, organization);
}

export type PreflightDisabledSaar = {path: string; filename: string};

const pathKey = (path: string) => path.replaceAll('\\', '/').toUpperCase();

/**
 * The SAAR artifacts of proposed new users that point at a DISABLED SAAR this Sync's Archive preflight moved to a SAAR
 * Archive. A disabled historical user's only SAAR is that archived file, so Apply must be able to check it there.
 */
export function preflightArchivedSaarArtifacts<
  TUser extends {artifacts: {kind: string; filename: string; path?: string | undefined}[]}
>(preflight: readonly PreflightDisabledSaar[] | undefined, discoveries: readonly {record: TUser}[]) {
  const archived = new Set((preflight ?? []).map(item => pathKey(item.path)));
  return discoveries.flatMap(({record}) =>
    record.artifacts.flatMap(artifact =>
      canonicalArtifactKind(artifact.kind) === 'SAAR' && artifact.path && archived.has(pathKey(artifact.path))
        ? [{user: record, artifact: {...artifact, path: artifact.path}}]
        : []
    )
  );
}

/**
 * The evidence list Apply checks Sync provenance against. Files inside a SAAR Archive are left out, except the archived
 * DISABLED SAARs in `archived` (from preflightArchivedSaarArtifacts), which are added when the list does not already
 * hold them. A historical user's SAAR then resolves to its exact archived path, not to another SAAR for the same person.
 */
export function syncProvenanceEvidence<TEvidence extends {path: string}>(
  items: readonly TEvidence[],
  archived: readonly TEvidence[],
  insideSaarArchive: (path: string) => boolean
) {
  const archivedKeys = new Set(archived.map(item => pathKey(item.path))),
    kept = items.filter(item => !insideSaarArchive(item.path) || archivedKeys.has(pathKey(item.path))),
    keptKeys = new Set(kept.map(item => pathKey(item.path)));
  return [...kept, ...archived.filter(item => !keptKeys.has(pathKey(item.path)))];
}

/**
 * The proposals in a Sync review whose DISABLED SAAR this Sync's Archive preflight already moved to a SAAR Archive.
 * Later Syncs do not read the SAAR Archive, so these are offered only in this review.
 */
export function preflightArchivedProposalFilenames(pending: {
  preflightDisabledSaars?: readonly PreflightDisabledSaar[] | undefined;
  disabledStatusUpdates: readonly {filename: string}[];
  newUsers: readonly {record: {artifacts: {kind: string; filename: string; path?: string | undefined}[]}}[];
}) {
  const archived = new Set((pending.preflightDisabledSaars ?? []).map(item => item.filename.toUpperCase()));
  return [
    ...new Set([
      ...pending.disabledStatusUpdates.map(item => item.filename).filter(name => archived.has(name.toUpperCase())),
      ...preflightArchivedSaarArtifacts(pending.preflightDisabledSaars, pending.newUsers).map(
        item => item.artifact.filename
      )
    ])
  ];
}
