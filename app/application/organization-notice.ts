import {PDFDocument, PageSizes, StandardFonts, rgb, type PDFFont, type PDFPage} from 'pdf-lib';
import {drawableText as ascii} from '../pdf-drawable-text.ts';
import type {SystemRecord, UserRecord} from '../domain/tracker-models.ts';
import {isDateRecordedKind} from '../domain/training-completions.ts';
import {
  notificationFilenameStandard,
  notificationTemplateFor,
  outlookDraftSubject,
  type NotificationIssue,
  type NotificationTemplate
} from '../notification-utils.ts';
import {organizationCsv, systemDate} from './organization-share-email.ts';
import {applicationVersion} from '../version.ts';
import {isInProgressUser} from '../domain/user-account-status.ts';
import {refuseDuringCopies} from './late-copies.ts';

/** One user in an Organization Notice and the requirements the notice is about. */
export type OrganizationNoticeEntry = {user: UserRecord; issues: NotificationIssue[]};

export type OrganizationNoticeInput = {
  system: SystemRecord;
  organization: string;
  groupEmails: string[];
  entries: OrganizationNoticeEntry[];
  operator: string;
  generatedAt: Date;
  noticeId: string;
};

const filePart = (value: string, max: number) =>
  value
    .replace(/[^A-Za-z0-9-]+/g, '-')
    .replace(/^-+|-+$/g, '')
    .slice(0, max) || 'Organization';
const plural = (count: number, word: string) => `${count} ${word}${count === 1 ? '' : 's'}`;
const unique = (issues: readonly NotificationIssue[]) =>
  Array.from(new Map(issues.map(issue => [`${issue.state}:${issue.requirement}`, issue])).values());

export const newOrganizationNoticeId = () =>
  Array.from(crypto.getRandomValues(new Uint8Array(4)), byte => byte.toString(16).padStart(2, '0'))
    .join('')
    .toUpperCase();

/** Kept in the local copy, then copied to the system's Reports folder at Session Commit; the launcher attaches only names that match this pattern. */
export function organizationNoticeFilename(
  input: Pick<OrganizationNoticeInput, 'system' | 'organization' | 'generatedAt' | 'noticeId'>
) {
  const day = systemDate(input.system, input.generatedAt).replaceAll('-', '');
  return `Organization-Notice_${filePart(input.organization, 60)}_${day}_${filePart(input.noticeId, 16)}.pdf`;
}

/**
 * Entries sorted by name, each with its requirements de-duplicated; users with none are left out. In Progress users
 * (accounts still being created through an open SAAR request) are always left out: a notice is group mail.
 */
export function organizationNoticeEntries(entries: readonly OrganizationNoticeEntry[]) {
  return entries
    .filter(entry => !isInProgressUser(entry.user))
    .map(entry => ({user: entry.user, issues: unique(entry.issues)}))
    .filter(entry => entry.issues.length)
    .sort(
      (a, b) =>
        a.user.last.localeCompare(b.user.last) ||
        a.user.first.localeCompare(b.user.first) ||
        a.user.id.localeCompare(b.user.id)
    );
}

/** The managed templates that apply to any requirement in the notice. */
export function organizationNoticeTemplates(entries: readonly OrganizationNoticeEntry[]) {
  return Array.from(
    new Set(
      entries
        .flatMap(entry => entry.issues)
        .map(issue => notificationTemplateFor(issue.state, issue.requirement))
        .filter((value): value is Exclude<NotificationTemplate, null> => value !== null)
    )
  );
}

/** Every source of notice entries leaves out Missing or Overdue items under an active exception, so the notice says so. */
export const exceptedNotListed = 'Missing or overdue requirements under an active compliance exception are not listed.';

