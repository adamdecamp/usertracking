import {
  createSaarRequest,
  openSaarRequestFor,
  saarRequestLabel,
  type NewSaarRequest,
  type SaarRequest,
  type SaarRequestPerson
} from '../domain/saar-requests.ts';
import {nextSaarStage, saarStageLabels, signedSaarStages, type SaarStageKey} from '../domain/saar-stages.ts';
import type {SaarTemplateSet} from '../domain/saar-templates.ts';
import type {UserRecord} from '../domain/tracker-models.ts';
import type {SaarFormRequest} from './saar-form-setup.ts';
import {
  linkStartedSaarRequest,
  saarStartIdentity,
  type SaarStartIdentity,
  type SaarUserPatch
} from './saar-in-progress-lifecycle.ts';
import {
  assertNotOlderCopy,
  readSaarCopyForm,
  saarTemplateAudit,
  saarTemplateMessage,
  storeSaarCopy,
  withReturnedSaarCopy,
  type ReturnedSaarCopy
} from './saar-routing.ts';

/** A SAAR that reached the operator partly signed, read before a request exists for it. */
export type ReceivedSaar = {
  copy: ReturnedSaarCopy;
  /** What the form says about the person, for the operator to confirm. */
  person: SaarRequestPerson;
  /** The organization the form names when it is not one RAPTOR already knows, so the operator can choose the right one. */
  formOrganization?: string;
  userId?: string;
  signedStages: SaarStageKey[];
  next: SaarStageKey | 'complete';
};

const lower = (value: string) => value.trim().toLowerCase();

/**
 * Reads a received SAAR: the person, their designation, and which stages are already signed. Matches the form's
 * organization to one RAPTOR knows, and the person to the one active user in the system with that official email.
 */
export async function readReceivedSaar(
  bytes: Uint8Array,
  templates: SaarTemplateSet,
  context: {users: readonly UserRecord[]; systemId: string; organizations: readonly string[]}
): Promise<ReceivedSaar> {
  return receivedSaarFromForm(await readSaarCopyForm(bytes, templates), context);
}

/** The received SAAR from a form already read, so a caller that has read it does not read the PDF again. */
export function receivedSaarFromForm(
  {copy, form, map}: Pick<Awaited<ReturnType<typeof readSaarCopyForm>>, 'copy' | 'form' | 'map'>,
  context: {users: readonly UserRecord[]; systemId: string; organizations: readonly string[]}
): ReceivedSaar {
  if (!copy.email)
    throw new Error(
      'RAPTOR could not read the official email address on this SAAR. Check that it is the filled-in form, not a scan or a flattened copy.'
    );
  const matches = context.users.filter(
      user => user.systemId === context.systemId && !user.disabled && lower(user.email) === copy.email
    ),
    user = matches.length === 1 ? matches[0] : undefined;
  const named = form?.organization?.trim() ?? '',
    known = context.organizations.find(item => lower(item) === lower(named));
  const person: SaarRequestPerson = user
    ? {
        last: user.last,
        first: user.first,
        middle: user.middle,
        organization: user.organization,
        email: copy.email,
        designation: form?.designation ?? ('' as SaarRequestPerson['designation'])
      }
    : {
        last: form?.identity?.last ?? '',
        first: form?.identity?.first ?? '',
        middle: form?.identity?.middle ?? '',
        organization: known ?? '',
        email: copy.email,
        designation: form?.designation ?? ('' as SaarRequestPerson['designation'])
      };
  return {
    copy,
    person,
    ...(named && !known && !user ? {formOrganization: named.slice(0, 200)} : {}),
    ...(user ? {userId: user.id} : {}),
    signedStages: signedSaarStages(map, copy.signedFieldNames, copy.formFieldOrder),
    next: nextSaarStage(map, copy.signedFieldNames, copy.formFieldOrder)
  };
}

export type ReceivedStartResult = {
  request: SaarRequest;
  /** The In Progress record (or the linked record with no Official Email) saved with the request. */
  patch?: SaarUserPatch | undefined;
  audit: string;
  message: string;
};

/**
 * Starts a request from a received SAAR: records it, keeps the PDF as the request's first copy, and moves it straight to
 * the first unsigned stage, usually the Information Owner / PM. Refuses a second open request for the same person.
 * The identity check runs first: a new person gets an In Progress record in the same save as the request, and an
 * Active record with no Official Email is linked only when the operator chose "Use this record" (`adopt`).
 */
export async function startFromReceivedSaar(
  send: SaarFormRequest,
  input: NewSaarRequest,
  received: ReceivedSaar,
  existing: readonly SaarRequest[],
  context: {
    id: string;
    now: string;
    actor: string;
    filename: string;
    users: readonly UserRecord[];
    systemId: string;
    userId: string;
    adopt?: boolean | undefined;
  }
): Promise<ReceivedStartResult> {
  const open = openSaarRequestFor(existing, input.person.email);
  if (open)
    throw new Error(
      `${saarRequestLabel(open)} already has an open SAAR request. Add this PDF to that request with Add Signed Copy instead.`
    );
  const request = createSaarRequest(input, context);
  if (received.copy.email !== request.person.email)
    throw new Error(
      `This SAAR is for ${received.copy.email}, not ${request.person.email}. Keep the official email the form shows.`
    );
  assertNotOlderCopy(request, received.copy);
  const identity: SaarStartIdentity = saarStartIdentity(input, context.users, context.systemId);
  if (identity.kind === 'adopt' && !context.adopt) throw new Error(adoptOfferText(identity.user));
  const linked = linkStartedSaarRequest(request, identity, context.users, context.systemId, context),
    stored = await storeSaarCopy(send, linked.request, received.copy.bytes),
    next = withReturnedSaarCopy(linked.request, stored, received.copy, context.now, context.actor);
  const signed =
      next.copies
        .at(-1)!
        .signedStages.map(stage => saarStageLabels[stage])
        .join(', ') || 'no mapped signature',
    now = next.stage === 'complete' ? 'ready to close out' : `waiting on ${saarStageLabels[next.stage]}`;
  const access = next.accountType === 'Privileged' ? `Privileged (${next.privilegedTypes.join(', ')})` : 'General',
    creator = next.delegatedTo
      ? `delegated to ${next.delegatedTo.organization} (${next.delegatedTo.email})`
      : 'created by the system owner';
  return {
    request: next,
    ...(linked.patch ? {patch: linked.patch} : {}),
    audit: `SAAR REQUEST STARTED FROM RECEIVED SAAR: ${saarRequestLabel(next)}; ${next.person.designation}; ${access}; account ${creator}${linked.audit}; ${context.filename.slice(0, 120)} stored as ${stored.filename}; SHA-256 ${stored.sha256}; signed: ${signed}; now ${now}${saarTemplateAudit(received.copy)}`,
    message: `The SAAR request for ${saarRequestLabel(next)} is started from ${context.filename}. Signed: ${signed}. The request is ${now}.${linked.message}${saarTemplateMessage(received.copy)}`
  };
}

/** The offer shown when an Active record with no Official Email has the person's name and organization. */
export function adoptOfferText(user: Pick<UserRecord, 'last' | 'first' | 'organization'>): string {
  return `${user.last}, ${user.first} (${user.organization}) already has an Active user record with no Official Email. Choose Use This Record and Start to give it this email and make it In Progress for this request.`;
}
