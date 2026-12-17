import type {OrganizationContact} from './organization-contacts.ts';
import {saarStageKeys, type SaarStageKey} from './saar-stages.ts';
import {saarTemplateIdPattern} from './saar-templates.ts';
import {normalizePrivilegedTypes} from '../privileged-type-utils.ts';

/**
 * Manifest v11: SAAR (DD 2875) requests in progress, kept on the system record so they travel with the system's
 * manifest, its backups and its state hash. A request records who the SAAR is for, what access it asks for, which
 * stage it is waiting on, each returned copy, each Outlook draft prepared for it, and how it ended.
 */
export type SaarDesignationCode = 'MIL' | 'CIV' | 'CTR';
export type SaarAccountType = 'General' | 'Privileged';
export type SaarRequestStatus = 'open' | 'closed' | 'cancelled';
export type SaarRequestStage = SaarStageKey | 'complete';

export type SaarRequestPerson = {
  last: string;
  first: string;
  middle: string;
  organization: string;
  email: string;
  designation: SaarDesignationCode;
};
/** A copy of the form RAPTOR stored for the request: the pre-filled form, or a copy a signer returned. */
export type SaarRequestCopy = {
  filename: string;
  sha256: string;
  received: string;
  receivedBy: string;
  signedStages: SaarStageKey[];
  /** The filed evidence this copy was taken from, when Sync, Outlook intake or a manual add brought the SAAR in. */
  evidence?: string;
  /** Bytes stored, so an account-creation draft can stay within mail size limits. Absent on copies stored before it was kept. */
  size?: number;
  /**
   * The DD 2875 template the copy matched when it was added, so RAPTOR knows the request's form without reading the
   * copy again. Absent on copies added before it was kept.
   */
  matchedTemplateId?: string;
  /**
   * The SHA-256 of that template's blank PDF when the copy matched it. The template is trusted for this copy only while
   * it still has this SHA-256, so a later Replace is caught without comparing clocks of different computers.
   */
  matchedTemplateSha256?: string;
};
/** An Outlook draft RAPTOR opened to route the form to a signer. RAPTOR never sends it. */
export type SaarRequestDraft = {stage: SaarStageKey; to: string; at: string; by: string};
/**
 * The organization the system owner delegated account creation to. It creates the account, signs Part IV, and returns
 * the completed SAAR; RAPTOR routes the Part IV stage to this address and waits for the completed copy.
 */
export type SaarDelegation = {organization: string; email: string};

export type SaarRequest = {
  id: string;
  created: string;
  createdBy: string;
  /** The existing user this SAAR is for; absent for a new person until Close Out creates the user. */
  userId?: string;
  person: SaarRequestPerson;
  accountType: SaarAccountType;
  privilegedTypes: string[];
  justification: string;
  /** Absent when the system owner creates the account. */
  delegatedTo?: SaarDelegation;
  stage: SaarRequestStage;
  stageSince: string;
  copies: SaarRequestCopy[];
  drafts: SaarRequestDraft[];
  status: SaarRequestStatus;
  /** When and by whom the request was closed or cancelled, and why it was cancelled. */
  ended?: string;
  endedBy?: string;
  endReason?: string;
  /** The evidence filename Close Out filed the signed SAAR under. */
  closedArtifact?: string;
};

/** The launcher stores a SAAR copy of at most 25 MB. */
export const saarCopyByteLimit = 25 * 1024 * 1024;
export const saarRequestLimit = 2000,
  saarRequestCopyLimit = 50,
  saarRequestDraftLimit = 100,
  saarJustificationLimit = 2000;
const designations: readonly SaarDesignationCode[] = ['MIL', 'CIV', 'CTR'],
  accountTypes: readonly SaarAccountType[] = ['General', 'Privileged'],
  statuses: readonly SaarRequestStatus[] = ['open', 'closed', 'cancelled'];

type JsonRecord = Record<string, unknown>;
const record = (value: unknown): value is JsonRecord => !!value && typeof value === 'object' && !Array.isArray(value);
const hasControl = (value: string, allowNewlines: boolean) =>
  [...value].some(character => {
    const code = character.charCodeAt(0);
    return (code < 32 && !(allowNewlines && (code === 10 || code === 13 || code === 9))) || code === 127;
  });
