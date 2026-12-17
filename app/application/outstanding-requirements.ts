import type {SystemRecord, UserRecord} from '../domain/tracker-models.ts';
import type {NotificationIssue} from '../notification-utils.ts';
import {noticePolicyFor, type OrganizationNoticePolicy} from '../domain/organization-notice-policy.ts';
import {gapExceptionFor, isDueWithin30Days, requiredKinds, statusFor} from '../user-status-utils.ts';
import type {OrganizationNoticeEntry} from './organization-notice.ts';
import {hasActiveAccount, isInProgressUser} from '../domain/user-account-status.ts';

const validEmail = (value: string) => value.length <= 254 && /^[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}$/i.test(value);

/**
 * Every requirement of one active user that is Missing, Overdue or, when asked, Due Within 30 Days,
 * leaving out Missing or Overdue requirements under an active exception. A Current item that is due soon is
 * listed even when an exception is still on record for it. This matches the user's own Prepare Email draft.
 * An In Progress user's SAAR is left out: their open SAAR request is how that SAAR arrives (manifest v14).
 */
export function outstandingIssues(
  user: UserRecord,
  asOf = new Date(),
  {dueSoon = true}: {dueSoon?: boolean} = {}
): NotificationIssue[] {
  if (user.disabled) return [];
  const inProgress = isInProgressUser(user);
  return requiredKinds(user).flatMap((requirement): NotificationIssue[] => {
    if (inProgress && requirement === 'SAAR') return [];
    if (gapExceptionFor(user, requirement, asOf)) return [];
    const state = statusFor(user, requirement, asOf);
    if (state === 'Missing' || state === 'Overdue') return [{state, requirement}];
    return dueSoon && isDueWithin30Days(user, requirement, asOf) ? [{state: 'Due Within 30 Days', requirement}] : [];
  });
}

/** Every Missing or Overdue requirement of one user, leaving out requirements under an active exception. */
export const overdueOrMissingIssues = (user: UserRecord, asOf = new Date()) =>
  outstandingIssues(user, asOf, {dueSoon: false});

const inScope = (system: SystemRecord | undefined, organization: string) => (user: UserRecord) =>
  !!system &&
  !system.archived &&
  user.systemId === system.id &&
  !user.disabled &&
  (organization === 'all' || user.organization === organization);
/** Group and automated mail reach only users whose account exists, never an In Progress user. */
const activeInScope = (system: SystemRecord | undefined, organization: string) => (user: UserRecord) =>
  inScope(system, organization)(user) && hasActiveAccount(user);

/**
 * One notice per organization that asked to be emailed as a group, listing every Missing or Overdue
 * requirement of each of its active users on the system. Organizations with nothing outstanding are left out.
 * In Progress users are never listed: an organization notice goes only to users whose account exists.
 */
export function overdueOrMissingNotices(
  system: SystemRecord | undefined,
  users: readonly UserRecord[],
  organization: string,
  asOf = new Date()
): {policy: OrganizationNoticePolicy; entries: OrganizationNoticeEntry[]}[] {
  if (!system || system.archived) return [];
  const policies = system.organizationNoticePolicies ?? [];
  return policies
    .filter(policy => organization === 'all' || noticePolicyFor(policies, organization) === policy)
    .map(policy => ({
      policy,
      entries: users
        .filter(
          user =>
            user.systemId === system.id &&
            hasActiveAccount(user) &&
            noticePolicyFor(policies, user.organization) === policy
        )
        .map(user => ({user, issues: overdueOrMissingIssues(user, asOf)}))
        .filter(entry => entry.issues.length)
    }))
    .filter(group => group.entries.length);
}

/**
 * The users to email one at a time, each about all of their outstanding requirements, sorted by name.
 * Users whose organization is emailed as a group are left out; they are covered by organization notices.
 * Users without a valid Official Email are returned separately so the operator can see who will not be emailed.
 * In Progress users are included, without the SAAR (see outstandingIssues); one whose organization is emailed as a
 * group is left out like everyone in it, and organization notices leave In Progress users out, so it is not emailed.
 */
export function individualOutstandingDrafts(
  system: SystemRecord | undefined,
  users: readonly UserRecord[],
  organization: string,
  asOf = new Date()
) {
  const policies = system?.organizationNoticePolicies ?? [],
    entries = users
      .filter(inScope(system, organization))
      .filter(user => !noticePolicyFor(policies, user.organization))
      .map(user => ({user, issues: outstandingIssues(user, asOf)}))
      .filter(entry => entry.issues.length)
      .sort(
        (a, b) =>
          a.user.last.localeCompare(b.user.last) ||
          a.user.first.localeCompare(b.user.first) ||
          a.user.id.localeCompare(b.user.id)
      );
  return {
    ready: entries.filter(entry => validEmail(entry.user.email.trim())),
    withoutEmail: entries.filter(entry => !validEmail(entry.user.email.trim()))
  };
}

/**
 * Every active user in the system (and organization, unless 'all') who is emailed directly and has at least one
 * Overdue or Missing requirement, with those requirements. Used for per-organization BCC batches that cover all
 * overdue and missing documents. In Progress users are left out of these group drafts.
 */
export function directOverdueOrMissing(
  system: SystemRecord | undefined,
  users: readonly UserRecord[],
  organization: string,
  asOf = new Date()
): OrganizationNoticeEntry[] {
  const policies = system?.organizationNoticePolicies ?? [];
  return users
    .filter(activeInScope(system, organization))
    .filter(user => !noticePolicyFor(policies, user.organization))
    .map(user => ({user, issues: overdueOrMissingIssues(user, asOf)}))
    .filter(entry => entry.issues.length);
}
