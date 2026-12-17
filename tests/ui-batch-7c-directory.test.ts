import assert from 'node:assert/strict';
import {test} from 'node:test';
import {readSource} from './support/read-source.ts';
import type {UserRecord} from '../app/domain/tracker-models.ts';
import {
  compareUsersByName,
  defaultDirectorySort,
  nextDirectorySort,
  sortDirectoryUsers
} from '../app/application/directory-sort.ts';
import {elementAt} from './support/defined.ts';

// UI batch 7c, the main screen: a sortable User Directory, figures that show their users, and plainer state.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8'),
  component = (name: string) => read(`../app/components/${name}`),
  css = read('../app/globals.css').replace(/\/\*[\s\S]*?\*\//g, ''),
  page = read('../app/page.tsx'),
  header = component('OperatorDashboardHeader.tsx'),
  row = component('DirectoryRow.tsx');

const user = (id: string, last: string, first: string, middle = '', extra: Partial<UserRecord> = {}) =>
  ({
    id,
    systemId: 's',
    last,
    first,
    middle,
    email: '',
    organization: '',
    affiliatedOrganizations: [],
    roles: ['General'],
    privilegedTypes: [],
    disabled: false,
    artifacts: [],
    ...extra
  }) as unknown as UserRecord;

test('the directory opens A-Z by last, then first, then middle name, ignoring case and accents', () => {
  const people = [
    user('1', 'smith', 'Bea'),
    user('2', 'Adams', 'Zoe'),
    user('3', 'Smith', 'Al', 'B'),
    user('4', 'Smith', 'Al', 'A'),
    user('5', 'Émile', 'Ann')
  ];
  const asOf = new Date('2026-12-15T12:00:00Z');
  assert.deepEqual(
    sortDirectoryUsers(people, defaultDirectorySort, asOf).map(item => item.id),
    ['2', '5', '4', '3', '1']
  );
  assert.equal(compareUsersByName(user('a', 'Lee', 'x'), user('b', 'LEE', 'X')), 0);
  assert.deepEqual(
    sortDirectoryUsers(people, {column: 'user', direction: 'descending'}, asOf).map(item => item.id),
    ['1', '3', '4', '5', '2']
  );
  const byOrganization = sortDirectoryUsers(
    [user('1', 'B', 'b', '', {organization: 'Zed'}), user('2', 'A', 'a', '', {organization: 'alpha'})],
    {column: 'organization', direction: 'ascending'},
    asOf
  );
  assert.deepEqual(
    byOrganization.map(item => item.id),
    ['2', '1']
  );
});

test('a document column sorts Overdue (most days first), Missing, Due, then Current, with N/A last', () => {
  const asOf = new Date('2026-11-22T18:00:00.000Z'),
    saar = (date: string) => [{kind: 'DoD Cyber Cert', filename: `X_Test_(GOV)_DoD_Cyber_Cert_${date}.pdf`}],
    people = [
      user('current', 'Current', 'a', '', {artifacts: saar('01OCT2026')}),
      user('soon', 'Soon', 'a', '', {artifacts: saar('01DEC2025')}),
      user('late', 'Late', 'a', '', {artifacts: saar('01MAR2025')}),
      user('later', 'Later', 'a', '', {artifacts: saar('01JAN2025')}),
      user('none', 'None', 'a')
    ];
  assert.deepEqual(
    sortDirectoryUsers(people, {column: 'DoD Cyber Cert', direction: 'ascending'}, asOf).map(item => item.id),
    ['later', 'late', 'none', 'soon', 'current']
  );
  assert.deepEqual(
    sortDirectoryUsers(people, {column: 'DoD Cyber Cert', direction: 'descending'}, asOf).map(item => item.id),
    ['current', 'soon', 'none', 'late', 'later']
  );
  // Privileged training applies only to privileged users, so a General user's N/A stays at the bottom.
  const na = sortDirectoryUsers(
    [user('general', 'A', 'a'), ...people.slice(0, 1).map(item => ({...item, roles: ['Privileged']}))],
    {column: 'Privileged User Training Cert', direction: 'descending'},
    asOf
  );
  assert.equal(na.at(-1)!.id, 'general');
});

test('a heading sorts by its column, a second press reverses it, and the sort is not saved', () => {
  assert.deepEqual(nextDirectorySort(defaultDirectorySort, 'user'), {column: 'user', direction: 'descending'});
  assert.deepEqual(nextDirectorySort(defaultDirectorySort, 'SAAR'), {column: 'SAAR', direction: 'ascending'});
  assert.deepEqual(nextDirectorySort({column: 'SAAR', direction: 'ascending'}, 'SAAR'), {
    column: 'SAAR',
    direction: 'descending'
  });
  const heading = component('SortableHeading.tsx');
  assert.match(heading, /<th scope="col" aria-sort=\{active\?sort\.direction:undefined\}>/);
  assert.match(heading, /<button type="button" className="sort-heading" onClick=\{\(\)=>onSort\(column\)\}>/);
  assert.match(heading, /<span className=\{active\?'sort-arrow active':'sort-arrow'\} aria-hidden="true">/);
  assert.match(page, /<SortableHeading column="user" label="User"/);
  assert.match(page, /<SortableHeading column="organization" label="Organization"/);
  assert.match(page, /<SortableHeading key=\{kind\} column=\{kind\} label=\{label\}/);
  assert.match(page, /<th scope="col">Role<\/th>/);
  assert.match(
    page,
    /function sortDirectory\(column:string\)\{setDirectorySort\(current=>nextDirectorySort\(current,column\)\);setDirectoryPageIndex\(0\)\}/
  );
  // Only the screen is sorted; the CSV export keeps the filtered list as it was.
  assert.match(page, /paginateItems\(sortedVisible,directoryPageIndex/);
  assert.match(page, /filteredDirectoryCsvRows\(visible,system,asOf\)/);
  const saved = page.slice(page.indexOf('localStorage.setItem(directoryPreferencesKey'));
  assert.doesNotMatch(
    saved.slice(0, saved.indexOf('}catch')),
    /[Ss]ort/,
    'the sort is not saved with the directory preferences'
  );
});

test('the figures list their users in the directory and bring it into view', () => {
  for (const state of ['Due Within 30 Days', 'Overdue', 'Missing'])
    assert.match(page, new RegExp(`onClick=\\{\\(\\)=>showStatus\\('${state}'\\)\\}`));
  assert.match(
    page,
    /function showStatus\(state:NotificationState\)\{resetFilters\(\);setAccountFilter\(activeOnlyAccountFilter\);setStatusFilter\(state\);revealDirectory\(\)\}/
  );
  assert.match(
    page,
    /function showCompliance\(value:string\)\{resetFilters\(\);setComplianceFilter\(value\);revealDirectory\(\)\}/
  );
  assert.match(
    page,
    /requestAnimationFrame\(\(\)=>\{const directory=document\.getElementById\('user-directory'\);directory\?\.scrollIntoView\?\.\(\{block:'start'\}\);\/\/[^\n]*\ndirectory\?\.focus\(\{preventScroll:true\}\)\}\)/
  );
  assert.doesNotMatch(page, /openMessages|Contact These Users|Non-Compliant Users/);
  assert.match(page, /<span>Not Compliant Users<\/span>/);
  // Contact Users stays on the toolbar for Full Access.
  assert.match(header, /\{props\.canWrite&&<button type="button" className="contact-users-button"/);
});

test('Account Status is gone; a disabled user is marked in grey under the name, and Compliance is pinned', () => {
  assert.doesNotMatch(page, /Account Status/);
  assert.doesNotMatch(row, /'Active'/);
  assert.match(
    row,
    /\{u\.disabled&&<span className="status not-applicable account-disabled">Disabled<\/span>\}\{inProgress&&<span className="status in-progress account-in-progress" title=\{inProgressAccountTitle\}>In Progress<\/span>\}<\/th><td><ComplianceBadge/
  );
  assert.match(
    css,
    /\.directory \.table-wrap th:nth-child\(2\),\.directory \.table-wrap td:nth-child\(2\)\{position:sticky;left:220px;width:130px;min-width:130px;/
  );
  assert.match(
    css,
    /\.directory \.table-wrap th:nth-child\(2\),\.directory \.table-wrap td:nth-child\(2\)\{left:190px;width:116px;min-width:116px\}/
  );
});

test('the Read-Only banner says what Read-Only Access can do and scrolls with the page', () => {
  assert.match(
    header,
    /You can review, search, and filter, and view the audit log and export its receipt\. To export the directory, run reports, or change records, switch to Full Access\./
  );
  assert.doesNotMatch(header, /To export, report, or change records/);
  const guide = read('../app/user-guide/page.tsx');
  assert.match(
    guide,
    /<b>Read-Only:<\/b> Review, search, and filter, and view the audit log and export its receipt, without changing records or evidence\. To export the directory, run reports, or change records, switch to Full Access\./
  );
  assert.doesNotMatch(guide, /To export, report, or change records/);
  // The audit receipt really is exported in Read-Only Access: the Audit Log button and the receipt button are not
  // gated on canWrite.
  assert.match(component('OperationalPanels.tsx'), /Export Independent Audit Receipt/);
  assert.doesNotMatch(header, /report, and export/);
  assert.match(css, /\.read-only-banner\{position:relative;max-width:1500px;/);
  assert.doesNotMatch(css, /\.read-only-banner\{position:sticky/);
});

test('both page bars sit outside the table scroll box', () => {
  const directory = page.slice(page.indexOf('<div ref={directoryTopPager}>'));
  const wrapStart = directory.indexOf('<div className="table-wrap" ref={directoryTable}>'),
    wrapEnd = directory.indexOf('</table>', wrapStart);
  const pagers = [...directory.matchAll(/<DirectoryPagination\{/g)].map(match => match.index);
  assert.equal(pagers.length, 2);
  assert.ok(elementAt(pagers, 0) < wrapStart, 'the top pager is above the scroll box');
  assert.ok(elementAt(pagers, 1) > directory.indexOf('</div>', wrapEnd), 'the bottom pager is below the scroll box');
  assert.match(directory, /<div ref=\{directoryTopPager\}><DirectoryPagination\{/);
});

test('an empty directory says whether the system has no users or the filters hide them', () => {
  // Decided from the users the default filters would list, so a system whose users are all disabled (or only in an
  // archived system) never blames filters that are already at their defaults.
  assert.match(
    page,
    /directoryListedUsers=systemUsers\.filter\(u=>!systemsById\.get\(u\.systemId\)\?\.archived\),hasListableUsers=directoryListedUsers\.some\(u=>!u\.disabled\),onlyDisabledUsers=!hasListableUsers&&directoryListedUsers\.length>0/
  );
  assert.match(page, /const directoryFiltersSet=accountFilter!==defaultAccountFilter\|\|/);
  assert.match(
    page,
    /hasListableUsers\|\|directoryFiltersSet\?'No users match these filters\.':onlyDisabledUsers\?'All users in this system are disabled\.':'No users yet\.'/
  );
  assert.match(
    page,
    /\{system&&directoryFiltersSet&&<button type="button" className="secondary" onClick=\{resetFilters\}>Reset Filters<\/button>\}/
  );
  assert.match(
    page,
    /\{system&&onlyDisabledUsers&&!directoryFiltersSet&&<button type="button" className="secondary" onClick=\{\(\)=>\{setAccountFilter\('Disabled users'\);setDirectoryPageIndex\(0\)\}\}>Show Disabled Users<\/button>\}/
  );
  assert.match(component('DirectoryHeader.tsx'), /<option value="Disabled users">Disabled Users<\/option>/);
  assert.doesNotMatch(page, /system&&systemUsers\.length>0&&<button/);
  assert.match(page, /\{visible\.length>0&&<thead>/);
});

test('the main Sync button always names its action', () => {
  assert.doesNotMatch(page, /setSyncText\('(?:No Updates|Sync Failed|Sync Paused|Sync Stopped|Backup Restored)'\)/);
  assert.doesNotMatch(page, /setSyncText\(`Applied/);
  assert.doesNotMatch(page, /setTimeout\(\(\)=>setSyncText/);
  assert.deepEqual([...new Set([...page.matchAll(/setSyncText\('([^']*)'\)/g)].map(match => match[1]))].sort(), [
    'Scanning…',
    'Stopping…',
    'Sync'
  ]);
});

test('Commit Session says changes are waiting in words, and an unfinished Sync review can be reopened', () => {
  assert.match(
    header,
    /Commit Session\{\/\*[^*]*\*\/\}\{commitReady&&<span className="commit-waiting"> · Changes Waiting<\/span>\}/
  );
  assert.match(
    header,
    /disabled=\{props\.syncRunning\|\|!\(props\.pendingCleanupCount\|\|props\.pendingReviewCount\)\}/
  );
  assert.match(header, /`Resume Sync Review \(\$\{props\.pendingReviewCount\}\)`/);
  assert.match(
    page,
    /pendingReviewCount=pendingSync\?pendingSync\.candidates\.length\+pendingSync\.newUsers\.length\+pendingSync\.disabledStatusUpdates\.length\+pendingSync\.reactivationCandidates\.length:0/
  );
});

test("the User Guide says how Contact Users picks up a figure's status", () => {
  const guide = read('../app/user-guide/page.tsx');
  assert.match(
    guide,
    /With Full Access, select <b>Contact Users<\/b> beside the dashboard menus\. If a Missing, Due Within 30 Days, or Overdue figure set the directory&apos;s status filter, Contact Users opens on that status\./
  );
  assert.doesNotMatch(guide, /or select Missing, Due Within 30 Days, or Overdue on the dashboard/);
  assert.match(
    page,
    /statusFilter==='Due Within 30 Days'\|\|statusFilter==='Overdue'\|\|statusFilter==='Missing'\?statusFilter:'Missing'/
  );
});

test('the column hint sits directly above the table, below the top page controls', () => {
  assert.match(
    page,
    /<\/div>\{\/\*[^*]*\*\/\}<SidewaysScrollHint target=\{directoryTable\}\/><div className="table-wrap" ref=\{directoryTable\}>/
  );
  assert.ok(
    page.indexOf('<div ref={directoryTopPager}>') < page.indexOf('<SidewaysScrollHint target={directoryTable}/>')
  );
  assert.match(css, /\.sideways-hint\{[^}]*margin:14px 0 ?-8px;/);
});