const text = (value: unknown, max: number, allowEmpty = false, allowNewlines = false): value is string =>
  typeof value === 'string' &&
  value.length <= max &&
  (allowEmpty || value.trim().length > 0) &&
  !hasControl(value, allowNewlines);
const instant = (value: unknown): value is string => text(value, 50) && !Number.isNaN(Date.parse(value));
const email = (value: unknown): value is string =>
  text(value, 254) && /^[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}$/i.test(value);
const stage = (value: unknown): value is SaarStageKey => (saarStageKeys as readonly unknown[]).includes(value);

function decodePerson(value: unknown): SaarRequestPerson | undefined {
  if (
    !record(value) ||
    !text(value.last, 100) ||
    !text(value.first, 100) ||
    !text(value.middle, 10, true) ||
    !text(value.organization, 200) ||
    !email(value.email) ||
    !designations.includes(value.designation as SaarDesignationCode)
  )
    return;
  return {
    last: value.last,
    first: value.first,
    middle: value.middle,
    organization: value.organization,
    email: value.email,
    designation: value.designation as SaarDesignationCode
  };
}

function decodeCopy(value: unknown): SaarRequestCopy | undefined {
  if (
    !record(value) ||
    !text(value.filename, 180) ||
    typeof value.sha256 !== 'string' ||
    !/^[0-9a-f]{64}$/.test(value.sha256) ||
    !instant(value.received) ||
    !text(value.receivedBy, 500) ||
    !Array.isArray(value.signedStages) ||
    value.signedStages.length > saarStageKeys.length ||
    !value.signedStages.every(stage) ||
    new Set(value.signedStages).size !== value.signedStages.length
  )
    return;
  if (value.evidence !== undefined && !text(value.evidence, 260)) return;
  if (
    value.size !== undefined &&
    (!Number.isSafeInteger(value.size) || (value.size as number) < 1 || (value.size as number) > saarCopyByteLimit)
  )
    return;
  if (
    value.matchedTemplateId !== undefined &&
    (typeof value.matchedTemplateId !== 'string' || !saarTemplateIdPattern.test(value.matchedTemplateId))
  )
    return;
  if (
    value.matchedTemplateSha256 !== undefined &&
    (value.matchedTemplateId === undefined ||
      typeof value.matchedTemplateSha256 !== 'string' ||
      !/^[0-9a-f]{64}$/.test(value.matchedTemplateSha256))
  )
    return;
  return {
    filename: value.filename,
    sha256: value.sha256,
    received: value.received,
    receivedBy: value.receivedBy,
    signedStages: [...value.signedStages] as SaarStageKey[],
    ...(value.evidence !== undefined ? {evidence: value.evidence} : {}),
    ...(value.size !== undefined ? {size: value.size as number} : {}),
    ...(typeof value.matchedTemplateId === 'string' ? {matchedTemplateId: value.matchedTemplateId} : {}),
    ...(typeof value.matchedTemplateSha256 === 'string' ? {matchedTemplateSha256: value.matchedTemplateSha256} : {})
  };
}

function decodeDraft(value: unknown): SaarRequestDraft | undefined {
  if (!record(value) || !stage(value.stage) || !email(value.to) || !instant(value.at) || !text(value.by, 500)) return;
  return {stage: value.stage, to: value.to, at: value.at, by: value.by};
}

function decodeDelegation(value: unknown): SaarDelegation | undefined {
  if (!record(value) || !text(value.organization, 200) || !email(value.email) || Object.keys(value).length !== 2)
    return;
  return {organization: value.organization, email: value.email};
}

