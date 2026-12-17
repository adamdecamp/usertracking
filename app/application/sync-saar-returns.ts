import {insideArchiveTree, organizationFromFolderPath} from '../document-renamer-utils.ts';
import {filenameMatchesKind, identityFromFilename, pdfFilenameNeedsRework} from '../filename-utils.ts';
import {hasReworkMarker, withoutReworkMarker} from '../rework-marker.ts';
import {
  saarRequestReturnMatch,
  type SaarReturnForm,
  type SaarReturnHow,
  type SaarReturnEvidence
} from '../domain/saar-request-returns.ts';
import {saarRequestLabel, type SaarRequest} from '../domain/saar-requests.ts';
import type {FileDigest} from './sync-file-digests.ts';

/** A file in an organization folder that belongs to an open SAAR request. Sync lists it unticked and leaves it in place. */
export type SyncSaarReturn = {
  id: string;
  filename: string;
  path: string;
  requestIds: string[];
  /** "Last, First (ORG)" of each matching request. */
  requests: string[];
  how: SaarReturnHow;
  form: SaarReturnForm;
  /** The SHA-256 of the file as this Sync read it, when it did; Move to New SAARs folder refuses a file that changed. */
  sha256?: string | undefined;
};

type ScannedFile = {
  path: string;
  filename: string;
  size?: number | undefined;
  lastModifiedUnixMs?: number | undefined;
  encryptedPdf?: boolean | undefined;
};
type RejectedFile = {filename: string; path?: string | undefined};

const pathKey = (path: string) => path.replaceAll('\\', '/').toUpperCase();
const fileName = (path: string, fallback: string) => path.replaceAll('\\', '/').split('/').pop() || fallback;

/**
 * The scanned files that belong to an open SAAR request, keyed by upper-case path. Only files Sync would otherwise offer
 * for REWORK are considered: a name that fails the filename rules, a file the content check refused, and the correctly
 * named SAARs in `hashOnly` (their form read or email admission failed), which match only when their bytes equal a copy
 * already stored on an open request. Matching uses the request records and what this Sync already learned about each
 * file (its digest); it reads no file, the share or the template list.
 */
export function syncSaarReturns(input: {
  evidence: readonly ScannedFile[];
  rejected: readonly RejectedFile[];
  requests: readonly SaarRequest[];
  templateNames: readonly string[];
  rootName: string;
  digest: (file: ScannedFile) => FileDigest | undefined;
  /** The page's insidePermanentSaarArchive (evidence-storage cannot load here); SAAR history is never a request return. */
  inSaarArchive: (path: string) => boolean;
  /** True when this Sync's content check reads each SAAR-named file's form (the launcher scan; the browser scan does not). */
  formsChecked: boolean;
  /** Correctly named SAARs Sync would otherwise send to REWORK; they match by stored-copy hash only. */
  hashOnly?: readonly ScannedFile[] | undefined;
}): Map<string, SyncSaarReturn> {
  const found = new Map<string, SyncSaarReturn>();
  if (!input.requests.some(request => request.status === 'open')) return found;
  const byId = new Map(input.requests.map(request => [request.id, request]));
  const consider = (path: string, filename: string, evidence: SaarReturnEvidence, sha256?: string) => {
    if (!path || found.has(pathKey(path)) || insideArchiveTree(path) || input.inSaarArchive(path)) return;
    const match = saarRequestReturnMatch(filename, input.requests, input.templateNames, evidence);
    if (!match) return;
    found.set(pathKey(path), {
      id: `saar-return:${path}`,
      filename: fileName(path, filename),
      path,
      requestIds: match.requestIds,
      requests: match.requestIds.flatMap(id => {
        const request = byId.get(id);
        return request ? [saarRequestLabel(request)] : [];
      }),
      how: match.how,
      form: match.form,
      ...(sha256 ? {sha256} : {})
    });
  };
  for (const item of input.evidence) {
    const name = withoutReworkMarker(item.filename),
      organization = organizationFromFolderPath(item.path, input.rootName, identityFromFilename(name));
    if (!/\.pdf$/i.test(name) || !pdfFilenameNeedsRework(name, organization)) continue;
    const digest = input.digest(item),
      encrypted = !!item.encryptedPdf || !!digest?.encryptedPdf;
    consider(
      item.path,
      item.filename,
      {
        pdfSha256: digest?.pdfSha256,
        // A flattened (not fillable) form has no fields to read: it counts as not read, never as having no email.
        formRead: !!digest?.saarFields?.fillable && !encrypted,
        email: digest?.saarFields?.email,
        // Where the content check reads every SAAR-named file's form, a SAAR digest without fields means the read failed.
        unreadable:
          encrypted || (input.formsChecked && !!digest && !digest.saarFields && filenameMatchesKind(name, 'SAAR'))
      },
      digest?.containerSha256
    );
  }
  for (const item of input.hashOnly ?? []) {
    const digest = input.digest(item),
      sha = digest?.pdfSha256;
    // No file name and no form are passed: only identical bytes can match, never a copy name or a blank-form name.
    if (sha && /\.pdf$/i.test(item.filename)) consider(item.path, '', {pdfSha256: sha}, digest.containerSha256);
  }
  for (const item of input.rejected)
    if (item.path && /\.pdf$/i.test(item.filename)) consider(item.path, item.filename, {unreadable: true});
  return found;
}

/** The row text for a file Sync leaves for SAAR Requests. */
export function syncSaarReturnDetail(item: Pick<SyncSaarReturn, 'requests' | 'how' | 'form'>): string {
  const who =
    item.requests.length > 1
      ? `Matches more than one request: ${item.requests.join('; ')}.`
      : `SAAR request for ${item.requests[0] ?? 'an open request'}.`;
  const how =
    item.how === 'hash'
      ? ' Same file as a copy already stored on the request.'
      : item.how === 'blank-form'
        ? ' Returned blank DD 2875; its Official Email belongs to the request.'
        : ' RAPTOR copy name.';
  const form = item.form === 'unreadable' ? ' Could not read the form.' : '';
  return `${who}${how}${form}`;
}

/**
 * True when Move to New SAARs folder can move the file: a PDF directly in an organization folder of the local copy
 * (`Organizations/<ORG>/<file>.pdf`). Files in subfolders, which a Full Rescan or Legacy Import can list, stay put.
 */
export function syncSaarReturnMovable(item: Pick<SyncSaarReturn, 'path'>): boolean {
  return /^Organizations\/[^/]+\/[^/]+\.pdf$/i.test(item.path.replaceAll('\\', '/'));
}

/** Files here that an earlier Sync marked REWORK before Sync knew they belong to an open SAAR request. */
export function reworkMarkedSaarReturns<T extends Pick<SyncSaarReturn, 'filename' | 'path'>>(items: readonly T[]): T[] {
  return items.filter(item => hasReworkMarker(item.filename) && syncSaarReturnMovable(item));
}

/** The hint above the group while files an earlier Sync marked REWORK are still in it. */
export function syncSaarReworkHint(count: number): string {
  const one = count === 1;
  return `${one ? 'One file here was' : `${count} files here were`} marked REWORK by an earlier Sync. ${one ? 'It belongs' : 'They belong'} to an open SAAR request, so ${one ? 'it is' : 'they are'} not REWORK. Move ${one ? 'it' : 'them'} to the New SAARs folder; the REWORK_ prefix is dropped.`;
}
