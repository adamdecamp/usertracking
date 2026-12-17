import {sha256Bytes} from '../backup-utils.ts';
import {saarRequestLabel, type SaarRequest} from '../domain/saar-requests.ts';
import {saarStageLabels} from '../domain/saar-stages.ts';
import type {SaarTemplateSet} from '../domain/saar-templates.ts';
import type {Artifact, UserRecord} from '../domain/tracker-models.ts';
import {inspectEvidenceBytes} from '../evidence-validation.ts';
import {canonicalArtifactKind} from '../filename-utils.ts';
import {withSaarAuditBatch, type SaarBatchSaves} from './saar-batch-audit.ts';
import type {SaarFormRequest} from './saar-form-setup.ts';
import {
  assertNotOlderCopy,
  readReturnedSaarCopy,
  SaarFormMismatchError,
  SaarOlderCopyError,
  saarTemplateAudit,
  saarTemplateMessage,
  storeSaarCopy,
  withReturnedSaarCopy
} from './saar-routing.ts';

/** An ingested SAAR that may belong to an open request: filed on the request's person after the request started. */
export type IngestedSaarCandidate = {
  requestId: string;
  userId: string;
  artifact: Artifact & {path: string; sha256: string; storedAt: string};
};

const lower = (value: string) => value.trim().toLowerCase();

/** The person's user record: the user the request names, else the one active user in the system with that official email. */
export function saarRequestUser(
  request: SaarRequest,
  users: readonly UserRecord[],
  systemId: string
): UserRecord | undefined {
  if (request.userId) return users.find(user => user.id === request.userId && user.systemId === systemId);
  const matches = users.filter(
    user => user.systemId === systemId && !user.disabled && lower(user.email) === lower(request.person.email)
  );
  return matches.length === 1 ? matches[0] : undefined;
}

/**
 * SAARs that Sync, Outlook intake or a manual add filed on each open request's person and that the request has not
 * recorded yet. Only SAARs stored after the request started count, so a person's earlier SAAR never moves a new request.
 * A request that is already complete is left to Close Out, which files and finds its SAAR itself.
 *
 * A filed SAAR is usually a .pdf.zip, so its recorded hash never equals a copy's PDF hash. When the caller knows the
 * hash of the PDF inside a filed SAAR (the local receipt's pdfSha256), `filedPdfSha256` returns it, and a SAAR whose
 * PDF is already a copy on the request is not offered again.
 */
export function ingestedSaarCandidates(
  requests: readonly SaarRequest[],
  users: readonly UserRecord[],
  systemId: string,
  filedPdfSha256: (artifact: Artifact) => string | undefined = () => undefined
): IngestedSaarCandidate[] {
  const candidates: IngestedSaarCandidate[] = [];
  for (const request of requests) {
    if (request.status !== 'open' || request.stage === 'complete') continue;
    const user = saarRequestUser(request, users, systemId);
    if (!user) continue;
    const recorded = new Set(
        request.copies.flatMap(copy => [copy.sha256, ...(copy.evidence ? [`file:${lower(copy.evidence)}`] : [])])
      ),
      started = Date.parse(request.created);
    for (const artifact of user.artifacts) {
      if (
        canonicalArtifactKind(artifact.kind) !== 'SAAR' ||
        !artifact.path ||
        !artifact.sha256 ||
        !artifact.storedAt ||
        Number.isNaN(Date.parse(artifact.storedAt)) ||
        Date.parse(artifact.storedAt) < started
      )
        continue;
      const pdfSha256 = lower(filedPdfSha256(artifact) ?? '');
      if (
        recorded.has(artifact.sha256) ||
        (pdfSha256 && recorded.has(pdfSha256)) ||
        recorded.has(`file:${lower(artifact.filename)}`)
      )
        continue;
      candidates.push({
        requestId: request.id,
        userId: user.id,
        artifact: artifact as IngestedSaarCandidate['artifact']
      });
    }
  }
  return candidates.sort((left, right) => Date.parse(left.artifact.storedAt) - Date.parse(right.artifact.storedAt));
}

