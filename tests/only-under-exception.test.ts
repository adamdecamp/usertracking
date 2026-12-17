import assert from 'node:assert/strict';
import test from 'node:test';
import {readSource} from './support/read-source.ts';
import {
  complianceFilterChoices,
  complianceFilterOnlyUnderException,
  complianceLabels,
  matchesComplianceFilter,
  onlyUnderExceptionText,
  userComplianceDetail,
  userComplianceLabel,
  userIsOnlyUnderException
} from '../app/application/user-compliance.ts';
import {dashboardStats} from '../app/application/dashboard-stats.ts';
import {filteredDirectoryCsvRows} from '../app/csv-utils.ts';
import {userNextSteps} from '../app/application/user-next-steps.ts';
import {summarizeCompliance, type ComplianceReportInput} from '../app/compliance-report.ts';
import {organizationCsvEmail} from '../app/application/organization-share-email.ts';
import {exceptedNotListed, organizationNoticeEmail} from '../app/application/organization-notice.ts';
import type {Artifact, ComplianceException, SystemRecord, UserRecord} from '../app/domain/tracker-models.ts';

// Decision 1(a): an exception never makes a user compliant. A Not Compliant user whose every Missing or Overdue item
// is under an active exception is "only under exception", and every surface says so. Synthetic records only.
const system: SystemRecord = {id: 's1', name: 'Synthetic System', type: 'Test', organization: 'GOV', archived: false};
const asOf = new Date('2026-11-22T18:00:00.000Z');
const file = (last: string, kind: string, token: string, date: string): Artifact => ({
  kind,
  filename: `${last}_Test_(GOV)_${token}_${date}.pdf`
});
const exception = (artifact: string): ComplianceException => ({
  id: `x-${artifact}`,
  artifact,
  reason: 'Synthetic exception',
  approvedBy: 'Synthetic Approver',
  createdAt: '2026-11-01T00:00:00.000Z',
  createdBy: 'Synthetic Operator',
  expiresOn: '2026-12-31'
});
const user = (id: string, last: string, artifacts: Artifact[], extra: Partial<UserRecord> = {}): UserRecord => ({
  id,
  systemId: 's1',
  organization: 'GOV',
  affiliatedOrganizations: [],
  last,
  first: 'Test',
  middle: '',
  email: `${id}@example.test`,
  disabled: false,
  roles: ['General'],
  privilegedUsernames: [],
  privilegedTypes: [],
  artifacts,
  ...extra
});
// SAAR and User Agreement current; DoD Cyber Cert missing.
const partial = (last: string) => [
  file(last, 'SAAR', 'GEN_SAAR', '01OCT2026'),
  file(last, 'User Agreement', 'User_Agreement', '01OCT2026')
];
const compliant = user('a', 'Doe_Jane', [
    ...partial('Doe_Jane'),
    file('Doe_Jane', 'DoD Cyber Cert', 'DoD_Cyber_Cert', '01OCT2026')
  ]),
  excepted = user('b', 'Roe_John', partial('Roe_John'), {exceptions: [exception('DoD Cyber Cert')]}),
  plain = user('c', 'Poe_Ann', partial('Poe_Ann')),
  mixed = user('d', 'Moe_Kim', [file('Moe_Kim', 'SAAR', 'GEN_SAAR', '01OCT2026')], {
    exceptions: [exception('DoD Cyber Cert')]
  }),
  disabled = user('e', 'Loe_Sam', partial('Loe_Sam'), {disabled: true, exceptions: [exception('DoD Cyber Cert')]});

test('only under exception: not compliant, and every Missing or Overdue item has an active exception', () => {
  assert.equal(userIsOnlyUnderException(excepted, asOf), true);
  assert.equal(userComplianceLabel(excepted, asOf), complianceLabels.notCompliant, 'still Not Compliant');
  assert.equal(userIsOnlyUnderException(compliant, asOf), false);
  assert.equal(userIsOnlyUnderException(plain, asOf), false);
  assert.equal(userIsOnlyUnderException(mixed, asOf), false, 'another missing item has no exception');
  assert.equal(userIsOnlyUnderException(disabled, asOf), false);
  assert.ok(complianceFilterChoices.includes(complianceFilterOnlyUnderException));
  const all = [compliant, excepted, plain, mixed, disabled];
  assert.deepEqual(
    all.filter(item => matchesComplianceFilter(item, complianceFilterOnlyUnderException, asOf)).map(item => item.id),
    ['b']
  );
  assert.ok(matchesComplianceFilter(excepted, complianceLabels.notCompliant, asOf), 'Not Compliant still includes it');
  assert.equal(userComplianceDetail(excepted, asOf), 'Not Compliant — only under exception');
  assert.equal(userComplianceDetail(plain, asOf), 'Not Compliant');
  assert.equal(userComplianceDetail(compliant, asOf), 'Compliant');
});

