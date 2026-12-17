import type {OrganizationContact} from '../domain/organization-contacts.ts';
import {
  firstSaarDraftForStage,
  lastSaarDraftForStage,
  saarFollowUpDue,
  saarRequestLabel,
  type SaarRequest
} from '../domain/saar-requests.ts';
import type {SaarFieldMap} from '../domain/saar-stages.ts';
import {decodeOperationReceipt} from '../infrastructure/portable-contracts.ts';
import {decodeJsonResponse} from '../infrastructure/runtime-decoders.ts';
import type {SaarFormRequest} from './saar-form-setup.ts';
import {saarCopyAttachmentName, suggestedSaarRecipient, withSaarDraft} from './saar-routing.ts';

/** Most SAARs one account-creation draft attaches; the launcher refuses more. */
export const maxSaarCopiesPerDraft = 25;
/** Most bytes of SAARs one draft carries, so it stays within common mail size limits; the launcher refuses over 50 MB. */
export const maxSaarDraftBytes = 20 * 1024 * 1024;
/** The size assumed for a copy stored before sizes were kept. */
export const assumedSaarCopyBytes = 2 * 1024 * 1024;

/** Bytes the request's latest copy adds to a draft. */
export function saarDraftBytes(request: SaarRequest): number {
  return request.copies.at(-1)?.size ?? assumedSaarCopyBytes;
}

/** The SAARs that go to one account creator in one Outlook draft. */
export type AccountCreationBatch = {
  key: string;
  to: string;
  organization: string;
  delegated: boolean;
  requests: SaarRequest[];
  bytes: number;
  /** False when an older copy without a recorded size was counted at the assumed 2 MB, so bytes is only an upper guess. */
  sizeKnown: boolean;
};

const lower = (value: string) => value.trim().toLowerCase();

/**
 * Groups every open request that has its approvals and has not yet been sent for account creation by who creates the
 * account: a delegated organization's return address, or the system owner's System Administrator contact. Each group
 * becomes one draft, split at 25 SAARs or about 20 MB of attachments. A group with no known recipient has a blank To for the operator to fill in;
 * requests already sent are followed up by accountCreationFollowUps.
 */
export function accountCreationBatches(
  requests: readonly SaarRequest[],
  contacts: readonly OrganizationContact[],
  systemOrganization: string
): AccountCreationBatch[] {
  const ready = requests.filter(
    request =>
      request.status === 'open' &&
      request.stage === 'accountCreated' &&
      request.copies.length > 0 &&
      !firstSaarDraftForStage(request, 'accountCreated')
  );
  return groupedBatches(
    ready,
    request => lower(suggestedSaarRecipient(request, 'accountCreated', contacts, systemOrganization)),
    systemOrganization
  );
}

/**
 * Requests sent for account creation that have had no reply for the follow-up period, grouped by the address the last
 * draft went to, so each account creator gets one follow-up with every SAAR still outstanding there.
 */
export function accountCreationFollowUps(
  requests: readonly SaarRequest[],
  now: Date,
  systemOrganization: string
): AccountCreationBatch[] {
  const due = requests.filter(
    request =>
      request.status === 'open' &&
      request.stage === 'accountCreated' &&
      request.copies.length > 0 &&
      !!firstSaarDraftForStage(request, 'accountCreated') &&
      saarFollowUpDue(request, now)
  );
  return groupedBatches(due, request => lower(lastSaarDraftForStage(request)?.to ?? ''), systemOrganization);
}

function groupedBatches(
  requests: readonly SaarRequest[],
  recipient: (request: SaarRequest) => string,
  systemOrganization: string
): AccountCreationBatch[] {
  const groups = new Map<string, {to: string; organization: string; delegated: boolean; requests: SaarRequest[]}>();
  for (const request of [...requests].sort(
    (left, right) => Date.parse(left.stageSince) - Date.parse(right.stageSince)
  )) {
    const to = recipient(request);
    const organization = request.delegatedTo?.organization ?? systemOrganization,
      key = to || `?${lower(organization)}`,
      group = groups.get(key) ?? {to, organization, delegated: !!request.delegatedTo, requests: []};
    group.requests.push(request);
    groups.set(key, group);
  }
  const batches: AccountCreationBatch[] = [];
  for (const [key, group] of [...groups.entries()].sort(
    ([, left], [, right]) => left.organization.localeCompare(right.organization) || left.to.localeCompare(right.to)
  )) {
    let part = 0,
      current: SaarRequest[] = [],
      bytes = 0;
    const close = () => {
      if (current.length)
        batches.push({
          key: `${key}#${part++}`,
          to: group.to,
          organization: group.organization,
          delegated: group.delegated,
          requests: current,
          bytes,
          sizeKnown: current.every(request => request.copies.at(-1)?.size !== undefined)
        });
      current = [];
      bytes = 0;
    };
    for (const request of group.requests) {
      const size = saarDraftBytes(request);
      if (current.length >= maxSaarCopiesPerDraft || (current.length > 0 && bytes + size > maxSaarDraftBytes)) close();
      current.push(request);
      bytes += size;
    }
    close();
  }
  return batches;
}

