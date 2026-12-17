import assert from 'node:assert/strict';
import test from 'node:test';
import {readSource} from './support/read-source.ts';
import {readPageSource} from './page-source.ts';
import type {Artifact, SystemRecord, UserRecord} from '../app/domain/tracker-models.ts';
import {hasActiveAccount, inProgressAccountStatus} from '../app/domain/user-account-status.ts';
import {
  directOverdueOrMissing,
  individualOutstandingDrafts,
  outstandingIssues,
  overdueOrMissingNotices
} from '../app/application/outstanding-requirements.ts';
import {
  activeUserEmails,
  activeUsersWithoutEmail,
  allUsersEmailBatchesByOrganization,
  groupEmailedOrganizations
} from '../app/application/all-users-email.ts';
import {organizationNoticeEntries} from '../app/application/organization-notice.ts';
import {
  organizationCsv,
  organizationCsvEmail,
  organizationStatusPayload,
  organizationStatusUsers
} from '../app/application/organization-share-email.ts';
import {summarizeCompliance, type ComplianceReportInput} from '../app/compliance-report.ts';
import {userNextSteps} from '../app/application/user-next-steps.ts';

// Synthetic records only; no operational data.
const system: SystemRecord = {id: 's1', name: 'Synthetic System', type: 'Test', organization: 'ABC', archived: false};
const user = (id: string, last: string, artifacts: Artifact[], extra: Partial<UserRecord> = {}): UserRecord => ({
  id,
  systemId: 's1',
  organization: 'ABC',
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
const file = (last: string, kind: string, token: string, date: string): Artifact => ({
  kind,
  filename: `${last}_Test_(ABC)_${token}_${date}.pdf`
});
const asOf = new Date('2026-11-22T18:00:00.000Z');
const inProgress = (id: string, last: string, artifacts: Artifact[] = [], extra: Partial<UserRecord> = {}) =>
  user(id, last, artifacts, {accountStatus: inProgressAccountStatus, ...extra});

// One Active user missing everything, one disabled user and one In Progress user missing everything (SAAR included).
const active = user('a', 'Active', []),
  gone = user('d', 'Gone', [], {disabled: true}),
  pending = inProgress('p', 'Pending'),
  users = [active, gone, pending];

test('only an enabled record that is not In Progress has an active account', () => {
  assert.equal(hasActiveAccount(active), true);
  assert.equal(hasActiveAccount(gone), false);
  assert.equal(hasActiveAccount(pending), false);
  // A disabled record never counts as In Progress, so it is simply disabled.
  assert.equal(hasActiveAccount({disabled: true, accountStatus: inProgressAccountStatus}), false);
});

test('Email Each User includes an In Progress user without the SAAR item', () => {
  const issues = outstandingIssues(pending, asOf).map(issue => issue.requirement);
  assert.deepEqual(issues, ['DoD Cyber Cert', 'User Agreement']);
  // An Active user still gets the SAAR item.
  assert.ok(outstandingIssues(active, asOf).some(issue => issue.requirement === 'SAAR'));
  const {ready} = individualOutstandingDrafts(system, users, 'all', asOf);
  assert.deepEqual(
    ready.map(entry => entry.user.id),
    ['a', 'p']
  );
  const pendingEntry = ready.find(entry => entry.user.id === 'p');
  assert.ok(pendingEntry);
  assert.ok(pendingEntry.issues.every(issue => issue.requirement !== 'SAAR'));
});

test('an In Progress user with only the SAAR outstanding gets no Email Each User draft', () => {
  const onlySaar = inProgress('q', 'OnlySaar', [
    file('OnlySaar', 'DoD Cyber Cert', 'DoD_Cyber_Cert', '01OCT2026'),
    file('OnlySaar', 'User Agreement', 'User_Agreement', '01OCT2026')
  ]);
  assert.deepEqual(outstandingIssues(onlySaar, asOf), []);
  const {ready, withoutEmail} = individualOutstandingDrafts(system, [onlySaar], 'all', asOf);
  assert.equal(ready.length + withoutEmail.length, 0);
});

test('Email Each User honours organization notice policies for In Progress users, and notices leave them out', () => {
  const grouped: SystemRecord = {
    ...system,
    organizationNoticePolicies: [{organization: 'ABC', groupEmails: ['group@example.test']}]
  };
  // The organization asked not to email its users directly, so nobody in it is on the Email Each User list.
  assert.equal(individualOutstandingDrafts(grouped, users, 'all', asOf).ready.length, 0);
  // Its notice lists the Active user only.
  const notices = overdueOrMissingNotices(grouped, users, 'all', asOf);
  assert.equal(notices.length, 1);
  assert.deepEqual(
    notices[0]?.entries.map(entry => entry.user.id),
    ['a']
  );
  // A notice built from any list (MessageAutomation, a single User Record) never includes an In Progress user.
  assert.deepEqual(
    organizationNoticeEntries([
      {user: pending, issues: [{state: 'Missing', requirement: 'DoD Cyber Cert'}]},
      {user: active, issues: [{state: 'Missing', requirement: 'SAAR'}]}
    ]).map(entry => entry.user.id),
    ['a']
  );
});

test('BCC batches for all overdue and missing documents leave In Progress users out', () => {
  assert.deepEqual(
    directOverdueOrMissing(system, users, 'all', asOf).map(entry => entry.user.id),
    ['a']
  );
  assert.deepEqual(
    directOverdueOrMissing(system, users, 'ABC', asOf).map(entry => entry.user.id),
    ['a']
  );
});

test('all-users email leaves In Progress users out, including group-emailed organizations and the unreachable count', () => {
  assert.deepEqual(activeUserEmails(users, 's1'), ['a@example.test']);
  const blank = inProgress('b', 'Blank', [], {email: ''});
  assert.equal(activeUsersWithoutEmail([...users, blank], 's1'), 0);
  // An organization whose only enabled user is In Progress has no group email in the list.
  const policies = [{organization: 'XYZ', groupEmails: ['xyz@example.test']}],
    xyzPending = inProgress('x', 'Xyz', [], {organization: 'XYZ'});
  assert.deepEqual(groupEmailedOrganizations([...users, xyzPending], 's1', policies), []);
  assert.deepEqual(activeUserEmails([...users, xyzPending], 's1', policies), ['a@example.test']);
  assert.deepEqual(
    allUsersEmailBatchesByOrganization([...users, xyzPending], 's1', policies).flatMap(batch => batch.emails),
    ['a@example.test']
  );
});

test('the organization CSV and its email leave In Progress users out', () => {
  const csv = organizationCsv(system, users, ['ABC'], asOf);
  assert.equal(csv.rowCount, 1);
  assert.doesNotMatch(csv.csv, /Pending/);
  assert.doesNotMatch(csv.csv, /In Progress/);
  const email = organizationCsvEmail(system, 'ABC', asOf, csv.rowCount, csv.notCompliant);
  assert.match(email.body, /Disabled users, accounts still being created, and other organizations are not included\./);
});

test('the Organization Status File holds active and disabled users, never an In Progress user', () => {
  assert.deepEqual(
    organizationStatusUsers(users, 'ABC').map(item => item.id),
    ['a', 'd']
  );
  const payload = organizationStatusPayload(system, users, 'ABC', asOf);
  assert.deepEqual(
    payload.users.map(item => item.id),
    ['a', 'd']
  );
  assert.ok(payload.users.every(item => item.accountStatus === undefined));
  // An organization whose only record is In Progress has nothing to share.
  assert.throws(
    () => organizationStatusPayload(system, [inProgress('x', 'Xyz', [], {organization: 'XYZ'})], 'XYZ', asOf),
    /Select an organization that has User Directory records\./
  );
});

test('the Compliance Snapshot carries In Progress users as one count, outside every figure', () => {
  const input: ComplianceReportInput = {
    reportId: 'RPT-1',
    generatedAtUtc: asOf.toISOString(),
    operator: 'operator',
    applicationVersion: '0.0.0',
    ruleSetVersion: 'test',
    reportingDate: '2026-11-22',
    recordStatus: 'Active',
    selectedSystems: ['Synthetic System'],
    selectedOrganizations: ['ABC'],
    users: [
      {
        id: 'a',
        systemId: 's1',
        systemName: 'Synthetic System',
        organization: 'ABC',
        affiliatedOrganizations: [],
        disabled: false,
        roles: ['General'],
        privilegedTypes: []
      }
    ],
    requirements: [
      {
        userId: 'a',
        systemId: 's1',
        systemName: 'Synthetic System',
        organization: 'ABC',
        affiliatedOrganizations: [],
        roles: ['General'],
        privilegedTypes: [],
        artifact: 'SAAR',
        status: 'Missing',
        daysOverdue: 0
      }
    ],
    inProgressUsers: 2
  };
  const summary = summarizeCompliance(input);
  assert.equal(summary.users, 1);
  assert.equal(summary.notCompliantUsers, 1);
  assert.equal(summary.missing, 1);
  assert.equal(summary.inProgressUsers, 2);
  // An older caller without the field reads as none.
  const older: ComplianceReportInput = {...input};
  delete older.inProgressUsers;
  assert.equal(summarizeCompliance(older).inProgressUsers, 0);
  const report = readSource(new URL('../app/compliance-report.ts', import.meta.url), 'utf8');
  assert.match(report, /In Progress \(account pending\): \$\{summary\.inProgressUsers\}/);
  const modal = readSource(new URL('../app/components/ComplianceReportModal.tsx', import.meta.url), 'utf8');
  assert.match(modal, /usersInScope=users\.filter\(user=>hasActiveAccount\(user\)/);
  assert.match(modal, /inProgressUsers:inProgressInScope\.filter/);
});

test('UserModal next steps: the SAAR is the open request, the other documents are collected meanwhile', () => {
  const next = userNextSteps(pending, asOf, {saarWaitingOn: 'waiting on Supervisor / Sponsor'});
  assert.equal(next.summary, 'Account In Progress. 2 other items need attention.');
  assert.equal(
    next.steps[0],
    'SAAR: In Progress – waiting on Supervisor / Sponsor. Follow the request in SAAR Requests and collect the other documents meanwhile.'
  );
  assert.ok(next.steps.every(step => !step.startsWith('SAAR: missing')));
  assert.ok(next.steps.includes('Choose Prepare Outlook Draft below to email the user about these items.'));
  // Organization notices leave In Progress users out, so no draft is offered for a group-emailed organization.
  const grouped = userNextSteps(pending, asOf, {organizationNotice: true});
  assert.ok(grouped.steps.every(step => !step.includes('Prepare Organization Notice')));
  assert.ok(grouped.steps.some(step => step.includes('organization notices leave out In Progress users')));
  // Once a Current SAAR is filed it is awaiting Close Out.
  const filed = inProgress('f', 'Filed', [
    file('Filed', 'SAAR', 'GEN_SAAR', '01OCT2026'),
    file('Filed', 'DoD Cyber Cert', 'DoD_Cyber_Cert', '01OCT2026'),
    file('Filed', 'User Agreement', 'User_Agreement', '01OCT2026')
  ]);
  const ready = userNextSteps(filed, asOf);
  assert.equal(ready.summary, 'Account In Progress. Every other required item is current.');
  assert.equal(ready.steps[0], 'SAAR: Present (awaiting Close Out). Close Out the request in SAAR Requests.');
  // An Active user's next steps are unchanged.
  assert.equal(userNextSteps(active, asOf).summary, '3 items need attention.');
});

test('UserModal: In Progress pill, no SAAR draft, and Open SAAR Requests in place of Disable User', () => {
  const modal = readSource(new URL('../app/components/UserModal.tsx', import.meta.url), 'utf8');
  assert.match(modal, /\{accountStateLabel\(draft\)\}/);
  assert.match(modal, /inProgress\?'in-progress':'current'/);
  assert.match(modal, /if\(inProgress&&requirement==='SAAR'\)return \[\];/);
  assert.match(modal, /draftWithheld=inProgress&&!!noticePolicy/);
  assert.match(
    modal,
    /!systemArchived&&!draft\.disabled&&!draftWithheld&&<button type="button" className="prepare-draft"/
  );
  assert.match(
    modal,
    /isInProgressUser\(user\)\?\(onOpenSaarRequests&&<button type="button" onClick=\{\(\)=>void leaveWindow\(onOpenSaarRequests,'Discard and Open',!!saar\|\|Object\.keys\(uploads\)\.length>0\|\|modify\|\|statusChange\|\|deleteRequested\)\}>Open SAAR Requests<\/button>\)/
  );
  // Swapping to SAAR Requests asks first, like ×, when entries or choices are unsaved.
  const accessible = readSource(new URL('../app/components/AccessibleModal.tsx', import.meta.url), 'utf8');
  assert.match(
    accessible,
    /if\(pending\|\|changed\.current\.size>0\)\{asking\.current=true;const discard=await requestConfirmation\(\{title:unsavedChangesTitle,summary:unsavedChangesSummary,confirmLabel,cancelLabel:'Keep Editing'\}\);asking\.current=false;if\(!discard\)return\}changed\.current\.clear\(\);leave\(\)/
  );
  assert.match(
    accessible,
    /<LeaveWindowContext\.Provider value=\{leaveWindow\}>\{children\}<\/LeaveWindowContext\.Provider>/
  );
  assert.match(modal, /so Disable User is\s+not offered and Delete User is not available\./);
  const page = readPageSource();
  assert.match(
    page,
    /onOpenSaarRequests=\{system\?\.id===activeUser\.systemId\?\(\)=>setModal\('saar-requests'\):undefined\}/
  );
});

test('group, automated and share windows count and list only active accounts', () => {
  const automation = readSource(new URL('../app/components/MessageAutomation.tsx', import.meta.url), 'utf8');
  assert.match(automation, /const matching=users\.filter\(u=>hasActiveAccount\(u\)&&/);
  // The organization picker still lists an organization whose only enabled users are In Progress (Email Each User).
  assert.match(
    automation,
    /organizations=Array\.from\(new Set\(users[^;]*?\.filter\(u=>!u\.disabled&&!systemsById\.get\(u\.systemId\)\?\.archived/
  );
  const share = readSource(new URL('../app/components/ShareWithOrganizationsModal.tsx', import.meta.url), 'utf8');
  assert.match(share, /const active=users\.filter\(hasActiveAccount\)/);
  assert.match(share, /inProgress=users\.filter\(isInProgressUser\)\.length/);
  assert.match(
    share,
    /The Compliance Snapshot shows the In Progress users of the organizations it covers as one count\./
  );
  const status = readSource(new URL('../app/components/OrganizationStatusModal.tsx', import.meta.url), 'utf8');
  assert.match(status, /organizationUsers=organizationStatusUsers\(users,organization\)/);
  assert.match(status, /const shared=users\.filter\(user=>!isInProgressUser\(user\)\)/);
  const individual = readSource(new URL('../app/components/IndividualOutstandingEmails.tsx', import.meta.url), 'utf8');
  assert.match(individual, /are included without the SAAR/);
});
