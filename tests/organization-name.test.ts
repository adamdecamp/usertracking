import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {existingOrganizationName} from '../app/organization-name.ts';

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');

test('a typed storage organization keeps the spelling of an existing organization', () => {
  const existing = ['GOV', 'LM', 'Army Cyber'];
  assert.equal(existingOrganizationName('gov', existing), 'GOV');
  assert.equal(existingOrganizationName('  army cyber ', existing), 'Army Cyber');
  assert.equal(existingOrganizationName(' New Org ', existing), 'New Org');
  assert.equal(existingOrganizationName('', existing), '');
});

test('Add User and Edit User Information save the existing organization spelling', () => {
  const addUser = read('../app/components/AddUser.tsx'),
    userModal = read('../app/components/UserModal.tsx'),
    page = read('../app/page.tsx');
  assert.match(
    addUser,
    /user:UserRecord=\{\.\.\.u,organization:existingOrganizationName\(u\.organization,organizations\)\};/
  );
  assert.match(addUser, /record:UserRecord=\{\.\.\.user,email:u\.email\.trim\(\),/);
  assert.match(addUser, /list="add-user-organizations"/);
  assert.match(
    userModal,
    /onEditInfo\(user,\{\.\.\.identityDraft,organization:existingOrganizationName\(identityDraft\.organization,organizations\),/
  );
  assert.match(page, /<AddUser system=\{system\} organizations=\{orgs\} /);
});

test('Add User stores evidence under the existing organization spelling', () => {
  const addUser = read('../app/components/AddUser.tsx');
  assert.match(addUser, /storeEvidenceArtifact\(root,user,kind,uploads\[kind\],'Manual Add'\)/);
  assert.doesNotMatch(addUser, /storeEvidenceArtifact\(root,u,/);
});

test("Sync saves a reviewed new user's organization with an existing organization's spelling", () => {
  assert.match(
    read('../app/page.tsx'),
    /newDiscoveries\.map\(item=>approvedNewUserRecord\(item\.record,pendingSync\.users\.map\(user=>user\.organization\)\)\)/
  );
  assert.match(
    read('../app/sync-review-utils.ts'),
    /organization:existingOrganizationName\(line\(record\.organization,200\),existingOrganizations\)/
  );
});
