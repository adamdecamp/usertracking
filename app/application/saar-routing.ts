import {sha256Bytes} from '../backup-utils.ts';
import type {OrganizationContact} from '../domain/organization-contacts.ts';
import {noticePolicyFor, type OrganizationNoticePolicy} from '../domain/organization-notice-policy.ts';
import {
  firstSaarDraftForStage,
  saarRequestLabel,
  type SaarRequest,
  type SaarRequestCopy
} from '../domain/saar-requests.ts';
import {
  nextSaarStage,
  saarStageLabels,
  signedSaarStages,
  type SaarFieldMap,
  type SaarStageKey
} from '../domain/saar-stages.ts';
import {
  defaultSaarTemplate,
  matchSaarTemplate,
  saarTemplateLabel,
  type SaarTemplate,
  type SaarTemplateSet
} from '../domain/saar-templates.ts';
import {saarCopyNamePrefix} from '../domain/saar-request-returns.ts';
import {decodeOperationReceipt} from '../infrastructure/portable-contracts.ts';
import {decodeJsonResponse} from '../infrastructure/runtime-decoders.ts';
import {readSaarSignatureFields, type SaarFormFields} from '../saar-form-utils.ts';
import type {SaarFormRequest} from './saar-form-setup.ts';

const lower = (value: string) => value.trim().toLowerCase();
const contactEmail = (contacts: readonly OrganizationContact[], organization: string, positions: readonly string[]) => {
  for (const position of positions) {
    const contact = contacts.find(
      item =>
        lower(item.organization) === lower(organization) &&
        item.position === position &&
        item.methods.some(method => method.type === 'Email')
    );
    if (contact) return contact.methods.find(method => method.type === 'Email')!.value;
  }
  return '';
};

/** Contact positions that usually sign each stage, checked in order, for the suggested recipient. */
const stagePositions: Record<SaarStageKey, readonly string[]> = {
  requester: [],
  supervisor: ['Program Manager'],
  informationOwner: ['Program Manager'],
  isso: ['ISSM', 'ISSO'],
  securityManager: ['CPSO/FSO/GSSO'],
  accountCreated: ['System Administrator']
};

/**
 * Who the Outlook draft for a stage is suggested to go to; the operator can change it. The requester signs first; a
 * delegated organization signs Part IV at its return address; other stages use the person's organization contacts
 * (the system owner's organization for Part IV).
 */
export function suggestedSaarRecipient(
  request: SaarRequest,
  stage: SaarStageKey,
  contacts: readonly OrganizationContact[],
  systemOrganization: string,
  noticePolicies: readonly OrganizationNoticePolicy[] = []
): string {
  // An organization that asked for its users not to be emailed directly gets the requester's draft at its group email.
  if (stage === 'requester')
    return noticePolicyFor(noticePolicies, request.person.organization)?.groupEmails[0] ?? request.person.email;
  if (stage === 'accountCreated')
    return request.delegatedTo?.email ?? contactEmail(contacts, systemOrganization, stagePositions.accountCreated);
  return contactEmail(contacts, request.person.organization, stagePositions[stage]);
}

/** The attachment name signers see for a stored copy: the person's name, the stage it is for, and the copy number. */
export function saarCopyAttachmentName(request: SaarRequest, copy: SaarRequestCopy): string {
  return `${saarCopyNamePrefix(request.person)}${copy.filename}`;
}

export function saarDraftMessage(request: SaarRequest, stage: SaarStageKey, systemName: string, fieldName?: string) {
  const who = saarRequestLabel(request),
    label = saarStageLabels[stage],
    earlier = firstSaarDraftForStage(request, stage);
  const subject =
    `${earlier ? 'Follow-up: ' : ''}SAAR for ${who}: ${stage === 'accountCreated' ? 'account creation' : `${label} signature`} needed`.slice(
      0,
      200
    );
  const lines =
    stage === 'requester'
      ? [
          `A SAAR (DD 2875) for ${systemName} access is attached for ${request.person.first} ${request.person.last}.`,
          '',
          `Please complete your part of the form, sign it digitally with your CAC${fieldName ? ` in the "${fieldName}" field` : ''}, and reply with the signed PDF attached.`,
          '',
          `Requested access: ${request.accountType}${request.privilegedTypes.length ? ` (${request.privilegedTypes.join(', ')})` : ''}.`
        ]
      : stage === 'accountCreated' && request.delegatedTo
        ? [
            `The attached SAAR (DD 2875) for ${who} is ready for account creation on ${systemName}.`,
            '',
            `Please create the account, sign Part IV "Created By"${fieldName ? ` (the "${fieldName}" field)` : ''}, and reply with the completed SAAR attached.`
          ]
        : stage === 'accountCreated'
          ? [
              `The attached SAAR (DD 2875) for ${who} has every approval and is ready for account creation on ${systemName}.`,
              '',
              `Please create the account, sign Part IV "Created By"${fieldName ? ` (the "${fieldName}" field)` : ''}, and reply with the completed SAAR attached.`
            ]
          : [
              `The attached SAAR (DD 2875) for ${who} needs the ${label} signature for ${systemName} access.`,
              '',
              `Please review it, sign digitally with your CAC${fieldName ? ` in the "${fieldName}" field` : ''}, and reply with the signed PDF attached.`
            ];
  const followUp = earlier ? [`This is a follow-up to the request first sent ${earlier.at.slice(0, 10)}.`, ''] : [];
  return {
    subject,
    body: [...followUp, ...lines, '', 'Please do not change fields that are already signed.'].join('\n')
  };
}

