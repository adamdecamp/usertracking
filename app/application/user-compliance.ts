import type {UserRecord} from '../domain/tracker-models.ts';
import {isInProgressUser} from '../domain/user-account-status.ts';
import {gapExceptionFor, requiredKinds, statusFor} from '../user-status-utils.ts';

export const complianceLabels = {
  compliant: 'Compliant',
  notCompliant: 'Not Compliant',
  inProgress: 'In Progress',
  disabled: 'Disabled'
} as const;
export type ComplianceLabel = (typeof complianceLabels)[keyof typeof complianceLabels];
export const complianceFilterAll = 'All compliance';
/** The one phrase for a Not Compliant user whose every Missing or Overdue item is under an active exception. */
export const onlyUnderExceptionText = 'Only under exception';
export const complianceFilterOnlyUnderException = 'Not Compliant (Only Under Exception)';
export const complianceFilterChoices = [
  complianceFilterAll,
  complianceLabels.compliant,
  complianceLabels.notCompliant,
  complianceFilterOnlyUnderException,
  complianceLabels.inProgress
] as const;

/**
 * One rule for "compliant" everywhere: the dashboard tiles, the User Directory
 * column and filter, and the CSV export. Every required item must be current;
 * an item due within 30 days is still current. An approved exception on a
 * missing or overdue item is shown beside it but does not make the user compliant:
 * see userIsOnlyUnderException.
 */
export function userIsCompliant(user: UserRecord, asOf = new Date()) {
  const required = requiredKinds(user);
  return required.length > 0 && required.every(kind => statusFor(user, kind, asOf) === 'Current');
}

/**
 * Not Compliant only under exception: an active user who is not compliant, and every required item that is not
 * current (Missing or Overdue) is under an active exception. The user is still counted as Not Compliant.
 */
export function userIsOnlyUnderException(user: UserRecord, asOf = new Date()) {
  if (user.disabled || isInProgressUser(user) || userIsCompliant(user, asOf)) return false;
  return requiredKinds(user).every(
    kind => statusFor(user, kind, asOf) === 'Current' || gapExceptionFor(user, kind, asOf) !== undefined
  );
}

/**
 * Disabled users are labeled Disabled and In Progress users (an account still being created through an open SAAR
 * request) In Progress; neither is counted as compliant or not compliant.
 */
export function userComplianceLabel(user: UserRecord, asOf = new Date()): ComplianceLabel {
  return user.disabled
    ? complianceLabels.disabled
    : isInProgressUser(user)
      ? complianceLabels.inProgress
      : userIsCompliant(user, asOf)
        ? complianceLabels.compliant
        : complianceLabels.notCompliant;
}

/** The User Record's compliance label: Compliant, Not Compliant, Not Compliant — only under exception, In Progress, or Disabled. */
export function userComplianceDetail(user: UserRecord, asOf = new Date()): string {
  return userIsOnlyUnderException(user, asOf)
    ? `${complianceLabels.notCompliant} — ${onlyUnderExceptionText.toLowerCase()}`
    : userComplianceLabel(user, asOf);
}

export function matchesComplianceFilter(user: UserRecord, filter: string, asOf = new Date()) {
  if (filter === complianceFilterOnlyUnderException) return userIsOnlyUnderException(user, asOf);
  return filter === complianceFilterAll || userComplianceLabel(user, asOf) === filter;
}