function decodeRequest(value: unknown): SaarRequest | undefined {
  if (
    !record(value) ||
    !text(value.id, 100) ||
    !instant(value.created) ||
    !text(value.createdBy, 500) ||
    (value.userId !== undefined && !text(value.userId, 100))
  )
    return;
  const person = decodePerson(value.person);
  if (!person) return;
  if (
    !accountTypes.includes(value.accountType as SaarAccountType) ||
    !Array.isArray(value.privilegedTypes) ||
    value.privilegedTypes.length > 50 ||
    !value.privilegedTypes.every(type => text(type, 200))
  )
    return;
  if ((value.accountType === 'General') !== (value.privilegedTypes.length === 0)) return;
  if (
    !text(value.justification, saarJustificationLimit, false, true) ||
    !(value.stage === 'complete' || stage(value.stage)) ||
    !instant(value.stageSince) ||
    !statuses.includes(value.status as SaarRequestStatus)
  )
    return;
  if (
    !Array.isArray(value.copies) ||
    value.copies.length > saarRequestCopyLimit ||
    !Array.isArray(value.drafts) ||
    value.drafts.length > saarRequestDraftLimit
  )
    return;
  const copies = value.copies.map(decodeCopy),
    drafts = value.drafts.map(decodeDraft);
  if (copies.some(copy => !copy) || drafts.some(draft => !draft)) return;
  const delegatedTo = value.delegatedTo === undefined ? undefined : decodeDelegation(value.delegatedTo);
  if (value.delegatedTo !== undefined && !delegatedTo) return;
  const open = value.status === 'open';
  if (
    open !== (value.ended === undefined) ||
    open !== (value.endedBy === undefined) ||
    (value.ended !== undefined && !instant(value.ended)) ||
    (value.endedBy !== undefined && !text(value.endedBy, 500))
  )
    return;
  if (value.endReason !== undefined && (value.status !== 'cancelled' || !text(value.endReason, 500))) return;
  if (
    (value.closedArtifact !== undefined) !== (value.status === 'closed') ||
    (value.closedArtifact !== undefined && !text(value.closedArtifact, 260))
  )
    return;
  return {
    id: value.id,
    created: value.created,
    createdBy: value.createdBy,
    ...(value.userId !== undefined ? {userId: value.userId} : {}),
    person,
    accountType: value.accountType as SaarAccountType,
    privilegedTypes: [...value.privilegedTypes] as string[],
    justification: value.justification,
    ...(delegatedTo ? {delegatedTo} : {}),
    stage: value.stage,
    stageSince: value.stageSince,
    copies: copies as SaarRequestCopy[],
    drafts: drafts as SaarRequestDraft[],
    status: value.status as SaarRequestStatus,
    ...(value.ended !== undefined ? {ended: value.ended} : {}),
    ...(value.endedBy !== undefined ? {endedBy: value.endedBy} : {}),
    ...(value.endReason !== undefined ? {endReason: value.endReason} : {}),
    ...(value.closedArtifact !== undefined ? {closedArtifact: value.closedArtifact} : {})
  };
}

/** Decodes a system's persisted SAAR requests strictly; undefined when any request is malformed or ids repeat. */
export function decodeSaarRequests(value: unknown): SaarRequest[] | undefined {
  if (!Array.isArray(value) || value.length > saarRequestLimit) return;
  const requests: SaarRequest[] = [],
    ids = new Set<string>();
  for (const item of value) {
    const request = decodeRequest(item);
    if (!request || ids.has(request.id)) return;
    ids.add(request.id);
    requests.push(request);
  }
  return requests;
}

export type NewSaarRequest = {
  userId?: string | undefined;
  person: SaarRequestPerson;
  accountType: SaarAccountType;
  privilegedTypes: string[];
  justification: string;
  delegatedTo?: SaarDelegation | undefined;
};

const oneLine = (value: string) => value.replace(/\s+/g, ' ').trim();

/** Problems that stop a request from being started, in the order the Start form shows its fields. */
export function newSaarRequestProblems(request: NewSaarRequest): string[] {
  const problems: string[] = [],
    person = request.person;
  if (!oneLine(person.last) || oneLine(person.last).length > 100)
    problems.push('Enter the last name (up to 100 characters).');
  if (!oneLine(person.first) || oneLine(person.first).length > 100)
    problems.push('Enter the first name (up to 100 characters).');
  if (oneLine(person.middle).length > 10) problems.push('Middle initial or name is up to 10 characters.');
  if (!oneLine(person.organization) || oneLine(person.organization).length > 200)
    problems.push('Choose the organization.');
  if (!email(oneLine(person.email))) problems.push('Enter the official email address.');
  if (!designations.includes(person.designation)) problems.push('Choose MIL, CIV or CTR.');
  if (request.accountType === 'Privileged' && !normalizePrivilegedTypes(request.privilegedTypes).length)
    problems.push('Choose at least one privileged account type.');
  if (
    request.delegatedTo &&
    (!oneLine(request.delegatedTo.organization) || oneLine(request.delegatedTo.organization).length > 200)
  )
    problems.push('Choose the organization that creates the account.');
  if (request.delegatedTo && !email(oneLine(request.delegatedTo.email)))
    problems.push('Enter the email address the delegated organization returns the completed SAAR from.');
  if (!request.justification.trim() || request.justification.length > saarJustificationLimit)
    problems.push(
      `Enter the justification for access (up to ${saarJustificationLimit.toLocaleString('en-US')} characters).`
    );
  return problems;
}

