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
  readReturnedSaarCopy,
  SaarFormMismatchError,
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
 */
export function ingestedSaarCandidates(
  requests: readonly SaarRequest[],
  users: readonly UserRecord[],
  systemId: string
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
      if (recorded.has(artifact.sha256) || recorded.has(`file:${lower(artifact.filename)}`)) continue;
      candidates.push({
        requestId: request.id,
        userId: user.id,
        artifact: artifact as IngestedSaarCandidate['artifact']
      });
    }
  }
  return candidates.sort((left, right) => Date.parse(left.artifact.storedAt) - Date.parse(right.artifact.storedAt));
}

export type IngestLinkResult = {request: SaarRequest; audit: string; message: string};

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
  const read = await readReturnedSaarCopy(bytes, templates, request),
    stored = await storeSaarCopy(send, request, bytes);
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
  for (const candidate of ingestedSaarCandidates(requests, input.users, input.systemId)) {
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
      // A filed SAAR on a form no template matches stays a candidate; it is remembered so it is not read again each
      // time SAAR Requests opens, and the message says how it stops.
      if (caught instanceof SaarFormMismatchError) unmatchedCandidates.set(unmatchedKey, caught.message);
      skipped.push(
        `${candidate.artifact.filename}: ${caught instanceof Error ? caught.message : 'it could not be read.'}${caught instanceof SaarFormMismatchError ? unmatchedNote : ''}`
      );
    }
  }
  return {requests, linked, skipped};
}
