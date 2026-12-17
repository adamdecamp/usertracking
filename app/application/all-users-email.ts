import {notificationRecipientBatches} from '../workflow-utils.ts';
import {batchByOrganization} from './organization-batches.ts';
import {outlookDraftSubject, type OutlookDraftSubjectTag} from '../notification-utils.ts';
import {noticePolicyFor, type OrganizationNoticePolicy} from '../domain/organization-notice-policy.ts';
import {hasActiveAccount, type UserAccountStatus} from '../domain/user-account-status.ts';

type Recipient = {
  systemId: string;
  email: string;
  disabled: boolean;
  accountStatus?: UserAccountStatus | undefined;
  organization?: string;
};
type Policies = readonly OrganizationNoticePolicy[];

export const allUsersEmailTags: readonly OutlookDraftSubjectTag[] = ['Notice', 'Action Required', 'For Review'];
export const allUsersEmailTopicLimit = 60,
  allUsersEmailDetailLimit = 60,
  allUsersEmailMessageLimit = 20000;

const validEmail = (value: string) => value.length <= 254 && /^[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}$/i.test(value);

/** Users of the system whose account exists: all-users mail never reaches a disabled or In Progress user. */
const activeIn = (users: readonly Recipient[], systemId: string) =>
  users.filter(user => user.systemId === systemId && hasActiveAccount(user));

/** Organizations with active users that asked not to be emailed directly; their group email is used instead. */
export function groupEmailedOrganizations(users: readonly Recipient[], systemId: string, policies: Policies = []) {
  const active = activeIn(users, systemId);
  return policies.filter(policy => active.some(user => noticePolicyFor([policy], user.organization ?? '')));
}

/**
 * Official Emails of every active user (not disabled, not In Progress) in one information system, once each. Users of an organization that asked
 * not to be emailed directly are left out, and that organization's group email is included once instead.
 */
export function activeUserEmails(users: readonly Recipient[], systemId: string, policies: Policies = []) {
  return Array.from(
    new Set([
      ...activeIn(users, systemId)
        .filter(user => !noticePolicyFor(policies, user.organization ?? ''))
        .map(user => user.email.trim().toLowerCase())
        .filter(validEmail),
      ...groupEmailedOrganizations(users, systemId, policies).flatMap(policy =>
        policy.groupEmails.map(email => email.toLowerCase())
      )
    ])
  ).sort();
}

/** Active users emailed directly who cannot be reached because their Official Email is blank or invalid. */
export function activeUsersWithoutEmail(users: readonly Recipient[], systemId: string, policies: Policies = []) {
  return activeIn(users, systemId).filter(
    user => !noticePolicyFor(policies, user.organization ?? '') && !validEmail(user.email.trim().toLowerCase())
  ).length;
}

/** BCC-only batches; the launcher accepts at most 40 BCC recipients and no To address alongside them. */
export function allUsersEmailBatches(users: readonly Recipient[], systemId: string, policies: Policies = []) {
  return notificationRecipientBatches(activeUserEmails(users, systemId, policies));
}

export function allUsersEmailSubject(tag: OutlookDraftSubjectTag, systemName: string, topic: string, detail: string) {
  return outlookDraftSubject(
    tag,
    systemName,
    topic.slice(0, allUsersEmailTopicLimit),
    detail.slice(0, allUsersEmailDetailLimit)
  );
}

export function allUsersEmailBody(message: string) {
  const text = message.replace(/\r\n?/g, '\n').trim().slice(0, allUsersEmailMessageLimit);
  return `Sir/Ma'am,\n\n${text}${text ? '\n\n' : ''}Thank you.`;
}

/** The launcher draft request: BCC only, never a To address, so recipients cannot see each other. */
export function allUsersEmailRequest(batch: readonly string[], subject: string, body: string, systemId: string) {
  if (!batch.length || batch.length > 40) throw new Error('Each draft must contain between 1 and 40 BCC recipients.');
  return JSON.stringify({bcc: batch.join(';'), subject, body, auditSystemIds: [systemId]});
}

/**
 * BCC batches that each hold one organization: its directly emailed users, or, for an organization that asked not
 * to be emailed directly, its group email. Sorted by organization; large organizations are numbered within themselves.
 */
export function allUsersEmailBatchesByOrganization(
  users: readonly Recipient[],
  systemId: string,
  policies: Policies = []
) {
  const direct = batchByOrganization(
      activeIn(users, systemId).filter(user => !noticePolicyFor(policies, user.organization ?? '')),
      user => user.organization ?? '',
      user => user.email
    ).map(batch => ({
      key: batch.key,
      organization: batch.organization,
      emails: batch.emails,
      number: batch.number,
      total: batch.total
    })),
    grouped = groupEmailedOrganizations(users, systemId, policies).map(policy => ({
      key: `GROUP:${policy.organization.toUpperCase()}`,
      organization: policy.organization,
      emails: Array.from(new Set(policy.groupEmails.map(email => email.trim().toLowerCase()))),
      number: 1,
      total: 1
    }));
  return [...direct, ...grouped].sort(
    (left, right) => left.organization.localeCompare(right.organization) || left.number - right.number
  );
}
