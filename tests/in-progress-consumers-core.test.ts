import assert from 'node:assert/strict';
import test from 'node:test';
import {readSource} from './support/read-source.ts';
import {readPageSource} from './page-source.ts';
import type {Artifact, SystemRecord, UserRecord} from '../app/domain/tracker-models.ts';
import type {SaarRequest} from '../app/domain/saar-requests.ts';
import {
  accountStateLabel,
  accountStatesText,
  accountStatesWithArticles,
  inProgressAccountStatus,
  mixesEnabledAndDisabled
} from '../app/domain/user-account-status.ts';
import {
  complianceFilterChoices,
  complianceLabels,
  matchesComplianceFilter,
  userComplianceDetail,
  userComplianceLabel,
  userIsOnlyUnderException
} from '../app/application/user-compliance.ts';
import {dashboardStats} from '../app/application/dashboard-stats.ts';
import {
  accountFilters,
  activeOnlyAccountFilter,
  defaultAccountFilter,
  defaultFixedDirectoryFilters,
  matchesAccountFilter,
  matchesDocumentStatusFilter,
  matchesSaarFilter,
  restoredFixedDirectoryFilters
} from '../app/application/directory-filters.ts';
import {documentSortRank, sortDirectoryUsers} from '../app/application/directory-sort.ts';
import {inProgressSaarText, inProgressSaarWaitingOn, saarInProgressFor} from '../app/application/in-progress-users.ts';
import {complianceTrend, recordComplianceHistory} from '../app/application/compliance-trend.ts';
import {csvRows, filteredDirectoryCsvRows} from '../app/csv-utils.ts';
import {possibleDuplicateUserIssues} from '../app/application/user-match-service.ts';
import {reconcileEvidence} from '../app/workflow-utils.ts';
import {
  addUserDuplicateEmailMessage,
  addUserDuplicatePersonMessage
} from '../app/application/user-identity-duplicate.ts';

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
const complete = (last: string, date: string) => [
  file(last, 'SAAR', 'GEN_SAAR', date),
  file(last, 'DoD Cyber Cert', 'DoD_Cyber_Cert', date),
  file(last, 'User Agreement', 'User_Agreement', date)
];
const asOf = new Date('2026-11-22T18:00:00.000Z');
const inProgress = (id: string, last: string, artifacts: Artifact[] = []) =>
  user(id, last, artifacts, {accountStatus: inProgressAccountStatus});

// A system with one compliant, one not compliant (missing everything) and one disabled user.
const baseline = [
  user('a', 'Current', complete('Current', '01OCT2026')),
  user('b', 'Nothing', []),
  user('c', 'Gone', [], {disabled: true})
];
// The In Progress fixture: no documents yet, so a plain active user would be Not Compliant and Missing a SAAR.
const newPerson = inProgress('p', 'Doe');
const enabled = (users: readonly UserRecord[]) => users.filter(item => !item.disabled);

test('the compliance label is In Progress: neither Compliant nor Not Compliant, and never only under exception', () => {
  assert.equal(userComplianceLabel(newPerson, asOf), complianceLabels.inProgress);
  assert.equal(userComplianceLabel(newPerson, asOf), 'In Progress');
  assert.equal(userComplianceDetail(newPerson, asOf), 'In Progress');
  assert.equal(userIsOnlyUnderException(newPerson, asOf), false);
  assert.equal(matchesComplianceFilter(newPerson, complianceLabels.notCompliant, asOf), false);
  assert.equal(matchesComplianceFilter(newPerson, complianceLabels.compliant, asOf), false);
  assert.equal(matchesComplianceFilter(newPerson, complianceLabels.inProgress, asOf), true);
  assert.ok(complianceFilterChoices.includes(complianceLabels.inProgress));
  // A disabled record never keeps the status, so it reads Disabled.
  assert.equal(
    userComplianceLabel({...newPerson, disabled: true}, asOf),
    complianceLabels.disabled,
    'disabled wins over In Progress'
  );
});

