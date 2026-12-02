import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {officialEmailUpdate} from '../app/user-update-utils.ts';
import {readPageSource} from './page-source.ts';

const addUser = readSource(new URL('../app/components/AddUser.tsx', import.meta.url), 'utf8');

test('Add User refuses an Official Email another user in the system already has, before storing evidence', () => {
  const check = addUser.indexOf(
    "if(existingEmails.some(value=>value.trim().toLowerCase()===u.email.trim().toLowerCase()))throw new InputError('That Official Email is already assigned to another user record."
  );
  assert.ok(check > 0, 'the duplicate check is present');
  assert.ok(check < addUser.indexOf('storeEvidenceArtifact(root,'), 'it runs before any evidence is stored');
  assert.match(
    readPageSource(),
    /<AddUser system=\{system\} organizations=\{orgs\} existingEmails=\{users\.filter\(item=>item\.systemId===system\.id\)\.map\(item=>item\.email\)\} onAdd=/
  );
});

test('Edit User Information already refuses the same duplicate, ignoring case', () => {
  const result = officialEmailUpdate('pat.kim@example.test', 'Vivian.Shaw@Example.test', ['vivian.shaw@example.test']);
  assert.equal(result.allowed, false);
});