/**
 * Records the evidence name a stored copy was filed under, so Close Out and the ingest check find the filed SAAR by
 * name. A copy that already names its evidence keeps it. Returns the request unchanged when the copy is not on it.
 */
export function withCopyEvidence(request: SaarRequest, copyFilename: string, evidence: string): SaarRequest {
  const name = evidence.slice(0, 260);
  if (!name.trim() || !request.copies.some(copy => copy.filename === copyFilename && !copy.evidence)) return request;
  return {
    ...request,
    copies: request.copies.map(copy =>
      copy.filename === copyFilename && !copy.evidence ? {...copy, evidence: name} : copy
    )
  };
}

export type IngestLinkResult = {request: SaarRequest; audit: string; message: string};

/** A filed SAAR whose PDF is already a copy on the request that names other filed evidence. */
export class SaarCopyAlreadyFiledError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'SaarCopyAlreadyFiledError';
  }
}

/**
 * Links one ingested SAAR to its request: reads the filed evidence, checks it is the hash Sync recorded, that it is one
 * of this system's DD 2875 templates and this person's SAAR, keeps a copy with the request, and moves the request to the first unsigned stage.
 */
export async function linkIngestedSaar(
  send: SaarFormRequest,
  request: SaarRequest,
  candidate: IngestedSaarCandidate,
  templates: SaarTemplateSet,
  readEvidence: (path: string, name: string) => Promise<Uint8Array>,
  at: string,
  by: string
): Promise<IngestLinkResult> {
  const {artifact} = candidate,
    filed = await readEvidence(artifact.path, artifact.filename);
  // Sync records the hash of the file as stored, usually a .pdf.zip; the request keeps the SAAR PDF inside it.
  if ((await sha256Bytes(filed)) !== artifact.sha256.toLowerCase())
    throw new Error(`${artifact.filename} no longer matches the SHA-256 recorded when it was filed.`);
  let bytes: Uint8Array;
  try {
    bytes = inspectEvidenceBytes(artifact.filename, filed).pdfBytes;
  } catch (caught) {
    throw new Error(
      `${artifact.filename} could not be opened: ${caught instanceof Error ? caught.message : 'it is not a PDF or a ZIP with one PDF.'}`
    );
  }
  // The PDF may already be a copy on the request, for example one added from a New SAARs folder and then filed on the
  // user record: link the filed name to that copy instead of storing the same SAAR twice.
  const pdfSha256 = await sha256Bytes(bytes),
    same = request.copies.find(copy => copy.sha256 === pdfSha256);
  if (same) {
    if (same.evidence)
      throw new SaarCopyAlreadyFiledError(
        `It is already copy ${same.filename} of the request, filed as ${same.evidence}.`
      );
    // Tie the request to its user as the normal link does, so it no longer depends on the email lookup alone.
    const linked = withCopyEvidence(request, same.filename, artifact.filename),
      next = linked.userId ? linked : {...linked, userId: candidate.userId};
    return {
      request: next,
      audit: `SAAR INGESTED ALREADY STORED: ${saarRequestLabel(next)}; ${artifact.filename.slice(0, 180)} is copy ${same.filename}; SHA-256 ${pdfSha256}; no new copy stored`,
      message: `${artifact.filename} is copy ${same.filename} of ${saarRequestLabel(next)}, which RAPTOR already holds. No second copy was stored.`
    };
  }
  const read = await readReturnedSaarCopy(bytes, templates, request);
  assertNotOlderCopy(request, read);
  const stored = await storeSaarCopy(send, request, bytes);
  const next = withReturnedSaarCopy(request, stored, read, at, by, {
    evidence: artifact.filename,
    userId: candidate.userId
  });
  const signed =
      next.copies
        .at(-1)!
        .signedStages.map(stage => saarStageLabels[stage])
        .join(', ') || 'no mapped signature',
    now = next.stage === 'complete' ? 'ready to close out' : `waiting on ${saarStageLabels[next.stage]}`;
  return {
    request: next,
    audit: `SAAR INGESTED LINKED: ${saarRequestLabel(next)}; ${artifact.filename.slice(0, 180)} stored as ${stored.filename}; SHA-256 ${stored.sha256}; signed: ${signed}; now ${now}${saarTemplateAudit(read)}`,
    message: `${artifact.filename} was linked to ${saarRequestLabel(next)}. Signed: ${signed}. The request is ${now}.${saarTemplateMessage(read)}`
  };
}

