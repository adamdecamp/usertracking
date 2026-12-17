import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';

import {readPageSource} from './page-source.ts';

const read = (path: string) => readSource(new URL(`../${path}`, import.meta.url), 'utf8');
const page = readPageSource(),
  header = read('app/components/DirectoryHeader.tsx'),
  share = read('app/components/ShareWithOrganizationsModal.tsx'),
  contacts = read('app/components/UserOrganizationContacts.tsx'),
  status = read('app/components/OrganizationStatusModal.tsx');

test('the User Record shows the contacts for the user’s organization', () => {
  assert.match(
    page,
    /<UserOrganizationContacts contacts=\{system\.organizationContacts\?\?\[\]\} organization=\{draft\.organization\}\/>/
  );
  assert.match(
    contacts,
    /contact\.organization\.toUpperCase\(\)===organization\.toUpperCase\(\)/,
    'organization names match without regard to case, as elsewhere'
  );
  assert.match(contacts, /sortContacts\(/, 'standard positions are listed first');
  assert.match(contacts, /mailto:\$\{value\}/);
  assert.match(contacts, /None recorded\. Add them in Organization Contacts above the User Directory\./);
});

test('quick views start from the default filters and the less-used filters sit under More Filters', () => {
  for (const label of [
    'Not Compliant',
    'Overdue',
    'Due Within 30 Days',
    'Missing Items',
    'SAAR Missing',
    'Official Email Missing'
  ])
    assert.ok(header.includes(`label:'${label}'`), `${label} is a quick view`);
  assert.match(
    header,
    /onClick=\{\(\)=>\{props\.onReset\(\);view\.apply\(props\)\}\}/,
    'a view resets the other filters first'
  );
  assert.match(
    header,
    /aria-pressed=\{activeCount===\(view\.activeOnly\?2:1\)&&view\.matches\(props\)\}/,
    'a view is shown as selected only while it is the only filter (with Active Users Only for the status views)'
  );
  const visible = header.slice(header.indexOf('<div className="filters">'), header.indexOf('{showMore&&')),
    more = header.slice(header.indexOf('{showMore&&'), header.indexOf('<div className="directory-subbar">'));
  for (const label of [
    'Search User Directory',
    'User Compliance Filter',
    'Compliance Status Filter',
    'Organization Filter'
  ])
    assert.ok(visible.includes(`aria-label="${label}"`), `${label} is always visible`);
  for (const label of [
    'User Status Filter',
    'Document Filter',
    'Role Filter',
    'Privileged User Type Filter',
    'SAAR Status Filter',
    'Official Email Filter',
    'Affiliated Organization Filter'
  ])
    assert.ok(more.includes(`aria-label="${label}"`), `${label} is under More Filters`);
  assert.match(
    header,
    /const showMore=moreOpen\|\|moreActive>0;/,
    'a filter that is narrowing the list is never hidden'
  );
});

test('Share with Organizations replaces the status-file button and opens each format with the organizations chosen', () => {
  assert.match(header, /onClick=\{props\.onSnapshot\}>Share with Organizations<\/button>/);
  assert.match(page, /onSnapshot=\{\(\)=>setModal\('share'\)\}/);
  assert.match(
    page,
    /onPdf=\{\(organizations,emailing\)=>\{setReportPreset\(\{systemIds:\[system\.id\],organizations,emailing\}\);setModal\('report'\)\}\}/
  );
  assert.match(
    page,
    /onStatusFile=\{organization=>\{setStatusOrganization\(organization\);setModal\('organization-status'\)\}\}/
  );
  assert.match(
    page,
    /onComplianceSnapshot=\{\(\)=>\{setReportPreset\(undefined\);setModal\('report'\)\}\}/,
    'the Reports menu still opens Compliance Snapshot with its usual defaults'
  );
  assert.match(
    page,
    /systemIds=\(defaults\.length\?defaults:systems\.map\(system=>system\.id\)\)\.slice\(0,1\)/,
    'the snapshot always covers the one system'
  );
  assert.match(page, /useState<string\[\]>\(preset\?\.organizations\?\?/);
  assert.match(page, /useState\(preset\?\.emailing\?\?false\)/);
  assert.match(
    status,
    /first=organizations\.includes\(initialOrganization\)\?initialOrganization:\(?organizations\[0\]/
  );
  assert.match(
    share,
    /const active=users\.filter\(hasActiveAccount\)/,
    'the shared CSV covers active users (not In Progress), like the dashboard'
  );
  assert.match(share, /organizationCsv\(system,active,chosen,asOf\)/);
  assert.match(
    readSource(new URL('../app/application/organization-share-email.ts', import.meta.url), 'utf8'),
    /filteredDirectoryCsvRows\(activeUsers\.filter\(user=>hasActiveAccount\(user\)&&organizations\.includes\(user\.organization\)\),system,asOf\)/,
    'the CSV holds the chosen organizations’ active users'
  );
  assert.match(share, /services\.audit\(`EXPORT ORGANIZATION COMPLIANCE CSV:/, 'the CSV export is audited');
  assert.match(
    share,
    /disabled=\{busy\|\|chosen\.length!==1\} title=\{[^}]*\} onClick=\{\(\)=>\{[^}]*const\[organization\]=chosen;if\(organization!==undefined\)onStatusFile\(organization\)\}\}/,
    'a single status file is for exactly one organization'
  );
});