/** A new open request, waiting on the requester's signature. Throws with every problem when the input is incomplete. */
export function createSaarRequest(
  input: NewSaarRequest,
  context: {id: string; now: string; actor: string}
): SaarRequest {
  const problems = newSaarRequestProblems(input);
  if (problems.length) throw new Error(problems.join(' '));
  const person = input.person;
  return {
    id: context.id,
    created: context.now,
    createdBy: context.actor,
    ...(input.userId ? {userId: input.userId} : {}),
    person: {
      last: oneLine(person.last),
      first: oneLine(person.first),
      middle: oneLine(person.middle),
      organization: oneLine(person.organization),
      email: oneLine(person.email).toLowerCase(),
      designation: person.designation
    },
    accountType: input.accountType,
    // Spelled as the user record spells them (DEV, S-DTA), so the request and its record agree.
    privilegedTypes: input.accountType === 'Privileged' ? normalizePrivilegedTypes(input.privilegedTypes) : [],
    justification: input.justification.replace(/\r\n?/g, '\n').trim(),
    ...(input.delegatedTo
      ? {
          delegatedTo: {
            organization: oneLine(input.delegatedTo.organization),
            email: oneLine(input.delegatedTo.email).toLowerCase()
          }
        }
      : {}),
    stage: 'requester',
    stageSince: context.now,
    copies: [],
    drafts: [],
    status: 'open'
  };
}

/** Ends an open request without filing anything. */
export function cancelSaarRequest(
  request: SaarRequest,
  context: {now: string; actor: string; reason: string}
): SaarRequest {
  if (request.status !== 'open') throw new Error('Only an open SAAR request can be cancelled.');
  const reason = oneLine(context.reason);
  if (!reason || reason.length > 500)
    throw new Error('Enter why the SAAR request is cancelled (up to 500 characters).');
  return {...request, status: 'cancelled', ended: context.now, endedBy: context.actor, endReason: reason};
}

/**
 * Keeps a system's requests within the manifest limit by dropping the requests that ended longest ago; the audit log
 * keeps how each ended. Refuses when open requests alone would exceed the limit, so nothing in progress is lost.
 */
export function withinSaarRequestLimit(requests: readonly SaarRequest[]): {requests: SaarRequest[]; removed: number} {
  const excess = requests.length - saarRequestLimit;
  if (excess <= 0) return {requests: [...requests], removed: 0};
  const ended = requests
    .filter(request => request.status !== 'open')
    .sort((left, right) => Date.parse(left.ended ?? left.created) - Date.parse(right.ended ?? right.created));
  if (ended.length < excess)
    throw new Error(
      `This system already has ${saarRequestLimit.toLocaleString('en-US')} open SAAR requests. Close or cancel some before starting more.`
    );
  const removed = new Set(ended.slice(0, excess));
  return {requests: requests.filter(request => !removed.has(request)), removed: excess};
}

/** Whole days the request has waited on its current stage, for the tracker. */
export function daysAtSaarStage(request: SaarRequest, now: Date): number {
  return Math.max(0, Math.floor((now.getTime() - Date.parse(request.stageSince)) / 86_400_000));
}

/** The email a delegated organization returns SAARs from: its System Administrator, else its first contact with an email. */
export function delegationEmailFor(contacts: readonly OrganizationContact[], organization: string): string {
  const inOrganization = contacts.filter(contact => contact.organization.toLowerCase() === organization.toLowerCase()),
    email = (contact?: OrganizationContact) => contact?.methods.find(method => method.type === 'Email')?.value;
  return (
    email(inOrganization.find(contact => contact.position === 'System Administrator' && email(contact))) ??
    email(inOrganization.find(contact => !!email(contact))) ??
    ''
  );
}

