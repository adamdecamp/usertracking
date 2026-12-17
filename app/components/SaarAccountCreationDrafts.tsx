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
import type {OrganizationNoticePolicy} from '../domain/organization-notice-policy';
import {saarFollowUpDays, saarRequestLabel, type SaarRequest} from '../domain/saar-requests';
import type {SaarTemplateSet} from '../domain/saar-templates';
import {OrganizationRecipientPicker} from './OrganizationRecipientPicker';

export type SaarAccountCreationDraftsProps = {
  requests: readonly SaarRequest[];
  send: SaarFormRequest;
  /** The system's DD 2875 templates; each request's Part IV field comes from the template its latest copy matches. */
  templates: SaarTemplateSet;
  contacts: readonly OrganizationContact[];
  /** Group emails from Direct User Email, offered with each organization's contacts. */
  noticePolicies?: readonly OrganizationNoticePolicy[] | undefined;
  systemName: string;
  systemOrganization: string;
  actor: string;
  now: () => Date;
  onSave: (requests: SaarRequest[], audit: string) => Promise<void>;
};

/**
 * Send for Account Creation: every request with its approvals that has not been sent yet, grouped by who creates the
 * account, and every request sent with no reply for the follow-up period, grouped by where it went. Each group is one
 * Outlook draft with all of its SAARs attached; the operator reviews and sends it from Outlook.
 */
export function SaarAccountCreationDrafts({
  requests,
  send,
  templates,
  contacts,
  noticePolicies = [],
  systemName,
  systemOrganization,
  actor,
  now,
  onSave
}: SaarAccountCreationDraftsProps) {
  const batches = accountCreationBatches(requests, contacts, systemOrganization),
    followUps = accountCreationFollowUps(requests, now(), systemOrganization);
  const [to, setTo] = useState<Record<string, string>>({}),
    [busy, setBusy] = useState(''),
    [error, setError] = useState(''),
    [message, setMessage] = useState('');
  if (!batches.length && !followUps.length)
    return message ? (
      <p className="hint" role="status">
        {message}
      </p>
    ) : null;
  const prepare = async (batch: AccountCreationBatch, followUp: boolean) => {
    const id = `${followUp ? 'f' : 's'}:${batch.key}`,
      address = (to[id] ?? batch.to).trim();
    setBusy(id);
    setError('');
    setMessage('');
    try {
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
      setMessage(
        `${followUp ? 'Follow-up draft' : 'Outlook draft'} queued to ${address} with ${batch.requests.length} SAAR${batch.requests.length === 1 ? '' : 's'} attached. Review and send it from Outlook.`
      );
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : 'The Outlook draft could not be prepared.');
    } finally {
      setBusy('');
    }
  };
  const list = (items: AccountCreationBatch[], followUp: boolean) => (
    <ul
      className="saar-account-creation-list"
      aria-label={followUp ? 'Account creation follow-ups' : 'Account creation drafts'}
    >
      {items.map(batch => {
        const id = `${followUp ? 'f' : 's'}:${batch.key}`;
        // One organization can get several drafts (over 25 SAARs, or different addresses); number them so each draft's
        // fields have their own accessible name.
        const siblings = items.filter(item => item.organization === batch.organization),
          part = siblings.length > 1 ? ` (draft ${siblings.indexOf(batch) + 1} of ${siblings.length})` : '',
          target = `${batch.organization}${part}`;
        return (
          <li key={id}>
            <b>{batch.delegated ? batch.organization : `${batch.organization || 'System owner'} (system owner)`}</b>:{' '}
            {batch.requests.map(saarRequestLabel).join('; ')}
            {batch.sizeKnown && (
              <span className="hint"> (about {Math.max(0.1, batch.bytes / 1048576).toFixed(1)} MB)</span>
            )}
            <span className="directory-actions">
              <label>
                <span>To</span>
                <input
                  type="email"
                  aria-label={`${followUp ? 'Follow-up' : 'Account creator'} email for ${target}`}
                  placeholder="Who creates these accounts"
                  value={to[id] ?? batch.to}
                  maxLength={254}
                  disabled={!!busy}
                  onChange={event => {
                    const value = event.target.value;
                    setTo(current => ({...current, [id]: value}));
                  }}
                />
              </label>
              <OrganizationRecipientPicker
                contacts={contacts}
                noticePolicies={noticePolicies}
                organization={batch.organization}
                purpose={`the ${followUp ? 'follow-up' : 'account creation draft'} to ${target}`}
                disabled={!!busy}
                onPick={email => setTo(current => ({...current, [id]: email}))}
              />
              <button
                type="button"
                className={followUp ? undefined : 'primary'}
                disabled={!!busy || !(to[id] ?? batch.to).trim()}
                onClick={() => void prepare(batch, followUp)}
              >
                {busy === id
                  ? 'Preparing…'
                  : `${followUp ? 'Prepare Follow-up' : 'Prepare Draft'} (${batch.requests.length} SAAR${batch.requests.length === 1 ? '' : 's'})`}
              </button>
            </span>
          </li>
        );
      })}
    </ul>
  );
  return (
    <section className="saar-account-creation" aria-label="Send for Account Creation">
      <h3>Send for Account Creation</h3>
      {message && (
        <p className="hint" role="status">
          {message}
        </p>
      )}
      {error && (
        <p className="restore-warning" role="alert">
          {error}
        </p>
      )}
      {batches.length > 0 && (
        <>
          <p className="hint">
            These SAARs have every approval and have not been sent yet. Each organization gets one draft with its SAARs
            attached, split at 25 SAARs or about 20 MB so the message stays sendable.
          </p>
          {list(batches, false)}
        </>
      )}
      {followUps.length > 0 && (
        <>
          <p className="hint">
            No completed SAAR has come back for these in {saarFollowUpDays} days or more. Each account creator gets one
            follow-up with every SAAR still outstanding there.
          </p>
          {list(followUps, true)}
        </>
      )}
    </section>
  );
}