/** How a skip message for a copy older than one on the request, or already filed, stops; nothing for a one-off failure. */
function repeatHint(caught: unknown): string {
  if (caught instanceof SaarOlderCopyError || caught instanceof SaarCopyAlreadyFiledError)
    return ' RAPTOR checks it again each time SAAR Requests opens; this message stops once the request is complete or closed.';
  return '';
}

/**
 * Filed SAARs on a form none of the system's templates matched, by the file's SHA-256 and the template set, with the
 * reason. Such a file is not downloaded and read again until a template is added or replaced, or RAPTOR restarts.
 */
const unmatchedCandidates = new Map<string, string>();
const unmatchedNote =
  ' RAPTOR reads it again once a DD 2875 form is added or replaced, or after RAPTOR restarts; this message stops once its blank form is added and it is linked.';

type IngestLinkInput = {
  send: SaarFormRequest;
  requests: readonly SaarRequest[];
  users: readonly UserRecord[];
  systemId: string;
  templates: SaarTemplateSet;
  readEvidence: (path: string, name: string) => Promise<Uint8Array>;
  now: () => Date;
  actor: string;
  /** The hash of the PDF inside a filed SAAR, when this computer's receipt records it. */
  filedPdfSha256?: (artifact: Artifact) => string | undefined;
};

/**
 * Links every candidate in order, one request at a time, and reports the ones that could not be linked. Each link is
 * saved locally before the next; the audit lines are written in chunks of ten and when the run ends (see saar-batch-audit.ts).
 */
export async function linkIngestedSaars(input: IngestLinkInput & {saves: SaarBatchSaves}) {
  return withSaarAuditBatch(input.saves, apply => linkCandidates(input, apply));
}

async function linkCandidates(
  input: IngestLinkInput,
  apply: (requests: SaarRequest[], audit: string) => Promise<void>
) {
  let requests = [...input.requests];
  const linked: string[] = [],
    skipped: string[] = [],
    templateSet = input.templates.templates.map(item => `${item.id}:${item.sha256}`).join(',');
  for (const candidate of ingestedSaarCandidates(requests, input.users, input.systemId, input.filedPdfSha256)) {
    const request = requests.find(item => item.id === candidate.requestId);
    if (!request || request.status !== 'open') continue;
    const unmatchedKey = `${candidate.artifact.sha256.toLowerCase()}|${templateSet}`,
      unmatched = unmatchedCandidates.get(unmatchedKey);
    if (unmatched !== undefined) {
      skipped.push(`${candidate.artifact.filename}: ${unmatched}${unmatchedNote}`);
      continue;
    }
    try {
      const result = await linkIngestedSaar(
        input.send,
        request,
        candidate,
        input.templates,
        input.readEvidence,
        input.now().toISOString(),
        input.actor
      );
      const next = requests.map(item => (item.id === result.request.id ? result.request : item));
      await apply(next, result.audit);
      requests = next;
      linked.push(result.message);
    } catch (caught) {
      // A refused filed SAAR stays a candidate, because the request records nothing about it. A form no template
      // matches is remembered so it is not read again each time SAAR Requests opens; a copy older than one on the
      // request, or one already filed under another name, is checked again each time. The message says how it stops.
      if (caught instanceof SaarFormMismatchError) unmatchedCandidates.set(unmatchedKey, caught.message);
      skipped.push(
        `${candidate.artifact.filename}: ${caught instanceof Error ? caught.message : 'it could not be read.'}${caught instanceof SaarFormMismatchError ? unmatchedNote : repeatHint(caught)}`
      );
    }
  }
  return {requests, linked, skipped};
}