/**
 * Opens an Outlook draft for one stage. The first draft attaches the system's default blank DD 2875; later drafts attach the
 * latest stored copy, so each signer receives the earlier signatures. RAPTOR never sends the message.
 */
export async function openSaarDraft(
  send: SaarFormRequest,
  request: SaarRequest,
  stage: SaarStageKey,
  to: string,
  systemName: string,
  fieldName?: string
) {
  if (!/^[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}$/i.test(to.trim()))
    throw new Error('Enter the email address of the person who signs this stage.');
  const latest = request.copies.at(-1),
    {subject, body} = saarDraftMessage(request, stage, systemName, fieldName);
  const attachment = latest
    ? {
        saarRequest: request.id,
        saarFile: latest.filename,
        saarAttachmentName: saarCopyAttachmentName(request, latest),
        saarSha256: latest.sha256
      }
    : {templateTypes: ['saar-form']};
  const response = await send('outlook-draft', {
    method: 'POST',
    headers: {'Content-Type': 'application/json'},
    body: JSON.stringify({to: to.trim(), subject, body, ...attachment})
  });
  return decodeJsonResponse(response, 'Outlook draft', decodeOperationReceipt);
}

/** Records a prepared draft on the request, keeping the newest 100. */
export function withSaarDraft(
  request: SaarRequest,
  stage: SaarStageKey,
  to: string,
  at: string,
  by: string
): SaarRequest {
  return {...request, drafts: [...request.drafts, {stage, to: lower(to), at, by}].slice(-100)};
}

export type ReturnedSaarCopy = {
  bytes: Uint8Array;
  signedFieldNames: string[];
  formFieldOrder: string[];
  email?: string;
  /** The signature map of the template this copy matched; its stages are read with it. */
  map: SaarFieldMap;
  /** The matched template, with the SHA-256 of its blank PDF. */
  template: {id: string; label: string; filename: string; sha256: string};
  /** True when the system keeps more than one template, so confirmations name the one used. */
  severalTemplates: boolean;
};

/** "; read with template …" for audit lines when the system keeps more than one template, else nothing. */
export const saarTemplateAudit = (copy: ReturnedSaarCopy) =>
  copy.severalTemplates ? `; read with template ${copy.template.label} (Template\\${copy.template.filename})` : '';

/** " It was read with template …." for confirmations when the system keeps more than one template, else nothing. */
export const saarTemplateMessage = (copy: ReturnedSaarCopy) =>
  copy.severalTemplates ? ` It was read with template ${copy.template.label}.` : '';

/** A PDF that is none of the system's DD 2875 templates. */
export class SaarFormMismatchError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'SaarFormMismatchError';
  }
}

/** Reads a returned copy: which signature fields are signed and whose SAAR it is. Refuses a different form or person. */
export async function readReturnedSaarCopy(
  bytes: Uint8Array,
  templates: SaarTemplateSet,
  request: SaarRequest
): Promise<ReturnedSaarCopy> {
  const {copy} = await readSaarCopyForm(bytes, templates);
  if (copy.email && copy.email !== lower(request.person.email))
    throw new Error(
      `This SAAR is for ${copy.email}, not ${request.person.email}. Choose the copy for ${saarRequestLabel(request)}.`
    );
  return copy;
}

/**
 * Reads any SAAR PDF against this system's DD 2875 templates: which template it is, its signature fields, which are
 * signed, and the person fields it holds. A PDF that matches no template, or more than one that would read its stages
 * differently, is refused; RAPTOR never guesses.
 */
