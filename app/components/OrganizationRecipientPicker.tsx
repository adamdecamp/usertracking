'use client';

import type {OrganizationContact} from '../domain/organization-contacts';
import type {OrganizationNoticePolicy} from '../domain/organization-notice-policy';
import {organizationRecipientChoices} from '../domain/organization-recipient-choices';

/**
 * A list of the organization's group emails, distribution lists and contacts beside a SAAR recipient field. Choosing one
 * puts its address in the field, which stays editable. Nothing is shown when the organization has no contact email
 * addresses or group emails.
 */
export function OrganizationRecipientPicker({
  contacts,
  noticePolicies = [],
  organization,
  purpose,
  disabled,
  compact = false,
  onPick
}: {
  contacts: readonly OrganizationContact[];
  noticePolicies?: readonly OrganizationNoticePolicy[] | undefined;
  organization: string;
  /** Names the field this fills, so each list on the page has its own accessible name. */
  purpose: string;
  disabled?: boolean;
  /** Hides the caption on screen (screen readers still hear it), for table cells whose other fields have none. */
  compact?: boolean;
  onPick: (email: string) => void;
}) {
  const groups = organizationRecipientChoices(contacts, noticePolicies, organization);
  if (!groups.length) return null;
  return (
    <label>
      <span className={compact ? 'visually-hidden' : undefined}>Organization contacts</span>
      <select
        aria-label={`Organization contacts for ${purpose}`}
        value=""
        disabled={disabled}
        onChange={event => {
          if (event.target.value) onPick(event.target.value);
        }}
      >
        <option value="">Choose a contact…</option>
        {groups.map(group => (
          <optgroup key={group.label} label={`${organization} ${group.label.toLowerCase()}`}>
            {group.choices.map(choice => (
              <option key={choice.email} value={choice.email}>
                {choice.label}
              </option>
            ))}
          </optgroup>
        ))}
      </select>
    </label>
  );
}
