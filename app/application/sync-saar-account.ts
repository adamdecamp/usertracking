import type {ReworkRetentionResult} from '../evidence-storage.ts';
import {disabledSaarFilename, evidenceFilenamePassesStorageGate, filenameMatchesKind} from '../filename-utils.ts';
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