test('an In Progress user adds 0 to Active, Compliant, Not Compliant and Missing on the dashboard', () => {
  const before = dashboardStats(enabled(baseline), asOf),
    after = dashboardStats(enabled([...baseline, newPerson]), asOf);
  assert.equal(after.activeUsers, before.activeUsers, '+0 Active');
  assert.equal(after.compliantUsers, before.compliantUsers, '+0 Compliant');
  assert.equal(after.nonCompliantUsers, before.nonCompliantUsers, '+0 Not Compliant');
  assert.deepEqual(after.missing, before.missing, '+0 Missing users and items');
  assert.deepEqual(after.overdue, before.overdue);
  assert.deepEqual(after.due, before.due);
  assert.equal(after.onlyUnderException, before.onlyUnderException);
  assert.equal(before.inProgressUsers, 0);
  assert.equal(after.inProgressUsers, 1, 'counted on its own figure');
  // A disabled record passed in by mistake is counted nowhere.
  assert.equal(dashboardStats([...baseline, newPerson], asOf).inProgressUsers, 1);
  assert.equal(dashboardStats([...baseline, newPerson], asOf).activeUsers, before.activeUsers);
});

test('the User Status filter: the default lists Active and In Progress users, and In Progress users has its own choice', () => {
  assert.equal(defaultAccountFilter, 'Active and In Progress');
  assert.deepEqual(
    [...accountFilters],
    ['Active and In Progress', 'Active users only', 'In Progress users', 'Disabled users', 'All users']
  );
  assert.equal(defaultFixedDirectoryFilters.accountFilter, defaultAccountFilter);
  const [active, , disabled] = baseline;
  assert.ok(active && disabled);
  assert.equal(matchesAccountFilter(newPerson, defaultAccountFilter), true);
  assert.equal(matchesAccountFilter(active, defaultAccountFilter), true);
  assert.equal(matchesAccountFilter(disabled, defaultAccountFilter), false);
  assert.equal(matchesAccountFilter(newPerson, 'In Progress users'), true);
  assert.equal(matchesAccountFilter(active, 'In Progress users'), false);
  assert.equal(matchesAccountFilter(newPerson, 'Disabled users'), false);
  assert.equal(matchesAccountFilter(newPerson, 'All users'), true);
  assert.equal(matchesAccountFilter(newPerson, activeOnlyAccountFilter), false);
  assert.equal(matchesAccountFilter(active, activeOnlyAccountFilter), true);
  assert.equal(matchesAccountFilter(disabled, activeOnlyAccountFilter), false);
  // A preference saved under the old name restores to the renamed default, which lists the same people and more.
  assert.equal(restoredFixedDirectoryFilters({accountFilter: 'Active users'}).accountFilter, defaultAccountFilter);
});

