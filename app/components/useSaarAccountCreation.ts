'use client';

import {useState} from 'react';
import {
  accountCreationBatches,
  accountCreationFollowUps,
  openAccountCreationDraft,
  sharedAccountCreatedField,
  withAccountCreationDraft,
  type AccountCreationBatch
} from '../application/saar-batch-send';
import type {SaarFormRequest} from '../application/saar-form-setup';
import {requestSaarTemplate} from '../application/saar-routing';
import type {OrganizationContact} from '../domain/organization-contacts';
import type {SaarRequest} from '../domain/saar-requests';
import type {SaarTemplateSet} from '../domain/saar-templates';

export type SaarAccountCreation = {
  batches: AccountCreationBatch[];
  followUps: AccountCreationBatch[];
  /** One id per draft, so the overview and a request's panel edit the same To. */
  idFor: (batch: AccountCreationBatch, followUp: boolean) => string;
  toFor: (batch: AccountCreationBatch, followUp: boolean) => string;
  setToFor: (batch: AccountCreationBatch, followUp: boolean, value: string) => void;
  /** Queues the batch's one Outlook draft with all of its SAARs attached and saves it; resolves to the result line. */
  prepare: (batch: AccountCreationBatch, followUp: boolean) => Promise<string>;
};

/**
 * Ready for Account Creation and Account Creation Follow-ups for the whole window. The To typed for each draft lives
 * here, above the overview and the request panel, so an address entered in one is still there in the other.
 */
export function useSaarAccountCreation({
  requests,
  send,
  templates,
  contacts,
  systemName,
  systemOrganization,
  actor,
  now,
  onSave
}: {
  requests: readonly SaarRequest[];
  send?: SaarFormRequest | undefined;
  templates?: SaarTemplateSet | undefined;
  contacts: readonly OrganizationContact[];
  systemName: string;
  systemOrganization: string;
  actor: string;
  now: () => Date;
  onSave: (requests: SaarRequest[], audit: string) => Promise<void>;
}): SaarAccountCreation {
  const batches = accountCreationBatches(requests, contacts, systemOrganization),
    followUps = accountCreationFollowUps(requests, now(), systemOrganization);
  const [to, setTo] = useState<Record<string, string>>({});
  const idFor = (batch: AccountCreationBatch, followUp: boolean) => `${followUp ? 'f' : 's'}:${batch.key}`,
    toFor = (batch: AccountCreationBatch, followUp: boolean) => to[idFor(batch, followUp)] ?? batch.to;
  const setToFor = (batch: AccountCreationBatch, followUp: boolean, value: string) =>
    setTo(current => ({...current, [idFor(batch, followUp)]: value}));
  const prepare = async (batch: AccountCreationBatch, followUp: boolean) => {
    if (!send || !templates) throw new Error("Set up this system's DD 2875 form in System Tools > DD 2875 Form first.");
    const address = toFor(batch, followUp).trim();
    // The draft names the Part IV field only when every SAAR in it is on a form that names it the same way.
    // Copies are read one at a time (and only once per session), so a large batch never holds them all at once.
    const maps = [];
    for (const request of batch.requests) maps.push((await requestSaarTemplate(send, request, templates))?.map);
    const fieldName = sharedAccountCreatedField(maps);
    const {receipt, attachments} = await openAccountCreationDraft(
      send,
      batch.requests,
      address,
      systemName,
      fieldName,
      followUp
    );
    const result = withAccountCreationDraft(requests, batch.requests, address, {
      at: now().toISOString(),
      actor,
      organization: batch.organization,
      operationId: receipt.operationId,
      followUp,
      attachments
    });
    await onSave(result.requests, result.audit);
    return `${followUp ? 'Follow-up draft' : 'Outlook draft'} queued to ${address} with ${batch.requests.length} SAAR${batch.requests.length === 1 ? '' : 's'} attached. Review and send it from Outlook.`;
  };
  return {batches, followUps, idFor, toFor, setToFor, prepare};
}
