import type {UserRecord} from '../domain/tracker-models.ts';
import {oneLineText as oneLine} from '../error-utils.ts';
import {identityKey} from '../filename-utils.ts';

/** The key Sync groups SAARs and user records by: one person is one Last + First + Organization. */
export function identityOrganizationKey(last: string, first: string, organization: string) {
  return `${identityKey(last, first)}\u0000${oneLine(organization).toUpperCase()}`;
}

type PersonIdentity = Pick<UserRecord, 'last' | 'first' | 'organization'>;

/**
 * Add User refuses a second record for a person Sync would treat as the same one.
 * An Active match is opened and updated; a Disabled-only match is re-enabled from its user record.
 */
export function addUserDuplicatePersonMessage(
  candidate: PersonIdentity,
  existingUsers: readonly (PersonIdentity & Pick<UserRecord, 'disabled'>)[]
): string | undefined {
  const key = identityOrganizationKey(candidate.last, candidate.first, candidate.organization),
    matches = existingUsers.filter(user => identityOrganizationKey(user.last, user.first, user.organization) === key),
    existing = matches.find(user => !user.disabled) ?? matches[0];
  if (!existing) return undefined;
  const name = `${oneLine(existing.last)}, ${oneLine(existing.first)} (${oneLine(existing.organization)})`;
  return existing.disabled
    ? `${name} already has a Disabled user record in this system. To find it in the User Directory, choose More Filters and change Active Users to Disabled Users, then open that user record and choose Re-enable User under Account Changes instead of adding a second record.`
    : `${name} already has an Active user record in this system. Open that user record to update it instead of adding a second record.`;
}
