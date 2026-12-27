import {insideArchiveTree} from '../document-renamer-utils.ts';
import type {Artifact} from '../domain/tracker-models.ts';
import {unpackPortableScan} from '../sync-utils.ts';

/** A record's file hash (sha256) and its path: which records compression changes, and how many have no saved hash. */

const pathKey = (path: string) => path.replaceAll('\\', '/').toUpperCase();

/**
 * Where Sync compression put the file of a record, or undefined when it did not compress that file. A record is found
 * by its path; the file name is used only for a record with no path, because another file can have the same name. Apply
 * points the record at the ZIP and marks it for a new hash with the same answer, so it never keeps the hash of the PDF
 * under the name of the ZIP. byPath has the paths as scanPathKey gives them.
 */
export function compressedRecord(
  artifact: {filename: string; path?: string | undefined},
  byPath: ReadonlyMap<string, {filename: string; path: string}>,
  byName: ReadonlyMap<string, string>
): {filename: string; path?: string} | undefined {
  if (artifact.path) return byPath.get(pathKey(artifact.path));
  const filename = byName.get(artifact.filename);
  return filename === undefined ? undefined : {filename};
}

type CountedUser = {organization: string; artifacts: readonly Artifact[]};
type ListedFiles = {
  evidence: readonly {path: string; externalSharedAddition?: boolean | undefined}[];
  rejected: readonly {path?: string | undefined}[];
};

/** One name for a PDF and its ZIP: Commit stores X.pdf as X.pdf.zip. */
const documentKey = (path: string) => pathKey(path).replace(/\.PDF\.ZIP$/, '.PDF');

/**
 * Each file a Full Rescan listed, with whether its path, size and time are those of a file Commit published. The
 * launcher says so for each file (externalSharedAddition false), also for one the page then refused, so its own answer
 * is used when there is one. A browser folder has none, and no list of published files.
 */
function scannedFiles(portableScan: unknown, listed: ListedFiles) {
  const files = new Map<string, boolean>();
  if (portableScan === undefined || portableScan === null) {
    for (const {path} of listed.rejected) if (path) files.set(pathKey(path), false);
    for (const item of listed.evidence) files.set(pathKey(item.path), item.externalSharedAddition === false);
    return files;
  }
  for (const item of unpackPortableScan<{path?: unknown; externalSharedAddition?: unknown}>(portableScan).items)
    if (typeof item.path === 'string') files.set(pathKey(item.path), item.externalSharedAddition === false);
  return files;
}

/**
 * The audit line of a Full Rescan that says how many Document records in its scope have no saved hash, each counted
 * under one reason. It reads nothing: users are the records of the whole system, and the files are those the scan
 * listed (portableScan is the launcher's answer). A one-organization run counts the records whose path is in that
 * organization's folder, and those with no path of its users. A record that fits several reasons is counted under the
 * first of: no path, archived, sharing a path, then what the scan found at its path.
 *
 * - "At a file Commit published" is an upper limit: the list of published files also has entries that were rebuilt from
 *   the files that were there, and entries of moves by earlier versions.
 * - "At another file": the scan listed a file there, accepted or not, that is not one Commit published.
 * - "Not found": the scan listed no file at the path.
 * - "Sharing a path": another record in the system names the same path. A PDF and its ZIP count as one.
 * - "Archived": the path is in an Archive folder, which a scan leaves out.
 */
export function missingHashAudit(
  users: readonly CountedUser[],
  portableScan: unknown,
  listed: ListedFiles,
  scopeLabel: string,
  organization?: string
) {
  const files = scannedFiles(portableScan, listed),
    recordsAt = new Map<string, number>(),
    folder = organization === undefined ? '' : pathKey(`Organizations/${organization.trim()}/`),
    inScope = (user: CountedUser, path: string | undefined) =>
      organization === undefined ||
      (path ? pathKey(path).startsWith(folder) : pathKey(user.organization.trim()) === pathKey(organization.trim()));
  for (const user of users)
    for (const {path} of user.artifacts)
      if (path) recordsAt.set(documentKey(path), (recordsAt.get(documentKey(path)) ?? 0) + 1);
  let total = 0,
    published = 0,
    another = 0,
    notFound = 0,
    shared = 0,
    archived = 0,
    noPath = 0;
  for (const user of users)
    for (const {path, sha256} of user.artifacts) {
      if (!inScope(user, path)) continue;
      total++;
      if (sha256) continue;
      if (!path) noPath++;
      else if (insideArchiveTree(path)) archived++;
      else if ((recordsAt.get(documentKey(path)) ?? 0) > 1) shared++;
      else {
        const file = files.get(pathKey(path));
        if (file === undefined) notFound++;
        else if (file) published++;
        else another++;
      }
    }
  const missing = published + another + notFound + shared + archived + noPath;
  return `DOCUMENTS WITHOUT A SAVED HASH: ${missing} of ${total} (${scopeLabel}); ${published} at a file Commit published, ${another} at another file, ${notFound} not found, ${shared} sharing a path, ${archived} archived, ${noPath} with no path`;
}
