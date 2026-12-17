import {
  artifactKindFromFilename,
  evidenceDateIsInFuture,
  fileTokens,
  filenameIdentityMatches,
  parseDate,
  saarLabelFromFilename
} from '../filename-utils.ts';
import {buildTrackerFilename} from '../document-renamer-utils.ts';
import type {OrganizationNoticePolicy} from '../domain/organization-notice-policy.ts';
import type {
  OutlookHeldItem,
  OutlookHeldList,
  OutlookHeldReason,
  OutlookIntakeFile,
  OutlookIntakeResult
} from '../infrastructure/outlook-intake-contract.ts';

/** How far back Check Outlook reads. The launcher accepts 1 to 90 days; these are the choices offered. */
export const outlookIntakeLookbackChoices = [
  {days: 1, label: '1 day'},
  {days: 3, label: '3 days'},
  {days: 7, label: '1 week'},
  {days: 14, label: '2 weeks'},
  {days: 21, label: '3 weeks'},
  {days: 28, label: '4 weeks'}
] as const;
/** Preselected Look Back: one day suits a daily check; a longer period catches up after time away. */
export const outlookIntakeLookbackDays = 1;

/** "the last day", "the last 3 days", "the last week", "the last 2 weeks". */
export function outlookIntakeWindow(days: number) {
  if (days === 1) return 'the last day';
  if (days === 7) return 'the last week';
  return days % 7 === 0 ? `the last ${days / 7} weeks` : `the last ${days} days`;
}

type IntakeUser = {systemId: string; email: string; last: string; first: string};

const address = (value: string) => value.trim().toLowerCase();

/** Official Emails of this system's users: the only senders whose attachments intake will copy. */
export function outlookIntakeSenders(users: readonly IntakeUser[], systemId: string) {
  return Array.from(
    new Set(
      users
        .filter(user => user.systemId === systemId)
        .map(user => address(user.email))
        .filter(email => /^[^@\s]+@[^@\s]+$/.test(email))
    )
  ).sort();
}

/** Group emails of organizations whose users are not emailed directly, each with its organization. */
export function outlookIntakeGroupSenders(policies: readonly OrganizationNoticePolicy[] = []) {
  return policies.flatMap(policy =>
    policy.groupEmails.map(email => ({email: address(email), organization: policy.organization}))
  );
}

export function outlookIntakeRequest(
  users: readonly IntakeUser[],
  systemId: string,
  days: number = outlookIntakeLookbackDays,
  policies: readonly OrganizationNoticePolicy[] = []
) {
  if (!outlookIntakeLookbackChoices.some(choice => choice.days === days))
    throw new Error('Choose how far back to check Outlook.');
  const senders = outlookIntakeSenders(users, systemId),
    groupSenders = outlookIntakeGroupSenders(policies);
  if (!senders.length && !groupSenders.length)
    throw new Error(
      'No user in this information system has an Official Email, so there is no approved sender to accept evidence from.'
    );
  return JSON.stringify({senders, days, ...(groupSenders.length ? {groupSenders} : {})});
}

/** A copied file named for someone other than its sender (for example, sent by a supervisor) needs a closer look in Sync review. */
export function sentOnBehalf(
  file: OutlookIntakeFile,
  users: readonly IntakeUser[],
  systemId: string,
  policies: readonly OrganizationNoticePolicy[] = []
) {
  if (outlookIntakeGroupSenders(policies).some(group => group.email === address(file.sender))) return true;
  const senders = users.filter(user => user.systemId === systemId && address(user.email) === address(file.sender));
  return senders.length > 0 && !senders.some(user => filenameIdentityMatches(file.filename, user));
}

/** Shown while the Outlook folder picker is open because Check Outlook has no usable folder on this computer. */
export function outlookFolderPrompt(missing?: string) {
  return `${missing ? `Outlook can no longer find the saved folder ${missing}. Choose it again` : 'Choose the Outlook folder to check'} in the Outlook window. It may open behind this window.`;
}

