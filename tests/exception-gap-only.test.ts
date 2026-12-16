import assert from 'node:assert/strict';
import test from 'node:test';
import {readSource} from './support/read-source.ts';
import {individualOutstandingDrafts, outstandingIssues} from '../app/application/outstanding-requirements.ts';
import {csvRows} from '../app/csv-utils.ts';
import * as statusUtils from '../app/user-status-utils.ts';
import {gapExceptionFor} from '../app/user-status-utils.ts';
import type {SystemRecord, UserRecord} from '../app/domain/tracker-models.ts';

// An exception covers an item only while it is Missing or Overdue. Once the item is Current again the exception
// stays on record through its end date, but due-soon reminders go out and the item is not shown as excepted.
const kind = 'DoD Cyber Cert',
  asOf = new Date('2026-12-09T12:00:00Z'),
  system: SystemRecord = {id: 's1', name: 'Synthetic System', type: 'Test', organization: 'GOV', archived: false},
  months = ['JAN', 'FEB', 'MAR', 'APR', 'MAY', 'JUN', 'JUL', 'AUG', 'SEP', 'OCT', 'NOV', 'DEC'],
  ddmmmyyyy = (date: Date) =>
    `${String(date.getUTCDate()).padStart(2, '0')}${months[date.getUTCMonth()] ?? ''}${date.getUTCFullYear()}`,
  isoDay = (date: Date) => date.toISOString().slice(0, 10),
  user = (evidenceDate: Date | undefined, expiresOn: string, createdAt: string): UserRecord => ({
    id: 'u1',
    systemId: 's1',
    organization: 'GOV',
    affiliatedOrganizations: [],
    last: 'Doe',
    first: 'Jane',
    middle: '',
    email: 'jane.doe@example.test',
    disabled: false,
    roles: ['General'],
    privilegedUsernames: [],
    privilegedTypes: [],
    artifacts: evidenceDate ? [{kind, filename: `Doe_Jane_GOV_DoD_Cyber_Cert_${ddmmmyyyy(evidenceDate)}.pdf`}] : [],
    changes: [],
    exceptions: [
      {
        id: 'e1',
        artifact: kind,
        reason: 'Synthetic exception',
        approvedBy: 'Synthetic Approver',
        createdAt,
        createdBy: 'Synthetic Operator',
        expiresOn
      }
    ]
  }),
  // Evidence dated 20 Dec 2025 is Current and due within 30 days on 9 Dec 2026, and Overdue on 5 Jan 2027.
  renewed = user(new Date('2025-12-20T00:00:00Z'), '2027-01-31', '2026-12-01T12:00:00.000Z');

test('the item is required, Current and due soon, and the exception is still on record', () => {
  assert.ok(statusUtils.requiredKinds(renewed).includes(kind));
  assert.equal(statusUtils.statusFor(renewed, kind, asOf), 'Current');
  assert.equal(statusUtils.isDueWithin30Days(renewed, kind, asOf), true);
  assert.equal(statusUtils.exceptionFor(renewed, kind, asOf)?.id, 'e1');
});

test('an exception covers an item only while it is Missing or Overdue', () => {
  assert.equal(gapExceptionFor(renewed, kind, asOf), undefined, 'a Current item is not excepted');
  const lapsed = new Date('2027-01-05T12:00:00Z');
  assert.equal(statusUtils.statusFor(renewed, kind, lapsed), 'Overdue');
  assert.equal(gapExceptionFor(renewed, kind, lapsed)?.id, 'e1', 'a lapse before the end date is covered again');
  const missing = user(undefined, '2027-01-31', '2026-12-01T12:00:00.000Z');
  assert.equal(gapExceptionFor(missing, kind, asOf)?.id, 'e1', 'a Missing item is excepted');
});

test('a due-soon item with an exception on record still gets a reminder', () => {
  assert.deepEqual(
    outstandingIssues(renewed, asOf).filter(issue => issue.requirement === kind),
    [{state: 'Due Within 30 Days', requirement: kind}]
  );
  const drafts = individualOutstandingDrafts(system, [renewed], 'all', asOf);
  assert.ok(
    drafts.ready.some(entry => entry.issues.some(issue => issue.requirement === kind)),
    'the per-user draft lists the due-soon item'
  );
});

test('the State CSV export does not list an exception on a Current row', () => {
  const now = new Date(),
    current = user(
      new Date(now.getTime() - 200 * 86_400_000),
      isoDay(new Date(now.getTime() + 60 * 86_400_000)),
      new Date(now.getTime() - 86_400_000).toISOString()
    );
  assert.equal(statusUtils.statusFor(current, kind, now), 'Current');
  assert.ok(statusUtils.exceptionFor(current, kind, now), 'the exception is still on record');
  const [header = [], ...lines] = csvRows([current], [system], [kind])
      .split('\n')
      .map(line => line.split('","').map(cell => cell.replace(/^"|"$/g, ''))),
    column = header.indexOf('Active exception');
  assert.ok(column >= 0);
  assert.deepEqual(
    lines.map(line => line[column]),
    ['No']
  );
});

test('every reminder and display path uses the gap-only exception', () => {
  const directory = readSource(new URL('../app/components/DirectoryRow.tsx', import.meta.url), 'utf8'),
    automation = readSource(new URL('../app/components/MessageAutomation.tsx', import.meta.url), 'utf8'),
    report = readSource(new URL('../app/components/ComplianceReportModal.tsx', import.meta.url), 'utf8'),
    modal = readSource(new URL('../app/components/UserModal.tsx', import.meta.url), 'utf8');
  assert.match(directory, /exception=u\.disabled\?undefined:gapExceptionFor\(u,kind,asOf\)/);
  assert.match(automation, /excepted=new Set\(matching\.filter\(user=>!!gapExceptionFor\(user,selectedKind,asOf\)\)\)/);
  assert.match(automation, /const item=gapExceptionFor\(user,selectedKind,asOf\)!;/);
  assert.doesNotMatch(automation, /[^p]exceptionFor\(/);
  assert.match(report, /const exception=gapExceptionFor\(user,artifact,asOf\);/, 'Active Exceptions counts gap rows');
  assert.match(modal, /if\(gapExceptionFor\(draft,requirement\)\)return \[\];/);
  assert.match(modal, /exception=gapExceptionFor\(draft,k\),/);
  assert.match(modal, /recordedException=exceptionFor\(draft,k\),/);
});

test('Revoke stays reachable for an exception on record on a Current item', () => {
  const modal = readSource(new URL('../app/components/UserModal.tsx', import.meta.url), 'utf8');
  assert.match(
    modal,
    /\{!exception&&recordedException&&<small className="exception-note">Exception on record through \{calendarDateLabel\(recordedException\.expiresOn\)\}<\/small>\}/
  );
  assert.match(
    modal,
    /\{recordedException&&!systemArchived&&<button type="button" aria-label=\{`Revoke \$\{k\} Exception`\} disabled=\{saving\} onClick=\{\(\)=>void revokeException\(recordedException\)\}>Revoke Exception<\/button>/
  );
});