/** Subject and message to the organization's group email. The full list is in the attached report. */
export function organizationNoticeEmail(input: OrganizationNoticeInput, templates: readonly string[]) {
  const entries = organizationNoticeEntries(input.entries),
    issueCount = entries.reduce((total, entry) => total + entry.issues.length, 0),
    shown = entries.slice(0, 40),
    lines = shown.map(
      entry =>
        `• ${entry.user.last}, ${entry.user.first}: ${entry.issues.map(issue => `${issue.requirement} (${issue.state})`).join(', ')}`
    ),
    more = entries.length > shown.length ? `\n• and ${entries.length - shown.length} more in the attached report` : '',
    requirements = Array.from(new Set(entries.flatMap(entry => entry.issues.map(issue => issue.requirement)))).sort(),
    dateRecorded = requirements.filter(isDateRecordedKind),
    standards = requirements
      .filter(requirement => !isDateRecordedKind(requirement))
      .map(requirement => {
        const standard = notificationFilenameStandard(requirement);
        return `${requirement}\nFormat: ${standard.format}\nExample: ${standard.example}`;
      })
      .join('\n\n'),
    attached = `the R.A.P.T.O.R. Organization Notice (PDF) and a spreadsheet of the same users${templates.length ? ', with the forms they need' : ''}`;
  return {
    subject: outlookDraftSubject('Action Required', input.system.name, 'Account Documents', input.organization).slice(
      0,
      200
    ),
    body: `Sir/Ma'am,\n\n${input.organization} has asked that its users not be emailed directly about account documents, so this notice is sent to the organization instead. As of ${systemDate(input.system, input.generatedAt)}, ${plural(entries.length, 'user')} in ${input.organization} on ${input.system.name} ${entries.length === 1 ? 'has' : 'have'} ${plural(issueCount, 'requirement')} that ${issueCount === 1 ? 'is' : 'are'} missing, due within 30 days, or overdue:\n\n${lines.join('\n')}${more}\n\n${exceptedNotListed}\n\nAttached are ${attached}. Please have each listed user complete or provide the documents${standards ? ', using the file names below,' : ''} and send them to the system administration team. Let us know if a record appears incorrect.${dateRecorded.length ? `\n\n${dateRecorded.map(requirement => `${requirement}: no file is needed. Send the date each user completed it, and we record it.`).join('\n')}` : ''}${standards ? `\n\nIMPORTANT — REQUIRED FILE NAMES\n\n${standards}` : ''}\n\nFor security, this message will never ask for a password or other login credentials by email.\n\nThank you for your assistance.`
  };
}

/** The compliance spreadsheet for the users in the notice, in the format the launcher accepts as an attachment. */
export function organizationNoticeCsv(input: OrganizationNoticeInput) {
  const users = organizationNoticeEntries(input.entries).map(entry => entry.user);
  return organizationCsv(
    input.system,
    users,
    Array.from(new Set(users.map(user => user.organization))),
    input.generatedAt
  );
}