/** The sentence above the results table: what happened and what to do next, without the per-category counts the table shows. */
export function outlookIntakeLead(result: OutlookIntakeResult, days: number = outlookIntakeLookbackDays) {
  const copied = result.saved.filter(file => !file.newSaars).length,
    returned = result.saved.length - copied,
    folder = result.folder || 'Outlook',
    plural = (count: number, word: string) => `${count} ${word}${count === 1 ? '' : 's'}`;
  const forSync = copied
      ? `Copied ${plural(copied, 'PDF')} from ${folder}. Start Daily Sync to review ${copied === 1 ? 'it' : 'them'}; no user record changes until you approve.`
      : '',
    forRequests = returned
      ? `${copied ? 'Also copied' : 'Copied'} ${plural(returned, 'returned SAAR')}${copied ? '' : ` from ${folder}`} to New SAARs folders. Open SAAR Requests to process ${returned === 1 ? 'it' : 'them'}.`
      : '';
  const lead =
    copied || returned ? [forSync, forRequests].filter(Boolean).join(' ') : `No new evidence was found in ${folder}.`;
  return `${lead} Read ${plural(result.scanned, 'message')} from ${outlookIntakeWindow(days)}${result.previouslyProcessed ? `, ${result.previouslyProcessed} of them already checked` : ''}.`;
}

export type OutlookIntakeRow = {
  key: 'copied' | 'new-saars' | 'recorded' | 'duplicate' | 'held' | 'skipped';
  label: string;
  meaning: string;
  files: OutlookIntakeFile[];
};

/**
 * One row per outcome, always in the same order, so the operator can see at a glance where every attachment went. The
 * New SAARs row shows only when Check Outlook routed a returned SAAR there.
 */
export function outlookIntakeRows(result: OutlookIntakeResult): OutlookIntakeRow[] {
  const returned = result.saved.filter(file => file.newSaars),
    held = result.skipped.filter(file => file.held),
    recorded = result.skipped.filter(file => !file.held && file.recorded),
    duplicates = result.skipped.filter(file => !file.held && !file.recorded && file.duplicate),
    other = result.skipped.filter(file => !file.held && !file.recorded && !file.duplicate);
  return [
    {
      key: 'copied',
      label: 'Copied to Organization Folder',
      meaning: 'Waiting for your review in Daily Sync.',
      files: result.saved.filter(file => !file.newSaars)
    },
    ...(returned.length
      ? [
          {
            key: 'new-saars' as const,
            label: 'Copied to New SAARs Folder',
            meaning:
              "Returned SAARs that belong to an open SAAR request. Each waits in its organization's New SAARs folder for SAAR Requests; Sync does not pick them up.",
            files: returned
          }
        ]
      : []),
    {
      key: 'recorded',
      label: 'Already Recorded',
      meaning: 'This exact PDF is already in the records, so it was not copied.',
      files: recorded
    },
    {
      key: 'duplicate',
      label: 'Duplicates',
      meaning:
        'The same PDF is already waiting for Sync, in a New SAARs folder or in Needs Attention, or came in another email.',
      files: duplicates
    },
    {
      key: 'held',
      label: 'Needs Attention',
      meaning: 'Correct or dismiss each one in Needs Attention below.',
      files: held
    },
    {key: 'skipped', label: 'Skipped', meaning: 'Not copied. Each file shows why.', files: other}
  ];
}

export const outlookHeldReasonLabel: Record<OutlookHeldReason, string> = {
  sender: 'Unknown Sender',
  filename: 'Filename Not Recognized',
  organization: 'Organization Not Found',
  conflict: 'Name Already Waiting',
  invalid: 'Not a Usable PDF',
  'same-name': 'Same Name as Recorded Document'
};