test('the dashboard counts users only under exception without changing the totals', () => {
  const stats = dashboardStats([compliant, excepted, plain], asOf);
  assert.equal(stats.compliantUsers, 1);
  assert.equal(stats.nonCompliantUsers, 2);
  assert.equal(stats.onlyUnderException, 1);
});

test('the filtered CSV adds "Only under exception" as the last column and returns its count', () => {
  const result = filteredDirectoryCsvRows([compliant, excepted, plain, disabled], system, asOf),
    rows = result.csv
      .slice(1)
      .split('\n')
      .map(line => line.slice(1, -1).split('","')),
    [header = [], ...body] = rows,
    column = header.length - 1;
  assert.equal(header[column], 'Only under exception');
  assert.equal(header[0], 'Compliance', 'Compliance stays first');
  assert.deepEqual(
    body.map(row => [row[1], row[0], row[column]]),
    [
      ['Doe_Jane', 'Compliant', 'No'],
      ['Roe_John', 'Not Compliant', 'Yes'],
      ['Poe_Ann', 'Not Compliant', 'No'],
      ['Loe_Sam', 'Disabled', '']
    ]
  );
  assert.equal(result.notCompliant, 2);
  assert.equal(result.onlyUnderException, 1);
});

test('Next Steps does not offer a draft when every open item is excepted, and names the button the record shows', () => {
  const next = userNextSteps(excepted, asOf);
  assert.equal(
    next.summary,
    'Not Compliant — only under exception. Every open item is under an active exception, so no draft is needed.'
  );
  assert.ok(!next.steps.some(step => step.startsWith('Choose Prepare')));
  assert.ok(next.steps.some(step => step.startsWith('DoD Cyber Cert: missing.') && step.includes('An exception is')));
  const notice = userNextSteps(plain, asOf, {organizationNotice: true});
  assert.ok(
    notice.steps.includes(
      'Choose Prepare Organization Notice below to draft a notice to the user’s organization about these items.'
    )
  );
  assert.ok(!notice.steps.some(step => step.includes('Prepare Outlook Draft')));
  const noEmail = userNextSteps({...plain, email: ''}, asOf, {organizationNotice: true});
  assert.ok(
    noEmail.steps.some(step => step.startsWith('Choose Prepare Organization Notice')),
    'an organization notice does not need the user’s email, matching the enabled button'
  );
  assert.ok(
    userNextSteps(plain, asOf).steps.includes('Choose Prepare Outlook Draft below to email the user about these items.')
  );
});

test('the Compliance Snapshot counts Not Compliant users and those only under exception', () => {
  const reportUser = (id: string, isDisabled = false) => ({
      id,
      systemId: 's1',
      systemName: 'Synthetic System',
      organization: 'GOV',
      affiliatedOrganizations: [],
      disabled: isDisabled,
      roles: ['General'],
      privilegedTypes: []
    }),
    row = (userId: string, status: 'Current' | 'Missing' | 'Overdue', exceptionThrough?: string) => ({
      userId,
      systemId: 's1',
      systemName: 'Synthetic System',
      organization: 'GOV',
      affiliatedOrganizations: [],
      roles: ['General'],
      privilegedTypes: [],
      artifact: 'DoD Cyber Cert',
      status,
      daysOverdue: status === 'Overdue' ? 10 : 0,
      exceptionThrough
    }),
    input: ComplianceReportInput = {
      reportId: 'RPT-SYNTHETIC',
      generatedAtUtc: '2026-11-22T18:00:00.000Z',
      operator: 'Synthetic Operator',
      applicationVersion: '1.0.0',
      ruleSetVersion: 'test',
      reportingDate: '2026-11-22',
      recordStatus: 'Active',
      selectedSystems: ['Synthetic System'],
      selectedOrganizations: ['GOV'],
      users: [reportUser('a'), reportUser('b'), reportUser('c'), reportUser('d', true)],
      requirements: [
        row('a', 'Current'),
        row('b', 'Overdue', '2026-12-31'),
        row('b', 'Current'),
        row('c', 'Missing'),
        row('c', 'Overdue', '2026-12-31'),
        row('d', 'Missing', '2026-12-31')
      ]
    },
    summary = summarizeCompliance(input);
  assert.equal(summary.notCompliantUsers, 2);
  assert.equal(summary.usersOnlyUnderException, 1);
  const report = readSource(new URL('../app/compliance-report.ts', import.meta.url), 'utf8');
  assert.match(report, /\{label:'Not Compliant Users',value:String\(summary\.notCompliantUsers\),color:red\}/);
  assert.match(
    report,
    /\{label:'Not Compliant Only Under Exception',value:String\(summary\.usersOnlyUnderException\),color:amber\}/
  );
  assert.match(
    report,
    /A user whose only Missing or Overdue items are under an active exception is still counted as not compliant\./
  );
});

