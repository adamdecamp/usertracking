import {saarRequestLabel, type SaarRequest, type SaarRequestCopy} from '../domain/saar-requests.ts';
import type {Artifact, UserRecord} from '../domain/tracker-models.ts';
import {canonicalArtifactKind, canonicalManualEvidenceFilename} from '../filename-utils.ts';
import {normalizePrivilegedType} from '../privileged-type-utils.ts';
import type {SaarFormRequest} from './saar-form-setup.ts';
import {saarRequestUser} from './saar-ingest-link.ts';
import {endInProgress, type SaarUserPatch} from './saar-in-progress-lifecycle.ts';
import {isInProgressUser} from '../domain/user-account-status.ts';
import {decodeSaarCopyCleanupResponse} from '../infrastructure/launcher-response-decoders.ts';
import {decodeJsonResponse} from '../infrastructure/runtime-decoders.ts';

/** The copy with Part IV "Created By" signed: the newest one, since a request is complete only once that stage is signed. */
export function completedSaarCopy(request: SaarRequest): SaarRequestCopy | undefined {
  return [...request.copies].reverse().find(copy => copy.signedStages.includes('accountCreated'));
}

export type SaarCloseOutEvidence = {user: UserRecord; artifact: Artifact};

const lower = (value: string) => value.trim().toLowerCase();

/**
 * Where the completed SAAR is filed on the person's user record. An ingested SAAR is found by the evidence name the
 * link recorded; one the operator filed with Add User or the user's update is the newest SAAR stored after the
 * completed copy came in. Undefined until the SAAR is filed, so a request never closes on evidence that is not there.
 */
export function saarCloseOutEvidence(
  request: SaarRequest,
  users: readonly UserRecord[],
  systemId: string
): SaarCloseOutEvidence | undefined {
  const copy = completedSaarCopy(request),
    user = saarRequestUser(request, users, systemId);
  if (request.status !== 'open' || request.stage !== 'complete' || !copy || !user) return;
  const saars = user.artifacts.filter(artifact => canonicalArtifactKind(artifact.kind) === 'SAAR');
  if (copy.evidence) {
    const artifact = saars.find(item => lower(item.filename) === lower(copy.evidence!));
    return artifact && {user, artifact};
  }
  const received = Date.parse(copy.received),
    filed = saars
      .filter(item => !!item.storedAt && Date.parse(item.storedAt) >= received)
      .sort((left, right) => Date.parse(right.storedAt!) - Date.parse(left.storedAt!));
  return filed[0] && {user, artifact: filed[0]};
}

export type SaarCloseOut = {
  request: SaarRequest;
  /** For an In Progress user: the change that makes the record Active, saved with the closed request. */
  patch?: SaarUserPatch | undefined;
  audit: string;
  message: string;
};

/**
 * Closes a complete request against the SAAR filed on the user, recording which file and which user. Close Out is
 * the only thing that ends In Progress: an In Progress user becomes Active in the same save.
 */
export function closeSaarRequest(
  request: SaarRequest,
  evidence: SaarCloseOutEvidence,
  context: {now: string; actor: string}
): SaarCloseOut {
  if (request.status !== 'open' || request.stage !== 'complete')
    throw new Error('Only an open SAAR request with Part IV signed can be closed out.');
  const filename = evidence.artifact.filename.slice(0, 260),
    next: SaarRequest = {
      ...request,
      userId: evidence.user.id,
      status: 'closed',
      ended: context.now,
      endedBy: context.actor,
      closedArtifact: filename
    };
  const user = evidence.user,
    activated = isInProgressUser(user);
  return {
    request: next,
    ...(activated
      ? {patch: {update: {userId: user.id, apply: current => endInProgress(current, {...context, filename})}}}
      : {}),
    audit: `SAAR REQUEST CLOSED: ${saarRequestLabel(next)}; filed as ${filename}${evidence.artifact.sha256 ? `; SHA-256 ${evidence.artifact.sha256}` : ''}; user ${user.last}, ${user.first}${activated ? '; In Progress user now Active' : ''}; ${request.copies.length} cop${request.copies.length === 1 ? 'y' : 'ies'} in System\\SAAR In Progress\\${request.id} to be removed`,
    message: `The SAAR request for ${saarRequestLabel(next)} is closed. The completed SAAR is filed as ${filename}.${activated ? ` ${user.first} ${user.last} is now Active.` : ''}`
  };
}