/** A one-to-several page PDF listing each user in the notice and what they need to provide. */
export async function createOrganizationNoticePdf(input: OrganizationNoticeInput) {
  const entries = organizationNoticeEntries(input.entries);
  if (!entries.length) throw new Error('No user in this organization has a requirement to include in a notice.');
  const document = await PDFDocument.create(),
    regular = await document.embedFont(StandardFonts.Helvetica),
    bold = await document.embedFont(StandardFonts.HelveticaBold),
    navy = rgb(0.07, 0.16, 0.28),
    green = rgb(0.04, 0.45, 0.34),
    gray = rgb(0.36, 0.41, 0.48),
    light = rgb(0.94, 0.96, 0.97),
    margin = 42,
    [width, height] = PageSizes.Letter,
    userColumn = {label: 'User', x: margin, width: 150},
    emailColumn = {label: 'Official Email', x: margin + 156, width: 170},
    requirementColumn = {label: 'Requirement and Status', x: margin + 332, width: width - margin * 2 - 332},
    columns = [userColumn, emailColumn, requirementColumn];
  document.setTitle(`Organization Notice - ${ascii(input.organization)} - ${ascii(input.system.name)}`);
  document.setAuthor('R.A.P.T.O.R.');
  document.setCreator(`R.A.P.T.O.R. ${applicationVersion}`);
  document.setCreationDate(input.generatedAt);
  let page!: PDFPage,
    y = 0;
  const text = (value: string, x: number, size: number, font: PDFFont = regular, color = navy) =>
    page.drawText(ascii(value), {x, y, size, font, color});
  const wrap = (value: string, font: PDFFont, size: number, maxWidth: number) => {
    const lines: string[] = [];
    let line = '';
    for (const word of ascii(value).split(/\s+/).filter(Boolean)) {
      let candidate = line ? `${line} ${word}` : word;
      if (font.widthOfTextAtSize(candidate, size) <= maxWidth) {
        line = candidate;
        continue;
      }
      if (line) lines.push(line);
      candidate = word;
      while (font.widthOfTextAtSize(candidate, size) > maxWidth && candidate.length > 1) {
        let cut = candidate.length - 1;
        while (cut > 1 && font.widthOfTextAtSize(candidate.slice(0, cut), size) > maxWidth) cut--;
        lines.push(candidate.slice(0, cut));
        candidate = candidate.slice(cut);
      }
      line = candidate;
    }
    if (line) lines.push(line);
    return lines.length ? lines : [''];
  };
  const header = () => {
    y -= 16;
    page.drawRectangle({x: margin - 4, y: y - 5, width: width - margin * 2 + 8, height: 18, color: light});
    for (const column of columns) text(column.label, column.x, 8.5, bold);
    y -= 18;
  };
  const newPage = (withHeader: boolean) => {
    page = document.addPage(PageSizes.Letter);
    y = height - margin;
    text('R.A.P.T.O.R. - ROLE-BASED ACCESS PERSONNEL TRACKING & OVERSIGHT - ROCKNET', margin, 8, bold, green);
    y -= 6;
    if (withHeader) header();
  };
  newPage(false);
  y -= 26;
  text('Organization Notice', margin, 22, bold);
  y -= 22;
  text(`${input.organization} - ${input.system.name}`, margin, 12, bold, gray);
  y -= 24;
  const issueCount = entries.reduce((total, entry) => total + entry.issues.length, 0),
    details: [string, string][] = [
      ['Organization', input.organization],
      ['Information system', input.system.name],
      ['As of', systemDate(input.system, input.generatedAt)],
      ['Sent to', input.groupEmails.join(', ')],
      ['Users listed', String(entries.length)],
      ['Requirements listed', String(issueCount)],
      ['Prepared by', input.operator],
      ['Notice', input.noticeId]
    ];
  for (const [label, value] of details) {
    text(label, margin, 9, bold, gray);
    const lines = wrap(value, regular, 9.5, width - margin * 2 - 130);
    for (const [index, line] of lines.entries()) {
      text(line, margin + 130, 9.5);
      if (index < lines.length - 1) y -= 12;
    }
    y -= 15;
  }
  y -= 4;
  for (const line of wrap(
    `${input.organization} has asked that its users not be emailed directly. Each user below has a requirement that is missing, due within 30 days, or overdue. ${exceptedNotListed} Please have them provide the documents to the system administration team using the required file names.`,
    regular,
    9.5,
    width - margin * 2
  )) {
    text(line, margin, 9.5, regular, gray);
    y -= 13;
  }
  header();
  for (const entry of entries) {
    const cells = [
        {column: userColumn, lines: wrap(`${entry.user.last}, ${entry.user.first}`, regular, 9, userColumn.width)},
        {column: emailColumn, lines: wrap(entry.user.email || 'No Official Email', regular, 9, emailColumn.width)},
        {
          column: requirementColumn,
          lines: entry.issues.flatMap(issue =>
            wrap(`${issue.requirement} - ${issue.state}`, regular, 9, requirementColumn.width)
          )
        }
      ],
      rows = Math.max(...cells.map(cell => cell.lines.length)),
      needed = rows * 12 + 8;
    if (y - needed < 54) newPage(true);
    for (let row = 0; row < rows; row++) {
      for (const {column, lines} of cells) {
        const line = lines[row];
        if (line) text(line, column.x, 9);
      }
      y -= 12;
    }
    page.drawLine({
      start: {x: margin - 4, y: y + 4},
      end: {x: width - margin + 4, y: y + 4},
      thickness: 0.5,
      color: light
    });
    y -= 6;
  }
  const pages = document.getPages();
  for (const [index, item] of pages.entries())
    item.drawText(ascii(`Organization Notice ${input.noticeId} - page ${index + 1} of ${pages.length}`), {
      x: margin,
      y: 28,
      size: 7.5,
      font: regular,
      color: gray
    });
  return document.save();
}