export async function readSaarCopyForm(
  bytes: Uint8Array,
  templates: SaarTemplateSet
): Promise<{copy: ReturnedSaarCopy; form?: SaarFormFields; template: SaarTemplate; map: SaarFieldMap}> {
  if (!bytes.length || bytes.length > 25 * 1024 * 1024) throw new Error('Choose a signed SAAR PDF of up to 25 MB.');
  if (!templates.templates.length)
    throw new Error("Set up this system's DD 2875 form in System Tools > DD 2875 Form first.");
  // Both reads run in the background PDF reader, so a batch of copies does not freeze the window.
  const read = await (await import('../pdf-check-client.ts')).readSaarCopyFieldsOffThread(bytes),
    fields = read.signatures,
    names = fields.map(field => field.name),
    match = matchSaarTemplate(names, templates.templates, templates.defaultId);
  if ('problem' in match) {
    if (match.problem === 'ambiguous')
      throw new Error(
        `This PDF matches more than one DD 2875 template (${match.labels.join(', ')}), and RAPTOR will not guess. Ask for the copy as returned, or fix the templates.`
      );
    throw new SaarFormMismatchError(
      `This PDF does not match any of this system's DD 2875 templates (${match.missing
        .map(item => `${item.label}: missing ${item.names.map(name => `"${name}"`).join(', ')}`)
        .join('; ')}). Add its blank form in System Tools > DD 2875 Form.`
    );
  }
  const {template} = match,
    {form} = read,
    email = form?.email?.trim().toLowerCase();
  return {
    copy: {
      bytes,
      signedFieldNames: fields.filter(field => field.signed).map(field => field.name),
      formFieldOrder: names,
      ...(email ? {email} : {}),
      map: template.map,
      template: {
        id: template.id,
        label: saarTemplateLabel(template),
        filename: template.filename,
        sha256: template.sha256
      },
      severalTemplates: templates.templates.length > 1
    },
    ...(form ? {form} : {}),
    template,
    map: template.map
  };
}

/**
 * The copy on the request with the most signed stages that the copy just read lacks, with those stages; undefined when
 * the read copy has every stage any copy on the request has. Every copy counts, not only the last, so a legacy request
 * whose last copy is not its most advanced still refuses a copy older than an earlier one. Ties name the later copy.
 * Stages are compared by key, so copies read with different templates still compare.
 */
export function newerSaarCopy(
  request: SaarRequest,
  read: Pick<ReturnedSaarCopy, 'map' | 'signedFieldNames' | 'formFieldOrder'>
): {copy: SaarRequestCopy; missing: SaarStageKey[]} | undefined {
  const signed = new Set(signedSaarStages(read.map, read.signedFieldNames, read.formFieldOrder));
  let newest: {copy: SaarRequestCopy; missing: SaarStageKey[]} | undefined;
  for (const copy of request.copies) {
    const missing = copy.signedStages.filter(stage => !signed.has(stage));
    if (missing.length && missing.length >= (newest?.missing.length ?? 0)) newest = {copy, missing};
  }
  return newest;
}

/** A copy older than one already on the request, refused before it is stored. */
export class SaarOlderCopyError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'SaarOlderCopyError';
  }
}

/**
 * Refuses a copy older than one already on the request, so a stage never moves backwards. Every path that adds a copy
 * calls this before storeSaarCopy, so a refused copy is never stored; withReturnedSaarCopy itself never throws for it.
 */
export function assertNotOlderCopy(
  request: SaarRequest,
  read: Pick<ReturnedSaarCopy, 'map' | 'signedFieldNames' | 'formFieldOrder'>
): void {
  const newer = newerSaarCopy(request, read);
  if (newer)
    throw new SaarOlderCopyError(
      `This SAAR is older than copy ${newer.copy.filename.replace(/\.pdf$/i, '')} on the request for ${saarRequestLabel(request)} (missing ${newer.missing.map(stage => saarStageLabels[stage]).join(', ')}). It was not added.`
    );
}

/** Applies a stored copy to the request: records it and moves the request to the first unsigned stage. */
export function withReturnedSaarCopy(
  request: SaarRequest,
  copy: {filename: string; sha256: string; size?: number},
  read: ReturnedSaarCopy,
  at: string,
  by: string,
  ingested?: {evidence: string; userId: string}
): SaarRequest {
  if (request.status !== 'open') throw new Error('Only an open SAAR request takes returned copies.');
  const signedStages = signedSaarStages(read.map, read.signedFieldNames, read.formFieldOrder),
    stage = nextSaarStage(read.map, read.signedFieldNames, read.formFieldOrder);
  return {
    ...request,
    ...(ingested && !request.userId ? {userId: ingested.userId} : {}),
    copies: [
      ...request.copies,
      {
        filename: copy.filename,
        sha256: copy.sha256,
        received: at,
        receivedBy: by,
        signedStages,
        ...(ingested ? {evidence: ingested.evidence} : {}),
        ...(copy.size !== undefined ? {size: copy.size} : {}),
        matchedTemplateId: read.template.id,
        matchedTemplateSha256: read.template.sha256
      }
    ],
    stage,
    stageSince: stage === request.stage ? request.stageSince : at
  };
}