const months = ['JAN', 'FEB', 'MAR', 'APR', 'MAY', 'JUN', 'JUL', 'AUG', 'SEP', 'OCT', 'NOV', 'DEC'];

/**
 * The name the completed copy carries into Add User or the user's update: the Document Renamer's SAAR name, dated the
 * way Sync dates a SAAR (the signed Part IV "Created By" date, else the request date, else the day the copy came in).
 * Add User takes the evidence date, name, organization and account type from this name.
 */
// A SAAR filename carries a privileged type only as letters and digits joined by hyphens, so "Domain Admin" is written
// DOMAIN-ADMIN. Written any other way, Add User could not read PRIV back and would open the user as General.
const handoffPrivilegedType = (value = '') =>
  normalizePrivilegedType(value)
    .replace(/[^A-Z0-9]+/g, '-')
    .replace(/^-+|-+$/g, '');

export function completedSaarHandoffName(
  request: SaarRequest,
  dates: {
    createdDate?: string | undefined;
    createdBySigned?: boolean | undefined;
    requestDate?: string | undefined;
  } = {}
): string {
  const valid = (value?: string) =>
    !!value && /^\d{4}-\d{2}-\d{2}/.test(value) && !Number.isNaN(Date.parse(`${value.slice(0, 10)}T00:00:00.000Z`));
  const iso = [
      dates.createdBySigned ? dates.createdDate : undefined,
      dates.requestDate,
      completedSaarCopy(request)?.received,
      request.created
    ]
      .find(valid)!
      .slice(0, 10),
    date = new Date(`${iso}T00:00:00.000Z`);
  const token = `${String(date.getUTCDate()).padStart(2, '0')}${months[date.getUTCMonth()]}${date.getUTCFullYear()}`;
  const canonical = canonicalManualEvidenceFilename({
    filename: `SAAR_${token}.pdf`,
    kind: 'SAAR',
    last: request.person.last,
    first: request.person.first,
    organization: request.person.organization,
    role: request.accountType === 'Privileged' ? 'PRIV' : 'GEN',
    privilegedType: handoffPrivilegedType(request.privilegedTypes[0])
  });
  const part = (value: string) =>
    value
      .replace(/[^A-Za-z0-9-]+/g, ' ')
      .trim()
      .replace(/\s+/g, '_')
      .slice(0, 40) || 'X';
  return canonical
    ? canonical.replace(/\.zip$/i, '')
    : `${part(request.person.last)}_${part(request.person.first)}_SAAR_${token}.pdf`;
}

/** Request IDs that were open in before but are not open in after: closed, cancelled or dropped from the list. */
export function endedSaarRequestIds(before: readonly SaarRequest[], after: readonly SaarRequest[]): string[] {
  const open = new Set(after.filter(request => request.status === 'open').map(request => request.id));
  return before.filter(request => request.status === 'open' && !open.has(request.id)).map(request => request.id);
}

/**
 * Asks the launcher to remove the in-progress copies of requests that are no longer open in the saved record. The
 * launcher reads the open requests from the saved database itself and keeps any folder written in the last hour.
 * Best effort: a failure leaves the copies for the next time.
 */
export async function removeEndedSaarCopies(send: SaarFormRequest): Promise<number> {
  try {
    const response = await send('saar-copy-cleanup', {method: 'POST'});
    if (!response.ok) return 0;
    return (await decodeJsonResponse(response, 'SAAR copy cleanup', decodeSaarCopyCleanupResponse)).removed;
  } catch {
    return 0;
  }
}
