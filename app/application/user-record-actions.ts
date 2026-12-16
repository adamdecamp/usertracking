import {parseAffiliatedOrganizations} from '../affiliated-organization-utils.ts';
import {oneLineText} from '../error-utils.ts';
import {existingOrganizationName} from '../organization-name.ts';

/**
 * The User Record's main button says what it will do, instead of a bare "Submit". An account change (Disable,
 * Re-enable, Modify Privileges) names the change; otherwise the button names the files it will store or the Official
 * Email it will save. With nothing chosen it says so, and stays off.
 */
export function submitLabel({
  statusChange,
  modifyPrivileges,
  disabled,
  files = 0,
  emailUpdate = false
}: {
  statusChange: boolean;
  modifyPrivileges: boolean;
  disabled: boolean;
  /** Evidence files chosen in the record and not yet stored. */
  files?: number;
  /** A missing Official Email is about to be filled in. */
  emailUpdate?: boolean;
}) {
  if (statusChange && modifyPrivileges) return 'Apply These Changes';
  if (statusChange) return disabled ? 'Re-enable User' : 'Disable User';
  if (modifyPrivileges) return 'Apply Privilege Change';
  if (files > 0) return `Store ${files} File${files === 1 ? '' : 's'}`;
  if (emailUpdate) return 'Save Official Email';
  return 'Nothing to Save';
}

/** "4 of 6 required items current", plus any items covered by an active exception. */
export function requirementProgress(current: number, total: number, excepted: number) {
  if (!total) return 'No required items';
  const base = `${current} of ${total} required item${total === 1 ? '' : 's'} current`;
  return excepted ? `${base} · ${excepted} under exception` : base;
}

interface IdentityFields {
  last: string;
  first: string;
  middle: string;
  email: string;
  organization: string;
  affiliatedOrganizations: readonly string[];
}

/**
 * True when the Edit User Information form holds a name, email, or organization change that Save User Information
 * would really store. The main button stores the record without those fields, so it must not run over them. Each
 * value is cleaned the way Save User Information cleans it (control characters and outer spaces dropped, the Middle
 * Initial cut to 10 characters, a typed organization matching an existing one ignoring case taking that spelling),
 * so opening the form, or typing "gov" for a stored GOV, does not count as a change.
 */
export function identityEditPending(
  stored: IdentityFields,
  typed: Omit<IdentityFields, 'affiliatedOrganizations'>,
  affiliatedOrganizationText: string,
  organizations: readonly string[]
) {
  const differs = (field: 'last' | 'first' | 'email') => oneLineText(stored[field]) !== oneLineText(typed[field]);
  return (
    differs('last') ||
    differs('first') ||
    differs('email') ||
    oneLineText(stored.middle).slice(0, 10) !== oneLineText(typed.middle).slice(0, 10) ||
    oneLineText(stored.organization) !== oneLineText(existingOrganizationName(typed.organization, organizations)) ||
    parseAffiliatedOrganizations(affiliatedOrganizationText).join('|') !==
      parseAffiliatedOrganizations(stored.affiliatedOrganizations.join(',')).join('|')
  );
}

/** The notice shown when the main button is pressed while Edit User Information holds unsaved changes. */
export const identityEditPendingNotice = {
  title: 'User Information Not Saved',
  message:
    'Save or cancel the User Information changes first. The button at the bottom of the window does not save the name, Official Email, or organization; use Save User Information in that form.'
} as const;
