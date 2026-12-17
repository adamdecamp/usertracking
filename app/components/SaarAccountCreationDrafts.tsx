'use client';

import {useState} from 'react';
import type {AccountCreationBatch} from '../application/saar-batch-send';
import type {OrganizationContact} from '../domain/organization-contacts';
import type {OrganizationNoticePolicy} from '../domain/organization-notice-policy';
import {saarFollowUpDays, saarRequestLabel} from '../domain/saar-requests';
import {DialogMessage, useDialogMessage} from './DialogMessage';
import {OrganizationRecipientPicker} from './OrganizationRecipientPicker';
import type {SaarAccountCreation} from './useSaarAccountCreation';

export type SaarAccountCreationDraftsProps = {
  /** The window's account creation drafts, with the To typed for each. */
  accountCreation: SaarAccountCreation;
  contacts: readonly OrganizationContact[];
  /** Group emails from Direct User Email, offered with each organization's contacts. */
  noticePolicies?: readonly OrganizationNoticePolicy[] | undefined;
};

/**
 * Ready for Account Creation: every request with its approvals that has not been sent yet, grouped by who creates the
 * account. Account Creation Follow-ups: every request sent with no reply for the follow-up period, grouped by where it
 * went. Each group is one Outlook draft with all of its SAARs attached; the operator reviews and sends it from Outlook.
 */
export function SaarAccountCreationDrafts({
  accountCreation,
  contacts,
  noticePolicies = []
}: SaarAccountCreationDraftsProps) {
  const {batches, followUps, idFor, toFor, setToFor} = accountCreation;
  const [busy, setBusy] = useState(''),
    [message, showMessage] = useDialogMessage();
  // The last draft empties the lists; its result stays on screen.
  if (!batches.length && !followUps.length) return message.text ? <DialogMessage message={message} /> : null;
  const prepare = async (batch: AccountCreationBatch, followUp: boolean) => {
    setBusy(idFor(batch, followUp));
    showMessage('');
    try {
      showMessage(await accountCreation.prepare(batch, followUp));
    } catch (caught) {
      showMessage(caught instanceof Error ? caught.message : 'The Outlook draft could not be prepared.', 'error');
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
        const id = idFor(batch, followUp);
        // One organization can get several drafts (over 25 SAARs, or different addresses); number them so each draft's
        // fields have their own accessible name.
        const siblings = items.filter(item => item.organization === batch.organization),
          part = siblings.length > 1 ? ` (draft ${siblings.indexOf(batch) + 1} of ${siblings.length})` : '',
          target = `${batch.organization}${part}`;
        return (
          <li key={id}>
            <b>
              {batch.delegated
                ? batch.organization
                : batch.organization
                  ? `${batch.organization} (system owner)`
                  : 'System owner'}
            </b>
            : {batch.requests.map(saarRequestLabel).join('; ')}
            {batch.sizeKnown && (
              <span className="hint"> (about {Math.max(0.1, batch.bytes / 1048576).toFixed(1)} MB)</span>
            )}
            <span className="directory-actions">
              {/* The To lives on in the SAAR Requests window when this list goes, so it never counts as unsaved. */}
              <label data-ignore-unsaved>
                <span>To</span>
                <input
                  type="email"
                  aria-label={`${followUp ? 'Follow-up' : 'Account creator'} email for ${target}`}
                  placeholder="Who creates these accounts"
                  value={toFor(batch, followUp)}
                  maxLength={254}
                  disabled={!!busy}
                  onChange={event => setToFor(batch, followUp, event.target.value)}
                />
              </label>
              <OrganizationRecipientPicker
                contacts={contacts}
                noticePolicies={noticePolicies}
                organization={batch.organization}
                purpose={`the ${followUp ? 'follow-up' : 'account creation draft'} to ${target}`}
                disabled={!!busy}
                onPick={email => setToFor(batch, followUp, email)}
              />
              <button
                type="button"
                disabled={!!busy || !toFor(batch, followUp).trim()}
                onClick={() => void prepare(batch, followUp)}
              >
                {busy === id
                  ? 'Preparing…'
                  : `${followUp ? 'Draft Follow-up' : 'Draft Email'} (${batch.requests.length} SAAR${batch.requests.length === 1 ? '' : 's'})`}
              </button>
            </span>
          </li>
        );
      })}
    </ul>
  );
  return (
    <section className="saar-account-creation" aria-label="Account Creation">
      <DialogMessage message={message} />
      {batches.length > 0 && (
        <>
          <h3>Ready for Account Creation</h3>
          <p className="hint">
            These requests have every approval and no account creation email yet. Each account creator gets one draft,
            or more than one past 25 SAARs or about 20 MB.
          </p>
          {list(batches, false)}
        </>
      )}
      {followUps.length > 0 && (
        <>
          <h3>Account Creation Follow-ups</h3>
          <p className="hint">
            No completed SAAR has come back for {saarFollowUpDays} days or more since the last email.
          </p>
          {list(followUps, true)}
        </>
      )}
    </section>
  );
}