/**
 * Reads a stored copy back and checks it is the copy the request recorded. The launcher is sent the recorded SHA-256, so
 * in Full Access it reads the local copy when it matches and the system folder otherwise.
 */
export async function readSaarCopy(send: SaarFormRequest, request: SaarRequest, filename: string): Promise<Uint8Array> {
  const copy = request.copies.find(item => item.filename === filename);
  if (!copy) throw new Error('That copy is not recorded on this SAAR request.');
  const response = await send(
    `saar-file?request=${encodeURIComponent(request.id)}&file=${encodeURIComponent(filename)}&sha256=${copy.sha256}`
  );
  if (!response.ok)
    throw new Error((await response.text().catch(() => '')).slice(0, 300) || 'The SAAR copy could not be read.');
  const bytes = new Uint8Array(await response.arrayBuffer());
  if ((await sha256Bytes(bytes)) !== copy.sha256)
    throw new Error(`Copy ${filename} no longer matches the SHA-256 recorded when it was added.`);
  return bytes;
}

/** The highest copy number the request records, so the launcher numbers a new copy without listing the system folder. */
export function recordedSaarCopyNumber(request: SaarRequest) {
  return Math.max(0, ...request.copies.map(copy => Number.parseInt(copy.filename.slice(0, 2), 10) || 0));
}

/**
 * Stores the returned copy in System\SAAR In Progress\<request id>\ of the protected local copy and returns where it
 * went. Session Commit publishes it to the system folder while the request is open.
 */
export async function storeSaarCopy(
  send: SaarFormRequest,
  request: SaarRequest,
  bytes: Uint8Array
): Promise<{filename: string; sha256: string; size: number}> {
  const sha256 = await sha256Bytes(bytes),
    response = await send(
      `saar-copy?request=${encodeURIComponent(request.id)}&sha256=${sha256}&after=${recordedSaarCopyNumber(request)}`,
      {
        method: 'POST',
        headers: {'Content-Type': 'application/pdf'},
        body: bytes as BodyInit
      }
    );
  const stored = await decodeJsonResponse(response, 'SAAR copy', value => {
    const record = value as {filename?: unknown; sha256?: unknown};
    if (typeof record?.filename !== 'string' || !/^[0-9]{2}\.pdf$/.test(record.filename) || record.sha256 !== sha256)
      throw new Error('The launcher did not confirm the stored SAAR copy.');
    return {filename: record.filename, sha256};
  });
  return {filename: stored.filename, sha256: stored.sha256, size: bytes.length};
}

/** The template each request's latest copy matched, by copy and template set, so a copy is read once per session. */
const requestTemplates = new Map<string, string | null>(),
  pendingRequestTemplates = new Map<string, Promise<void>>();
/** Copies are downloaded and read one at a time, so a list of open requests does not start one download per row. */
let copyReads: Promise<void> = Promise.resolve();

/**
 * The template a request is on: the one its latest stored copy matches, or the default when no copy has come back.
 * With only one template stored that template is the answer, and no copy is read. A copy that recorded the template it
 * matched, with that template's SHA-256, is not read either while the template still has that SHA-256; after a Replace
 * (or on a copy that recorded no SHA-256) the copy is read again. Undefined when the copy cannot be read or matches no
 * single template.
 */
export async function requestSaarTemplate(
  send: SaarFormRequest,
  request: SaarRequest,
  templates: SaarTemplateSet
): Promise<SaarTemplate | undefined> {
  const latest = request.copies.at(-1);
  if (templates.templates.length === 1) return templates.templates[0];
  if (!latest) return defaultSaarTemplate(templates);
  const recorded = templates.templates.find(
    template => template.id === latest.matchedTemplateId && template.sha256 === latest.matchedTemplateSha256
  );
  if (recorded) return recorded;
  const key = `${latest.sha256}|${templates.templates.map(item => `${item.id}:${item.sha256}`).join(',')}`;
  if (!requestTemplates.has(key)) {
    let pending = pendingRequestTemplates.get(key);
    if (!pending) {
      pending = copyReads.then(async () => {
        try {
          const names = (await readSaarSignatureFields(await readSaarCopy(send, request, latest.filename))).map(
            field => field.name
          );
          const match = matchSaarTemplate(names, templates.templates, templates.defaultId);
          requestTemplates.set(key, 'template' in match ? match.template.id : null);
        } catch {
          // A copy that cannot be read now (for example while the launcher is busy) is tried again next time.
        } finally {
          pendingRequestTemplates.delete(key);
        }
      });
      copyReads = pending;
      pendingRequestTemplates.set(key, pending);
    }
    await pending;
    if (!requestTemplates.has(key)) return undefined;
  }
  const id = requestTemplates.get(key);
  return templates.templates.find(template => template.id === id);
}