/** Who the request is waiting on, in words for the tracker. */
export function saarRequestWaitingOn(request: SaarRequest, stageLabel: (stage: SaarStageKey) => string): string {
  if (request.status !== 'open') return request.status === 'closed' ? 'Closed' : 'Cancelled';
  if (request.stage === 'complete') return 'Ready to close out';
  if (request.stage === 'accountCreated' && request.delegatedTo)
    return `Waiting on ${request.delegatedTo.organization} to return the completed SAAR`;
  return stageLabel(request.stage);
}

export const saarRequestLabel = (request: SaarRequest) =>
  `${request.person.last}, ${request.person.first}${request.person.middle ? ` ${request.person.middle}` : ''} (${request.person.organization})`;

/** Days without a reply after which a request's signer is due a follow-up. */
export const saarFollowUpDays = 3;

/** The drafts prepared for the request's current stage since it reached that stage, oldest first. */
const draftsForStage = (request: SaarRequest, stage: SaarStageKey) =>
  request.drafts.filter(item => item.stage === stage && Date.parse(item.at) >= Date.parse(request.stageSince));

/** The first draft sent for this stage while the request has waited on it, so a later draft reads as a follow-up. */
export function firstSaarDraftForStage(request: SaarRequest, stage: SaarStageKey): SaarRequestDraft | undefined {
  return request.stage === stage ? draftsForStage(request, stage)[0] : undefined;
}

/** The latest draft for the stage the request waits on. */
export function lastSaarDraftForStage(request: SaarRequest): SaarRequestDraft | undefined {
  return request.stage === 'complete' ? undefined : draftsForStage(request, request.stage).at(-1);
}

/**
 * Whether the open request needs a nudge: it has waited on the same stage for saarFollowUpDays since the last draft for
 * that stage, or since it reached the stage when nothing has been sent yet.
 */
export function saarFollowUpDue(request: SaarRequest, now: Date): boolean {
  if (request.status !== 'open' || request.stage === 'complete') return false;
  const since = Date.parse(lastSaarDraftForStage(request)?.at ?? request.stageSince);
  return now.getTime() - since >= saarFollowUpDays * 86_400_000;
}

export type SaarQueueLine = {waitingOn: string; count: number; oldestDays: number; followUps: number};

/**
 * Open requests grouped by who they wait on, longest wait first, for the tracker's summary line. A window that words a
 * request's status or its follow-up differently passes its own, so the summary matches the list beside it.
 */
export function saarQueueSummary(
  requests: readonly SaarRequest[],
  now: Date,
  stageLabel: (stage: SaarStageKey) => string,
  wording: {
    waitingOn?: ((request: SaarRequest) => string) | undefined;
    followUpDue?: ((request: SaarRequest) => boolean) | undefined;
  } = {}
): SaarQueueLine[] {
  const {
    waitingOn: waitingOnFor = (request: SaarRequest) => saarRequestWaitingOn(request, stageLabel),
    followUpDue = (request: SaarRequest) => saarFollowUpDue(request, now)
  } = wording;
  const lines = new Map<string, SaarQueueLine>();
  for (const request of requests) {
    if (request.status !== 'open') continue;
    const waitingOn = waitingOnFor(request),
      line = lines.get(waitingOn) ?? {waitingOn, count: 0, oldestDays: 0, followUps: 0};
    line.count += 1;
    line.oldestDays = Math.max(line.oldestDays, daysAtSaarStage(request, now));
    if (followUpDue(request)) line.followUps += 1;
    lines.set(waitingOn, line);
  }
  return [...lines.values()].sort(
    (left, right) => right.oldestDays - left.oldestDays || left.waitingOn.localeCompare(right.waitingOn)
  );
}

/** The open request for this official email, if any, so one person never has two SAARs in flight. */
export function openSaarRequestFor(requests: readonly SaarRequest[], email: string): SaarRequest | undefined {
  const wanted = email.trim().toLowerCase();
  return requests.find(request => request.status === 'open' && request.person.email === wanted);
}
