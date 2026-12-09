import {validContactEmail} from './organization-contacts.ts';

/**
 * Manifest v12: organizations that asked RAPTOR not to email their users
 * directly. While a policy exists for an organization, notices about its users
 * go to its group email as one Organization Notice package instead.
 */
export type OrganizationNoticePolicy = {organization: string; groupEmails: string[]};

export const noticePolicyLimits = {perSystem: 500, organization: 200, emails: 4, email: 254} as const;

const key = (value: string) => value.trim().toUpperCase();
const oneLine = (value: string) =>
  value
    .replace(/[\r\n\t]+/g, ' ')
    .replace(/\s+/g, ' ')
    .trim();
const bounded = (value: unknown, max: number): value is string =>
  typeof value === 'string' && value.length <= max && !/[\r\n\u0000]/.test(value);

export function decodeOrganizationNoticePolicies(value: unknown): OrganizationNoticePolicy[] | undefined {
  if (!Array.isArray(value) || value.length > noticePolicyLimits.perSystem) return;
  const policies: OrganizationNoticePolicy[] = [],
    organizations = new Set<string>();
  for (const item of value) {
    if (!item || typeof item !== 'object' || Array.isArray(item)) return;
    const raw = item as Record<string, unknown>;
    if (
      !bounded(raw.organization, noticePolicyLimits.organization) ||
      !raw.organization.trim() ||
      organizations.has(key(raw.organization)) ||
      !Array.isArray(raw.groupEmails) ||
      raw.groupEmails.length < 1 ||
      raw.groupEmails.length > noticePolicyLimits.emails
    )
      return;
    const emails: string[] = [];
    for (const email of raw.groupEmails) {
      if (!bounded(email, noticePolicyLimits.email) || !validContactEmail(email)) return;
      if (emails.some(existing => existing.toLowerCase() === email.toLowerCase())) return;
      emails.push(email);
    }
    organizations.add(key(raw.organization));
    policies.push({organization: raw.organization, groupEmails: emails});
  }
  return policies;
}

/** Splits what the operator typed (semicolons, commas or spaces) into addresses. */
export function parseGroupEmails(value: string) {
  return value
    .split(/[;,\s]+/)
    .map(item => item.trim())
    .filter(Boolean);
}

/** Cleans one policy from the editor, or throws an operator-readable reason. */
export function normalizeNoticePolicy(
  input: {organization: string; groupEmails: readonly string[]},
  organizations: readonly string[]
): OrganizationNoticePolicy {
  const organization = organizations.find(value => key(value) === key(oneLine(input.organization)));
  if (!organization) throw new Error('Choose an organization in this information system.');
  const emails: string[] = [];
  for (const raw of input.groupEmails) {
    const email = raw.trim().toLowerCase();
    if (!email) continue;
    if (!validContactEmail(email)) throw new Error(`${email} is not a valid email address.`);
    if (!emails.includes(email)) emails.push(email);
  }
  if (!emails.length)
    throw new Error('Enter the organization’s group email before turning off direct emails to its users.');
  if (emails.length > noticePolicyLimits.emails)
    throw new Error(`Enter at most ${noticePolicyLimits.emails} group email addresses.`);
  return {organization, groupEmails: emails};
}

/** The policy that stops direct emails to this organization's users, if there is one. */
export function noticePolicyFor(policies: readonly OrganizationNoticePolicy[] | undefined, organization: string) {
  return (policies ?? []).find(policy => key(policy.organization) === key(organization));
}

/** Replaces, adds, or (with groupEmails undefined) removes one organization's policy. */
export function withNoticePolicy(
  policies: readonly OrganizationNoticePolicy[] | undefined,
  organization: string,
  next: OrganizationNoticePolicy | undefined
) {
  const rest = (policies ?? []).filter(policy => key(policy.organization) !== key(organization));
  return next ? [...rest, next].sort((left, right) => left.organization.localeCompare(right.organization)) : rest;
}

/** Audit wording for one policy change. */
export function describeNoticePolicyChange(
  organization: string,
  previous: OrganizationNoticePolicy | undefined,
  next: OrganizationNoticePolicy | undefined
) {
  if (!previous && next)
    return `TURN OFF DIRECT USER EMAIL: organization ${organization}; notices go to group email ${next.groupEmails.join(', ')}`;
  if (previous && !next)
    return `TURN ON DIRECT USER EMAIL: organization ${organization}; group email ${previous.groupEmails.join(', ')} no longer used for notices`;
  if (previous && next)
    return `CHANGE ORGANIZATION GROUP EMAIL: organization ${organization}; ${previous.groupEmails.join(', ')} to ${next.groupEmails.join(', ')}`;
  return '';
}

/** Every policy change between two saved lists, for the system-edit audit line. */
export function describeNoticePolicyChanges(
  previous: readonly OrganizationNoticePolicy[] | undefined,
  next: readonly OrganizationNoticePolicy[] | undefined
) {
  const organizations = new Map<string, string>();
  for (const policy of [...(previous ?? []), ...(next ?? [])])
    if (!organizations.has(key(policy.organization))) organizations.set(key(policy.organization), policy.organization);
  return Array.from(organizations.values())
    .sort((left, right) => left.localeCompare(right))
    .map(organization => {
      const before = noticePolicyFor(previous, organization),
        after = noticePolicyFor(next, organization);
      if (before && after && before.groupEmails.join(',') === after.groupEmails.join(',')) return '';
      return describeNoticePolicyChange(organization, before, after);
    })
    .filter(Boolean)
    .join('; ');
}