/** What preparing a notice needs from the route component: storage, audit, history and Outlook. */
export type OrganizationNoticeServices = {
  /** True when this session can attach files (the portable application). */
  portable: boolean;
  storeReport: (filename: string, bytes: Uint8Array) => Promise<{filename: string; sha256: string}>;
  audit: (action: string) => Promise<boolean>;
  /** Saves one notice-history entry on each listed user. */
  recordHistory: (userIds: string[], description: (user: UserRecord) => string) => Promise<void>;
  draft: (request: {
    to: string;
    subject: string;
    body: string;
    reportFilename: string;
    reportSha256: string;
    attachmentFilename: string;
    attachmentText: string;
    templateTypes: string[];
    auditSystemIds: string[];
  }) => Promise<string | null>;
};

/**
 * Builds the Organization Notice for one organization whose users are not
 * emailed directly: a PDF stored in Reports, a spreadsheet of the same users,
 * and an Outlook draft to the group email with both attached (and any
 * applicable templates). Nothing is sent; the operator reviews the draft.
 * Nothing is stored or recorded while the draft would have to wait for the
 * copies of the last Commit.
 */
export async function prepareOrganizationNotice(input: OrganizationNoticeInput, services: OrganizationNoticeServices) {
  refuseDuringCopies(input.system.id);
  if (!services.portable)
    throw new Error(
      'Organization notices need R.A.P.T.O.R. opened from its Windows launcher to attach the report and spreadsheet.'
    );
  if (!input.groupEmails.length) throw new Error(`Add a group email for ${input.organization} first.`);
  const entries = organizationNoticeEntries(input.entries);
  if (!entries.length) throw new Error(`No ${input.organization} user has a requirement to include in a notice.`);
  const notice = {...input, entries},
    templates = organizationNoticeTemplates(entries),
    bytes = await createOrganizationNoticePdf(notice),
    stored = await services.storeReport(organizationNoticeFilename(notice), bytes),
    csv = organizationNoticeCsv(notice),
    email = organizationNoticeEmail(notice, templates),
    issueCount = entries.reduce((total, entry) => total + entry.issues.length, 0),
    groupEmails = input.groupEmails.join(', ');
  if (
    !(await services.audit(
      `PREPARE ORGANIZATION NOTICE: organization ${input.organization}; group email ${groupEmails}; ${plural(entries.length, 'user')}; ${plural(issueCount, 'requirement')}; notice ${input.noticeId}; report ${stored.filename}; SHA-256 ${stored.sha256}; spreadsheet ${csv.filename}; managed templates ${templates.length ? templates.join(', ') : 'none'}`
    ))
  )
    throw new Error('The audit record could not be written, so the organization notice draft was not opened.');
  const issuesById = new Map(entries.map(entry => [entry.user.id, entry.issues]));
  await services.recordHistory(
    entries.map(entry => entry.user.id),
    user =>
      `Organization notice ${input.noticeId} prepared for ${input.organization} via organization group email ${groupEmails}; requirements: ${(issuesById.get(user.id) ?? []).map(issue => `${issue.requirement} (${issue.state})`).join(', ')}. ${input.organization} users are not emailed directly. Outlook controls final sending, so this entry records draft preparation rather than delivery confirmation.`
  );
  const operationId = await services.draft({
    to: input.groupEmails.join('; '),
    subject: email.subject,
    body: email.body,
    reportFilename: stored.filename,
    reportSha256: stored.sha256,
    attachmentFilename: csv.filename,
    attachmentText: csv.csv,
    templateTypes: templates,
    auditSystemIds: [input.system.id]
  });
  return {
    filename: stored.filename,
    users: entries.length,
    message: `Organization notice for ${input.organization} queued to ${groupEmails} with the report, the spreadsheet${templates.length ? ` and ${plural(templates.length, 'template')}` : ''} attached${operationId ? ` · Operation ${operationId}` : ''}. It may take a moment for Outlook to display it.`
  };
}
