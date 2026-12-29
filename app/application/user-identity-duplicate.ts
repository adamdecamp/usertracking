import type {SystemRecord, UserRecord} from '../domain/tracker-models.ts';
import {isInProgressUser} from '../domain/user-account-status.ts';
import {oneLineText as oneLine} from '../error-utils.ts';
import {identityKey} from '../filename-utils.ts';

/** The key Sync groups SAARs and user records by: one person is one Last + First + Organization. */
export function identityOrganizationKey(last: string, first: string, organization: string) {
  return `${identityKey(last, first)}\u0000${oneLine(organization).toUpperCase()}`;
}

/** People deleted since the last Commit, whose files wait for it to archive them: Sync must not propose them again. */
export function deletedUserScopes(system: Pick<SystemRecord, 'pendingEvidenceMoves'>) {
  return new Set(
    (system.pendingEvidenceMoves ?? []).flatMap(({work, user}) =>
      work === 'archive-deleted-user' && user ? [identityOrganizationKey(user.last, user.first, user.organization)] : []
    )
  );
}

type PersonIdentity = Pick<UserRecord, 'last' | 'first' | 'organization'>;
type ExistingUser = PersonIdentity & Pick<UserRecord, 'disabled' | 'accountStatus'>;

const personName = (user: PersonIdentity) =>
  `${oneLine(user.last)}, ${oneLine(user.first)} (${oneLine(user.organization)})`;

/** The refusal for a match that is an In Progress record (manifest v14): its account is being created by a SAAR request. */
const inProgressDuplicateMessage = (user: PersonIdentity) =>
  `${personName(user)} already has an In Progress user record from an open SAAR request. Open that user record to file documents, or continue the request in SAAR Requests, instead of adding a second record.`;

/**
 * Add User refuses a second record for a person Sync would treat as the same one.
 * An Active match is opened and updated; an In Progress match is continued through its SAAR request; a
 * Disabled-only match is re-enabled from its user record.
 */
export function addUserDuplicatePersonMessage(
  candidate: PersonIdentity,
  existingUsers: readonly ExistingUser[]
): string | undefined {
  const key = identityOrganizationKey(candidate.last, candidate.first, candidate.organization),
    matches = existingUsers.filter(user => identityOrganizationKey(user.last, user.first, user.organization) === key),
    existing = matches.find(user => !user.disabled) ?? matches[0];
  if (!existing) return undefined;
  const name = personName(existing);
  if (isInProgressUser(existing)) return inProgressDuplicateMessage(existing);
  return existing.disabled
    ? `${name} already has a Disabled user record in this system. To find it in the User Directory, choose More Filters and change Active and In Progress to Disabled Users, then open that user record and choose Re-enable User under Account Changes instead of adding a second record.`
    : `${name} already has an Active user record in this system. Open that user record to update it instead of adding a second record.`;
}

/** Add User refuses an Official Email already on a record; an In Progress record gets the SAAR request wording. */
export function addUserDuplicateEmailMessage(
  email: string,
  existingUsers: readonly (ExistingUser & Pick<UserRecord, 'email'>)[]
): string | undefined {
  const wanted = email.trim().toLowerCase(),
    matches = existingUsers.filter(item => item.email.trim().toLowerCase() === wanted),
    inProgress = matches.find(isInProgressUser);
  if (inProgress) return inProgressDuplicateMessage(inProgress);
  return matches.length
    ? 'That Official Email is already assigned to another user record. Open that user to update it instead of adding a second record.'
    : undefined;
}
