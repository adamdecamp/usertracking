import {isDtaPrivilegedType, normalizePrivilegedTypes} from './privileged-type-utils.ts';
import {isInProgressUser, type UserAccountStatus} from './domain/user-account-status.ts';

export const baseRequirementKinds = ['SAAR', 'DoD Cyber Cert', 'User Agreement'] as const;

export type RequirementUser = {roles: Iterable<string>; privilegedTypes: Iterable<string>};

export function isDtaOnlyPrivilegedUser(user: RequirementUser) {
  const roles = Array.from(user.roles),
    types = normalizePrivilegedTypes(user.privilegedTypes);
  return roles.includes('Privileged') && types.length > 0 && types.every(isDtaPrivilegedType);
}

export function requiredKindsForUser(user: RequirementUser) {
  const required: string[] = [...baseRequirementKinds],
    roles = Array.from(user.roles);
  if (!roles.includes('Privileged')) return required;
  if (!isDtaOnlyPrivilegedUser(user)) required.push('8140 Cert Memo');
  required.push('Privileged User Training Cert');
  if (normalizePrivilegedTypes(user.privilegedTypes).some(isDtaPrivilegedType)) required.push('DTA Training');
  return required;
}

export function requirementAppliesToUser(user: RequirementUser, kind: string) {
  return requiredKindsForUser(user).includes(kind);
}

export function requirementStatusLabel(kind: string, status: string) {
  return kind === 'SAAR' && status === 'Current' ? 'Present' : status;
}

/**
 * The requirement status to show for a user. For an In Progress user (manifest v14) the SAAR reads "In Progress"
 * until a Current SAAR is filed, then "Present (awaiting Close Out)"; every other document, and every other user,
 * shows the same label as requirementStatusLabel.
 */
export function saarDisplayStatus(
  user: {disabled: boolean; accountStatus?: UserAccountStatus | undefined},
  kind: string,
  status: string
) {
  if (kind !== 'SAAR' || !isInProgressUser(user)) return requirementStatusLabel(kind, status);
  return status === 'Current' ? 'Present (awaiting Close Out)' : 'In Progress';
}