test('a Due, Overdue or Missing tile click lists exactly the users the tile counts, In Progress users included in the data', () => {
  // In Progress users with a missing, an overdue and a due-soon document: none is counted, so none may be listed.
  const users = [
    ...baseline,
    user('d', 'Late', complete('Late', '01NOV2025')),
    user('e', 'Soon', complete('Soon', '10DEC2025')),
    newPerson,
    inProgress('q', 'Roe', complete('Roe', '01NOV2025')),
    inProgress('r', 'Poe', complete('Poe', '10DEC2025'))
  ];
  const stats = dashboardStats(enabled(users), asOf);
  const listed = (state: 'Missing' | 'Overdue' | 'Due Within 30 Days') =>
    users.filter(
      item =>
        matchesAccountFilter(item, activeOnlyAccountFilter) &&
        matchesDocumentStatusFilter(item, state, 'All artifacts', asOf)
    ).length;
  assert.equal(listed('Missing'), stats.missing.users);
  assert.equal(listed('Overdue'), stats.overdue.users);
  assert.equal(listed('Due Within 30 Days'), stats.due.users);
  assert.deepEqual([stats.missing.users, stats.overdue.users, stats.due.users], [1, 1, 1]);
  // Under the default filter the In Progress users would be listed too, which is why the tile sets Active users only.
  assert.ok(
    users.filter(item => matchesDocumentStatusFilter(item, 'Overdue', 'All artifacts', asOf) && !item.disabled).length >
      stats.overdue.users
  );
  // The tiles and the Overdue, Due Within 30 Days and Missing Items quick views set that filter.
  const page = readPageSource(),
    header = readSource(new URL('../app/components/DirectoryHeader.tsx', import.meta.url), 'utf8');
  assert.match(
    page,
    /function showStatus\(state:NotificationState\)\{resetFilters\(\);setAccountFilter\(activeOnlyAccountFilter\);setStatusFilter\(state\);/
  );
  for (const state of ['Overdue', 'Due Within 30 Days', 'Missing'])
    assert.ok(
      header.includes(`props.setAccountFilter(activeOnlyAccountFilter);props.setStatusFilter('${state}')}`),
      state
    );
  assert.match(header, /<option value="Active users only">Active Users Only<\/option>/);
});

test('an In Progress user adds 0 to SAAR missing and lists under SAAR in progress until a Current SAAR is filed', () => {
  const missingBefore = baseline.filter(item => matchesSaarFilter(item, 'SAAR missing', asOf)).length,
    missingAfter = [...baseline, newPerson].filter(item => matchesSaarFilter(item, 'SAAR missing', asOf)).length;
  assert.equal(missingAfter, missingBefore, '+0 Missing SAAR');
  assert.equal(matchesSaarFilter(newPerson, 'SAAR in progress', asOf), true);
  assert.equal(matchesSaarFilter(newPerson, 'SAAR present', asOf), false);
  assert.equal(saarInProgressFor(newPerson, asOf), true);
  // The Status filter never lists the In Progress SAAR as Missing; another missing document still counts.
  assert.equal(matchesDocumentStatusFilter(newPerson, 'Missing', 'SAAR', asOf), false);
  assert.equal(matchesDocumentStatusFilter(newPerson, 'Missing', 'DoD Cyber Cert', asOf), true);
  assert.equal(matchesDocumentStatusFilter(newPerson, 'All statuses', 'SAAR', asOf), true);
  // With a Current SAAR filed before Close Out the SAAR is present (awaiting Close Out), not in progress.
  const filed = inProgress('q', 'Roe', [file('Roe', 'SAAR', 'GEN_SAAR', '01OCT2026')]);
  assert.equal(saarInProgressFor(filed, asOf), false);
  assert.equal(matchesSaarFilter(filed, 'SAAR present', asOf), true);
  assert.equal(matchesSaarFilter(filed, 'SAAR in progress', asOf), false);
  assert.equal(matchesDocumentStatusFilter(filed, 'Current', 'SAAR', asOf), true);
  // An ordinary user without a SAAR is unchanged.
  const nothing = baseline[1];
  assert.ok(nothing);
  assert.equal(matchesSaarFilter(nothing, 'SAAR missing', asOf), true);
  assert.equal(matchesSaarFilter(nothing, 'SAAR in progress', asOf), false);
});

test('sorting by Compliance puts In Progress after Not Compliant and before Compliant; the SAAR column after Missing', () => {
  const [active, nothing, disabled] = baseline;
  assert.ok(active && nothing && disabled);
  const sorted = sortDirectoryUsers(
    [active, disabled, newPerson, nothing],
    {column: 'compliance', direction: 'ascending'},
    asOf
  );
  assert.deepEqual(
    sorted.map(item => item.id),
    ['b', 'p', 'a', 'c']
  );
  assert.deepEqual(documentSortRank(nothing, 'SAAR', asOf), [1, 0]);
  assert.deepEqual(documentSortRank(newPerson, 'SAAR', asOf), [1, 1]);
  assert.deepEqual(documentSortRank(newPerson, 'DoD Cyber Cert', asOf), [1, 0]);
});

const request = (overrides: Partial<SaarRequest>): SaarRequest => ({
  id: 'r1',
  created: '2026-11-20T12:00:00.000Z',
  createdBy: 'operator',
  userId: 'p',
  person: {last: 'Doe', first: 'Test', middle: '', organization: 'ABC', email: 'p@example.test', designation: 'CIV'},
  accountType: 'General',
  privilegedTypes: [],
  justification: 'Synthetic',
  stage: 'supervisor',
  stageSince: '2026-11-20T12:00:00.000Z',
  copies: [],
  drafts: [],
  status: 'open',
  ...overrides
});

test('the SAAR cell names who the open request waits on', () => {
  // A request with no linked user record (an older new-person request) is not listed.
  const unlinked = request({id: 'r3'});
  delete unlinked.userId;
  const waiting = inProgressSaarWaitingOn([
    request({}),
    request({id: 'r2', userId: 'x', status: 'closed'}),
    unlinked,
    request({id: 'r4', userId: 'y', stage: 'complete'}),
    request({
      id: 'r5',
      userId: 'z',
      stage: 'accountCreated',
      delegatedTo: {organization: 'DEF', email: 'd@example.test'}
    })
  ]);
  assert.equal(inProgressSaarText(waiting.get('p')), 'In Progress – waiting on Supervisor / Sponsor');
  assert.equal(waiting.has('x'), false, 'a closed request is not listed');
  assert.equal(waiting.size, 3, 'a request with no user is not listed');
  assert.equal(inProgressSaarText(waiting.get('y')), 'In Progress – ready to close out');
  assert.equal(inProgressSaarText(waiting.get('z')), 'In Progress – waiting on DEF to return the completed SAAR');
  assert.equal(inProgressSaarText(undefined), 'In Progress');
});

test('the directory row gets the waiting text as a string prop, so the row memo still compares by value', () => {
  const row = readSource(new URL('../app/components/DirectoryRow.tsx', import.meta.url), 'utf8'),
    page = readPageSource();
  assert.match(row, /saarWaitingOn\?:string\|undefined;/);
  assert.match(row, /\{inProgressSaarText\(saarWaitingOn\)\}/);
  assert.match(
    row,
    /<span className="status in-progress account-in-progress" title=\{inProgressAccountTitle\}>In Progress<\/span>/
  );
  assert.match(page, /saarWaitingOn=\{saarWaitingOnByUser\.get\(u\.id\)\}/);
  assert.match(
    page,
    /const saarWaitingOnByUser=useMemo\(\(\)=>inProgressSaarWaitingOn\(system\?\.saarRequests\?\?\[\]\),\[system\]\);/
  );
  // The dashboard In Progress figure and the Active tile wording.
  assert.ok(
    page.includes(
      '<button className="stat-card in-progress-card" onClick={showInProgressUsers}><span>In Progress Users</span><strong>{stats.inProgressUsers}</strong>'
    ),
    'the dashboard has an In Progress Users tile, shown even at zero so the figures do not move'
  );
  assert.ok(!page.includes('In Progress: {stats.inProgressUsers}'), 'the old link under Active Users is gone');
  assert.match(page, /'Excludes Disabled and In Progress Users'/);
  assert.match(page, /setAccountFilter\('In Progress users'\);/);
  // The trend follows the directory but never counts In Progress users.
  assert.match(page, /visible\.filter\(u=>!u\.disabled&&!isInProgressUser\(u\)\)/);
});

test('compliance history and the trend skip In Progress users', () => {
  const users = [...baseline, newPerson],
    next = recordComplianceHistory(users, new Set(['s1']), asOf),
    recorded = next.find(item => item.id === 'p');
  assert.equal(recorded, newPerson, 'the In Progress record is left alone');
  assert.equal(recorded?.complianceLog, undefined);
  const withPerson = complianceTrend(enabled(users), 3, asOf).points.at(-1),
    without = complianceTrend(enabled(baseline), 3, asOf).points.at(-1);
  assert.equal(withPerson?.known, without?.known, '+0 users in the trend');
  assert.equal(withPerson?.compliant, without?.compliant);
});

test('CSV exports say In Progress for the user status, SAAR and compliance', () => {
  const systemCsv = csvRows([newPerson], [system]);
  const saarRow = systemCsv.split('\n').find(line => line.includes('"SAAR"'));
  assert.ok(saarRow);
  assert.match(saarRow, /"Active","In Progress","General"/);
  assert.match(saarRow, /"SAAR","In Progress",/);
  const filedRow = csvRows([inProgress('q', 'Roe', [file('Roe', 'SAAR', 'GEN_SAAR', '01OCT2026')])], [system])
    .split('\n')
    .find(line => line.includes('"SAAR"'));
  assert.match(filedRow ?? '', /"SAAR","Present \(awaiting Close Out\)",/);
  const directory = filteredDirectoryCsvRows([...baseline, newPerson], system, asOf),
    lines = directory.csv.split('\n'),
    personLine = lines.find(line => line.includes('"Doe"'));
  assert.ok(personLine);
  assert.match(personLine, /^"In Progress","Doe",/);
  assert.match(personLine, /"Synthetic System","In Progress","General"/);
  assert.match(personLine, /SAAR: In Progress/);
  assert.match(personLine, /,""$/, 'Only under exception is blank');
  // Once a Current SAAR is filed the export reads as the row does, and the SAAR is no longer an action needed.
  const filedLine = filteredDirectoryCsvRows(
    [inProgress('q', 'Roe', [file('Roe', 'SAAR', 'GEN_SAAR', '01OCT2026')])],
    system,
    asOf
  ).csv.split('\n')[1];
  assert.match(filedLine ?? '', /"Present \(awaiting Close Out\)"/);
  assert.doesNotMatch(filedLine ?? '', /SAAR: /);
  assert.equal(
    directory.notCompliant,
    filteredDirectoryCsvRows(baseline, system, asOf).notCompliant,
    '+0 Not Compliant'
  );
});

test('Sync and Reconciliation labels print In Progress', () => {
  assert.equal(accountStateLabel(newPerson), 'In Progress');
  assert.equal(accountStateLabel({disabled: true, accountStatus: inProgressAccountStatus}), 'Disabled');
  assert.equal(accountStateLabel({disabled: false}), 'Active');
  const twin = user('t', 'Doe', [], {email: 'p@example.test'});
  const issues = possibleDuplicateUserIssues([newPerson, twin]);
  const email = issues.find(issue => issue.category === 'Duplicate Email');
  assert.match(email?.detail ?? '', /Doe, Test · ABC · In Progress \| Doe, Test · ABC · Active/);
  const page = readPageSource();
  // Sync's identity, email and SAAR conflict lines all print the account state through the one helper.
  assert.equal(page.match(/ · \$\{accountStateLabel\(user\)\}`/g)?.length, 4);
  // The same Official Email on enabled and Disabled records names the states actually present.
  const gone = user('g', 'Doe', [], {email: 'p@example.test', disabled: true});
  assert.equal(mixesEnabledAndDisabled([newPerson, twin]), false);
  assert.equal(mixesEnabledAndDisabled([newPerson, gone]), true);
  assert.equal(accountStatesWithArticles([twin, gone]), 'both an Active and a Disabled');
  assert.equal(accountStatesWithArticles([newPerson, gone]), 'both an In Progress and a Disabled');
  assert.equal(accountStatesWithArticles([gone, newPerson, twin]), 'an Active, an In Progress and a Disabled');
  assert.match(
    page,
    /mixesEnabledAndDisabled\(group\)\?`The same Official Email is on \$\{accountStatesWithArticles\(group\)\} user record\./
  );
  assert.doesNotMatch(page, /on both an Active and a Disabled user record/);
  // Reconciliation's Account State Conflict reads as a natural list.
  assert.equal(accountStatesText([twin, gone]), 'both Active and Disabled');
  assert.equal(accountStatesText([gone, newPerson, twin]), 'Active, In Progress and Disabled');
  const conflict = (records: UserRecord[]) =>
    reconcileEvidence(records, [], []).find(issue => issue.category === 'Account State Conflict')?.summary;
  assert.equal(conflict([newPerson, gone]), 'Doe, Test has both In Progress and Disabled records');
  assert.equal(conflict([newPerson, twin, gone]), 'Doe, Test has Active, In Progress and Disabled records');
  assert.equal(conflict([newPerson, twin]), undefined);
  const identity = readSource(new URL('../app/components/SyncIdentityReview.tsx', import.meta.url), 'utf8');
  assert.match(identity, /\{accountStateLabel\(matchedUser\)\}/);
});

test('the Existing User picker in SAAR Requests leaves out In Progress users', () => {
  const requests = readSource(new URL('../app/components/SaarRequests.tsx', import.meta.url), 'utf8');
  assert.match(requests, /user\.systemId===system\.id&&!user\.disabled&&!isInProgressUser\(user\)/);
});

test('Add User points an In Progress match to the record and its SAAR request, by person or by email', () => {
  const expected =
    'Doe, Test (ABC) already has an In Progress user record from an open SAAR request. Open that user record to file documents, or continue the request in SAAR Requests, instead of adding a second record.';
  assert.equal(addUserDuplicatePersonMessage({last: 'doe', first: 'test', organization: 'abc'}, [newPerson]), expected);
  assert.equal(addUserDuplicateEmailMessage(' P@Example.test ', [newPerson]), expected);
  const [active] = baseline;
  assert.ok(active);
  assert.equal(
    addUserDuplicateEmailMessage('a@example.test', [active]),
    'That Official Email is already assigned to another user record. Open that user to update it instead of adding a second record.'
  );
  assert.equal(addUserDuplicateEmailMessage('new@example.test', [active, newPerson]), undefined);
});
