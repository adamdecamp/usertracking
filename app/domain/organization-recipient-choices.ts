import {sortContacts, type OrganizationContact} from './organization-contacts.ts';
import type {OrganizationNoticePolicy} from './organization-notice-policy.ts';

export type OrganizationRecipientChoice = {email: string; label: string};
export type OrganizationRecipientGroup = {
  label: 'Group emails' | 'Distribution lists' | 'Contacts';
  choices: OrganizationRecipientChoice[];
};

const key = (value: string) => value.trim().toUpperCase();
/** GRP Email, or a custom position such as "Group Mailbox" or "Shared Inbox". */
const groupMailbox = (position: string) =>
  key(position) === 'GRP EMAIL' ||
  (/\b(grp|group|shared|org|organization)\b/i.test(position) && /\b(e-?mail|mail ?box|inbox)\b/i.test(position));
/** Distro List, or a custom position such as "Distribution List" or "Distro". */
const distributionList = (position: string) =>
  key(position) === 'DISTRO LIST' || /\bdistro\b|\bdistribution\s+(list|group)\b/i.test(position);

/**
 * Addresses to offer when a SAAR draft goes to an organization: its group emails (the Direct User Email setting and GRP
 * Email contacts), its distribution lists, then its other contacts in standard position order and then A-Z. Each email
 * address is offered once (any case); only email entries are offered, one choice for each address a contact has.
 * Groups with nothing in them are left out.
 */
export function organizationRecipientChoices(
  contacts: readonly OrganizationContact[],
  noticePolicies: readonly OrganizationNoticePolicy[],
  organization: string
): OrganizationRecipientGroup[] {
  const wanted = key(organization);
  if (!wanted) return [];
  const seen = new Set<string>(),
    groups: Record<OrganizationRecipientGroup['label'], OrganizationRecipientChoice[]> = {
      'Group emails': [],
      'Distribution lists': [],
      Contacts: []
    };
  const add = (group: OrganizationRecipientGroup['label'], email: string, label: string) => {
    const address = email.trim();
    if (!address || seen.has(address.toLowerCase())) return;
    seen.add(address.toLowerCase());
    groups[group].push({email: address, label});
  };
  for (const policy of noticePolicies)
    if (key(policy.organization) === wanted)
      for (const email of policy.groupEmails) add('Group emails', email, `${email.trim()} (from Direct User Email)`);
  const own = sortContacts(contacts.filter(contact => key(contact.organization) === wanted)),
    byName = (left: OrganizationContact, right: OrganizationContact) => left.name.localeCompare(right.name);
  for (const contact of own.filter(item => groupMailbox(item.position)).sort(byName))
    for (const method of contact.methods)
      if (method.type === 'Email') add('Group emails', method.value, `${contact.name} — ${method.value.trim()}`);
  for (const contact of own
    .filter(item => !groupMailbox(item.position) && distributionList(item.position))
    .sort(byName))
    for (const method of contact.methods)
      if (method.type === 'Email') add('Distribution lists', method.value, `${contact.name} — ${method.value.trim()}`);
  for (const contact of own.filter(item => !groupMailbox(item.position) && !distributionList(item.position)))
    for (const method of contact.methods)
      if (method.type === 'Email')
        add('Contacts', method.value, `${contact.name}, ${contact.position} — ${method.value.trim()}`);
  return (['Group emails', 'Distribution lists', 'Contacts'] as const)
    .map(label => ({label, choices: groups[label]}))
    .filter(group => group.choices.length > 0);
}