/** The latest copy of each request under a distinct attachment name, so two people with the same name never replace each other. */
export function accountCreationAttachments(
  requests: readonly SaarRequest[]
): {request: string; file: string; name: string; sha256: string}[] {
  const used = new Set<string>();
  return requests.map(request => {
    const latest = request.copies.at(-1);
    if (!latest) throw new Error(`${saarRequestLabel(request)} has no stored SAAR copy to send.`);
    const base = saarCopyAttachmentName(request, latest);
    let name = base;
    for (let index = 2; used.has(name.toLowerCase()); index++) name = base.replace(/\.pdf$/i, `_${index}.pdf`);
    used.add(name.toLowerCase());
    return {request: request.id, file: latest.filename, name, sha256: latest.sha256};
  });
}

/**
 * The Part IV field to name in a batch draft: only when every request's template uses the same field for Account
 * Created. A batch mixing forms that name it differently, or a request whose template is unknown, names none.
 */
export function sharedAccountCreatedField(maps: readonly (SaarFieldMap | undefined)[]): string | undefined {
  const names = new Set(maps.map(map => map?.accountCreated));
  const [only] = names;
  return names.size === 1 ? only : undefined;
}

export function accountCreationDraftMessage(
  requests: readonly SaarRequest[],
  systemName: string,
  fieldName?: string,
  followUp = false
) {
  const count = requests.length,
    people = `${count} ${count === 1 ? 'person' : 'people'}`;
  const subject = `${followUp ? 'Follow-up: ' : ''}SAARs for account creation on ${systemName}: ${people}`.slice(
    0,
    200
  );
  const sent = (request: SaarRequest) => {
    const first = firstSaarDraftForStage(request, 'accountCreated');
    return followUp && first ? `; first sent ${first.at.slice(0, 10)}` : '';
  };
  const lines = [
    ...(followUp
      ? [
          `This is a follow-up. RAPTOR has no completed SAAR back yet for the ${count === 1 ? 'request' : 'requests'} below.`,
          ''
        ]
      : []),
    `The attached SAAR${count === 1 ? '' : 's'} (DD 2875) for ${people} ${count === 1 ? 'has' : 'have'} every approval and ${count === 1 ? 'is' : 'are'} ready for account creation on ${systemName}:`,
    '',
    ...requests.map(
      request =>
        `- ${saarRequestLabel(request)}: ${request.person.email}, ${request.accountType}${request.privilegedTypes.length ? ` (${request.privilegedTypes.join(', ')})` : ''}${sent(request)}`
    ),
    '',
    `Please create each account, sign Part IV "Created By"${fieldName ? ` (the "${fieldName}" field)` : ''} on each SAAR, and reply with the completed SAARs attached. They can come back together or one at a time.`,
    '',
    'Please do not change fields that are already signed.'
  ];
  return {subject, body: lines.join('\n')};
}

/** Opens one Outlook draft to an account creator with every SAAR in the batch attached. RAPTOR never sends the message. */
export async function openAccountCreationDraft(
  send: SaarFormRequest,
  requests: readonly SaarRequest[],
  to: string,
  systemName: string,
  fieldName?: string,
  followUp = false
) {
  if (!/^[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}$/i.test(to.trim()))
    throw new Error('Enter the email address of the person who creates these accounts.');
  if (!requests.length || requests.length > maxSaarCopiesPerDraft)
    throw new Error(`A draft attaches 1 to ${maxSaarCopiesPerDraft} SAARs.`);
  const {subject, body} = accountCreationDraftMessage(requests, systemName, fieldName, followUp),
    saarCopies = accountCreationAttachments(requests);
  const response = await send('outlook-draft', {
    method: 'POST',
    headers: {'Content-Type': 'application/json'},
    body: JSON.stringify({to: to.trim(), subject, body, saarCopies})
  });
  return {
    receipt: await decodeJsonResponse(response, 'Outlook draft', decodeOperationReceipt),
    attachments: saarCopies
  };
}

/** Records the draft on every request it carried, with one audit line for the batch. */
export function withAccountCreationDraft(
  all: readonly SaarRequest[],
  sent: readonly SaarRequest[],
  to: string,
  context: {
    at: string;
    actor: string;
    organization: string;
    operationId?: string | undefined;
    followUp?: boolean | undefined;
    attachments: readonly {request: string; file: string}[];
  }
): {requests: SaarRequest[]; audit: string} {
  const ids = new Set(sent.map(request => request.id)),
    address = lower(to);
  const requests = all.map(request =>
    ids.has(request.id) ? withSaarDraft(request, 'accountCreated', address, context.at, context.actor) : request
  );
  // Audit lines are kept to 500 characters, so the people come last; each request also records the draft itself.
  const copies = sent
    .map(
      request =>
        `${saarRequestLabel(request)} copy ${context.attachments.find(item => item.request === request.id)?.file ?? '?'}`
    )
    .join(', ');
  return {
    requests,
    audit: `SAAR DRAFT PREPARED: Account Created${context.followUp ? '; follow-up' : ''}; ${sent.length} SAAR${sent.length === 1 ? '' : 's'} for ${context.organization}; to ${address}${context.operationId ? `; operation ${context.operationId}` : ''}; attached ${copies}`
  };
}