/** Held reasons the operator fixes by building a new standard filename. */
export function outlookHeldBuildsFilename(reason: OutlookHeldReason) {
  return reason === 'filename' || reason === 'sender' || reason === 'same-name';
}

export type OutlookHeldAction = 'retry' | 'correct' | 'copy-for-review' | 'dismiss';

/** The buttons a held attachment offers. */
export function outlookHeldActions(reason: OutlookHeldReason): OutlookHeldAction[] {
  if (reason === 'conflict') return ['retry', 'dismiss'];
  if (reason === 'invalid') return ['dismiss'];
  if (reason === 'same-name') return ['correct', 'copy-for-review', 'dismiss'];
  return ['correct', 'dismiss'];
}

/** Copies a same-name hold under its own name to organization intake, to compare it with the recorded version in Sync. */
export function outlookHeldCopyForReview(item: OutlookHeldItem) {
  if (item.reason !== 'same-name')
    throw new Error('Copy for Review is only for an attachment with the same name as a recorded document.');
  return JSON.stringify({id: item.id, organization: item.organization, override: true});
}

/**
 * The status after Correct, Retry, or Copy for Review: where the attachment was copied, or, when the corrected
 * name belongs to a recorded document, that the attachment is now a same-name hold under that name.
 */
export function outlookHeldFixStatus(id: string, next: OutlookHeldList) {
  if (next.assigned?.newSaars)
    return `Copied ${next.assigned.filename} to ${next.assigned.organization} New SAARs. Open SAAR Requests to process it.`;
  if (next.assigned)
    return `Copied ${next.assigned.filename} to the ${next.assigned.organization} folder. Run Daily Sync to review it.`;
  const moved = next.held.find(item => item.id === id && item.reason === 'same-name');
  return moved
    ? `A recorded document is already named ${moved.filename}, so it was not copied. It is now listed as ${outlookHeldReasonLabel['same-name']}: choose Copy for Review to compare it with the recorded version in Sync, Correct to use another name, or Dismiss.`
    : '';
}

/** What the operator corrects for each held attachment. Daily Sync still validates the PDF afterward. */
export type OutlookHeldDraft = {
  userId: string;
  organization: string;
  kind: string;
  date: string;
  role: '' | 'GEN' | 'PRIV';
  privilegedType: string;
};
type DraftUser = IntakeUser & {id: string; organization: string; privilegedTypes: readonly string[]};

/** The one item of a one-item list; undefined for any other length. */
const onlyItem = <T>(items: readonly T[]) => (items.length === 1 ? items[0] : undefined);
const isoDate = (date: Date | undefined) => (date ? date.toISOString().slice(0, 10) : '');

/** Prefills the correction from the filename and sender so the operator usually changes only the field that failed. */
export function outlookHeldDraft(
  item: OutlookHeldItem,
  users: readonly DraftUser[],
  systemId: string,
  organizations: readonly string[]
): OutlookHeldDraft {
  const own = users.filter(user => user.systemId === systemId),
    byName = own.filter(user => filenameIdentityMatches(item.filename, user)),
    bySender = own.filter(user => address(user.email) === address(item.sender));
  const user = byName.length === 1 ? byName[0] : bySender.length === 1 ? bySender[0] : undefined,
    key = (value: string) => value.toUpperCase().replace(/[^A-Z0-9]+/g, ''),
    known = (value: string) =>
      value.trim() ? (organizations.find(organization => key(organization) === key(value)) ?? '') : '';
  // The role comes from the SAAR's own GEN or PRIV marker, a whole word, never from a name such as Privett or Genco.
  const kind = artifactKindFromFilename(item.filename) ?? '',
    label = kind === 'SAAR' ? saarLabelFromFilename(item.filename) : undefined,
    tokens = fileTokens(item.filename),
    role: OutlookHeldDraft['role'] =
      kind !== 'SAAR'
        ? ''
        : (label?.role ??
          (tokens.has('PRIV') || tokens.has('PRIVILEGED')
            ? 'PRIV'
            : tokens.has('GEN') || tokens.has('GENERAL')
              ? 'GEN'
              : ''));
  return {
    userId: user?.id ?? '',
    organization: known(item.organization) || known(item.code) || known(user?.organization ?? ''),
    kind,
    date: isoDate(parseDate(item.filename)),
    role,
    privilegedType: role !== 'PRIV' ? '' : (label?.privilegedType ?? onlyItem(user?.privilegedTypes ?? []) ?? '')
  };
}

