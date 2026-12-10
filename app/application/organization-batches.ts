import {notificationRecipientBatches} from '../workflow-utils.ts';

/** One BCC batch holding the users of a single organization, numbered within that organization. */
export type OrganizationBatch<T> = {
  key: string;
  organization: string;
  emails: string[];
  items: T[];
  number: number;
  total: number;
};

const validEmail = (value: string) => value.length <= 254 && /^[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}$/i.test(value);

/**
 * Splits recipients into BCC batches that each hold one organization's users, so each organization's users can be
 * emailed separately in the usual BCC format. Organizations are matched without regard to case and sorted by name;
 * large organizations are split into safe-size batches numbered within the organization. Items without a valid
 * email are left out.
 */
export function batchByOrganization<T>(
  items: readonly T[],
  organizationOf: (item: T) => string,
  emailOf: (item: T) => string
): OrganizationBatch<T>[] {
  const groups = new Map<string, {organization: string; items: T[]}>();
  for (const item of items) {
    const email = emailOf(item).trim();
    if (!validEmail(email)) continue;
    const organization = organizationOf(item).trim() || 'No Organization',
      key = organization.toUpperCase(),
      group = groups.get(key) ?? {organization, items: []};
    group.items.push(item);
    groups.set(key, group);
  }
  return Array.from(groups.values())
    .sort((left, right) => left.organization.localeCompare(right.organization))
    .flatMap(group => {
      const batches = notificationRecipientBatches(group.items.map(item => emailOf(item)));
      return batches.map((emails, index) => {
        const set = new Set(emails);
        return {
          key: `${group.organization.toUpperCase()}:${index + 1}`,
          organization: group.organization,
          emails,
          items: group.items.filter(item => set.has(emailOf(item).trim().toLowerCase())),
          number: index + 1,
          total: batches.length
        };
      });
    });
}

/** Button text for one batch: "Open LM Batch 1 of 2 (40)" or, when not split by organization, "Open Batch 1 of 2 (40)". */
export const batchLabel = (batch: {organization?: string; number: number; total: number; emails: readonly string[]}) =>
  `Open ${batch.organization ? `${batch.organization} ` : ''}Batch ${batch.number} of ${batch.total} (${batch.emails.length})`;
