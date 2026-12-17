import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {changeActionText, privilegedTypeChangeText} from '../app/application/user-information-edit.ts';
import {approvedNewUserRecord} from '../app/sync-review-utils.ts';
import {readPageSource} from './page-source.ts';

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
const modal = read('../app/components/UserModal.tsx'),
  review = read('../app/components/SyncIdentityReview.tsx'),
  page = readPageSource();
const record = {
  id: 'user-9',
  systemId: 'system-1',
  organization: 'GOV',
  affiliatedOrganizations: [],
  last: 'Shaw',
  first: 'Vivian',
  middle: '',
  email: '',
  disabled: false,
  roles: ['General'],
  privilegedUsernames: [],
  privilegedTypes: [],
  artifacts: []
};

test('Edit User Information takes a one-letter Middle Initial, as Add User and SAAR import do', () => {
  assert.match(
    modal,
    /<label>Middle Initial<input maxLength=\{1\} disabled=\{inProgress\} value=\{identityDraft\.middle\}/
  );
  assert.match(
    page,
    /middle=oneLine\(input\.middle\)\.slice\(0,10\)/,
    'a saved middle never exceeds the 10 characters a stored record allows'
  );
});

test('names corrected in Sync review are trimmed and kept within saved-record limits', () => {
  const approved = approvedNewUserRecord({...record, last: '  Shaw  ', first: 'Vivian\t', organization: ' gov '}, [
    'GOV',
    'NAVY'
  ]);
  assert.equal(approved.last, 'Shaw');
  assert.equal(approved.first, 'Vivian');
  assert.equal(
    approved.organization,
    'GOV',
    'an organization matching an existing one ignoring case keeps its spelling'
  );
  const long = approvedNewUserRecord(
    {...record, last: 'L'.repeat(150), first: 'F'.repeat(150), organization: 'O'.repeat(250)},
    []
  );
  assert.equal(long.last.length, 100);
  assert.equal(long.first.length, 100);
  assert.equal(long.organization.length, 200);
  assert.match(
    page,
    /newDiscoveries\.map\(item=>approvedNewUserRecord\(item\.record,pendingSync\.users\.map\(user=>user\.organization\)\)\)/
  );
  assert.match(review, /<label>Last Name<input maxLength=\{100\}/);
  assert.match(review, /<label>First Name<input maxLength=\{100\}/);
  assert.match(review, /<label>Organization<input maxLength=\{200\}/);
  assert.match(
    review,
    /return ?\(?!!item\.record\.last\.trim\(\)&&!!item\.record\.first\.trim\(\)&&!!item\.record\.organization\.trim\(\)&&/,
    'a name of only spaces cannot be approved'
  );
});

test('a privileged type change is recorded within the 500-character action limit', () => {
  assert.equal(privilegedTypeChangeText(['SA'], ['SA', 'DBA']), 'changed Privileged User Types from SA to SA, DBA');
  assert.equal(privilegedTypeChangeText([], ['SA']), 'changed Privileged User Types from none to SA');
  const many = Array.from({length: 30}, (_, index) => `TYPE${index}_${'X'.repeat(20)}`);
  assert.equal(privilegedTypeChangeText(many.slice(0, 10), many), 'changed Privileged User Types from 10 to 30 types');
  const action = changeActionText([
    'changed roles from General to Privileged',
    privilegedTypeChangeText(many.slice(0, 10), many),
    `updated ${'A'.repeat(600)}`
  ]);
  assert.ok(action.length <= 500);
  assert.match(modal, /actionParts\.push\(privilegedTypeChangeText\(user\.privilegedTypes,draft\.privilegedTypes\)\)/);
  assert.match(modal, /const action=changeActionText\(actionParts\),/);
});