const sameOrganization = (left: string, right: string) => left.trim().toUpperCase() === right.trim().toUpperCase();

/**
 * The users to offer for a held attachment: those in the chosen organization, or everyone when none is chosen.
 * The selected user stays listed, so a user prefilled from the sender still shows when their organization differs.
 */
export function outlookHeldUserChoices<User extends {id: string; organization: string}>(
  users: readonly User[],
  organization: string,
  selectedId = ''
): User[] {
  if (!organization.trim()) return [...users];
  return users.filter(user => sameOrganization(user.organization, organization) || user.id === selectedId);
}

/** Choosing an organization keeps the selected user only when that user belongs to it. */
export function outlookHeldOrganizationChange(
  draft: OutlookHeldDraft,
  organization: string,
  users: readonly {id: string; organization: string}[]
): OutlookHeldDraft {
  const user = users.find(item => item.id === draft.userId),
    outside = !!user && !!organization.trim() && !sameOrganization(user.organization, organization);
  return {...draft, organization, userId: outside ? '' : draft.userId};
}

/** The standard evidence filename for a completed draft, or why it cannot be built yet. */
export function outlookHeldFilename(
  draft: OutlookHeldDraft,
  users: readonly DraftUser[]
): {filename: string} | {problem: string} {
  const user = users.find(candidate => candidate.id === draft.userId);
  if (!user) return {problem: 'Choose the user this file belongs to.'};
  if (!draft.organization) return {problem: 'Choose the organization.'};
  if (!draft.kind) return {problem: 'Choose the document type.'};
  if (!/^\d{4}-\d{2}-\d{2}$/.test(draft.date)) return {problem: 'Enter the document date.'};
  if (evidenceDateIsInFuture(new Date(`${draft.date}T00:00:00Z`)))
    return {problem: 'The document date cannot be in the future.'};
  if (draft.kind === 'SAAR' && !draft.role) return {problem: 'Choose whether the SAAR is General or Privileged.'};
  if (draft.kind === 'SAAR' && draft.role === 'PRIV' && !draft.privilegedType.trim())
    return {problem: 'Enter the privileged access type.'};
  const filename = buildTrackerFilename({
    kind: draft.kind,
    first: user.first,
    last: user.last,
    organization: draft.organization,
    date: draft.date,
    role: draft.kind === 'SAAR' ? draft.role : '',
    privilegedType: draft.privilegedType
  });
  return filename ? {filename} : {problem: 'These details do not make a valid evidence filename.'};
}

/** The launcher request that resolves one held attachment. */
export function outlookHeldCorrection(item: OutlookHeldItem, draft: OutlookHeldDraft, users: readonly DraftUser[]) {
  if (item.reason === 'invalid')
    throw new Error('This attachment is not a usable PDF. Dismiss it and ask the sender for a PDF.');
  if (item.reason === 'conflict') return JSON.stringify({id: item.id, organization: item.organization});
  if (item.reason === 'organization') {
    if (!draft.organization) throw new Error('Choose the organization.');
    return JSON.stringify({id: item.id, organization: draft.organization});
  }
  const built = outlookHeldFilename(draft, users);
  if ('problem' in built) throw new Error(built.problem);
  const user = users.find(candidate => candidate.id === draft.userId)!;
  return JSON.stringify({
    id: item.id,
    organization: draft.organization,
    filename: built.filename,
    forUser: `${user.last}, ${user.first}`
  });
}