test('the organization emails break out users only under exception and say excepted items are not listed', () => {
  const withExcepted = organizationCsvEmail(system, 'GOV', asOf, 3, 2, 1).body,
    without = organizationCsvEmail(system, 'GOV', asOf, 3, 2, 0).body;
  assert.match(withExcepted, /2 are not compliant \(1 of them only under exception: every missing or overdue item/);
  assert.equal(without, organizationCsvEmail(system, 'GOV', asOf, 3, 2).body);
  assert.doesNotMatch(without, /only under exception/);
  const email = organizationNoticeEmail(
    {
      system,
      organization: 'GOV',
      groupEmails: ['group@example.test'],
      entries: [{user: plain, issues: [{state: 'Missing', requirement: 'DoD Cyber Cert'}]}],
      operator: 'Synthetic Operator',
      generatedAt: asOf,
      noticeId: 'A1B2C3D4'
    },
    []
  );
  assert.equal(
    exceptedNotListed,
    'Missing or overdue requirements under an active compliance exception are not listed.',
    'due-soon items with an exception on record are still listed'
  );
  assert.ok(email.body.includes(`\n\n${exceptedNotListed}\n\n`));
  const notice = readSource(new URL('../app/application/organization-notice.ts', import.meta.url), 'utf8');
  assert.match(notice, /or overdue\. \$\{exceptedNotListed\} Please have them provide/, 'the PDF says so too');
});

test('the dashboard, directory and User Record show the only-under-exception wording', () => {
  const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8'),
    header = readSource(new URL('../app/components/DirectoryHeader.tsx', import.meta.url), 'utf8'),
    badge = readSource(new URL('../app/components/ComplianceBadge.tsx', import.meta.url), 'utf8'),
    modal = readSource(new URL('../app/components/UserModal.tsx', import.meta.url), 'utf8');
  assert.equal(onlyUnderExceptionText, 'Only under exception');
  assert.match(
    page,
    /\{stats\.onlyUnderException>0&&<button className="link-button stat-sub" onClick=\{\(\)=>showCompliance\(complianceFilterOnlyUnderException\)\}>\{stats\.onlyUnderException\} only under exception/
  );
  assert.match(page, /user status \$\{accountFilter\}; compliance \$\{complianceFilter\};/);
  assert.match(
    page,
    /\$\{result\.notCompliant\} not compliant; \$\{result\.onlyUnderException\} only under exception`/
  );
  assert.match(
    header,
    /label:'Only Under Exception',matches:props=>props\.complianceFilter===complianceFilterOnlyUnderException/
  );
  assert.match(
    badge,
    /\{userIsOnlyUnderException\(user,asOf\)&&<small className="exception-note">\{onlyUnderExceptionText\}<\/small>\}/
  );
  assert.match(modal, /<span className="record-progress">\{userComplianceDetail\(draft\)\} · \{requirementProgress\(/);
  assert.match(
    modal,
    /'No follow-up draft is needed: every missing or overdue item is under an active exception\. This user is still Not Compliant\.'/
  );
  assert.match(
    modal,
    /<UserNextStepsPanel user=\{draft\} organizationNotice=\{!!noticePolicy\} saarWaitingOn=\{inProgress\?inProgressSaarWaitingOn\(system\.saarRequests\?\?\[\]\)\.get\(draft\.id\):undefined\}\/>/
  );
});
