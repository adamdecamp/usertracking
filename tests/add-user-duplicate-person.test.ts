import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';
import {addUserDuplicatePersonMessage, identityOrganizationKey} from '../app/application/user-identity-duplicate.ts';
import {readPageSource} from './page-source.ts';

const person = (last: string, first: string, organization: string, disabled = false) => ({
  last,
  first,
  organization,
  disabled
});

test('Add User refuses a second record when an Active user has the same Last, First, and Organization', () => {
  const message = addUserDuplicatePersonMessage(person(' doe ', 'jane', 'org-a '), [
    person('Doe', 'Jane', 'ORG-A', true),
    person('Doe', 'Jane', 'Org-A')
  ]);
  assert.equal(
    message,
    'Doe, Jane (Org-A) already has an Active user record in this system. Open that user record to update it instead of adding a second record.'
  );
});

test('Add User points to Re-enable User when only a Disabled record has the same person', () => {
  const message = addUserDuplicatePersonMessage(person('Doe', 'Jane', 'ORG-A'), [person('Doe', 'Jane', 'ORG-A', true)]);
  assert.equal(
    message,
    'Doe, Jane (ORG-A) already has a Disabled user record in this system. To find it in the User Directory, choose More Filters and change Active and In Progress to Disabled Users, then open that user record and choose Re-enable User under Account Changes instead of adding a second record.'
  );
});

test('Add User allows the same name in a different organization, as Sync does', () => {
  assert.equal(
    addUserDuplicatePersonMessage(person('Doe', 'Jane', 'ORG-B'), [
      person('Doe', 'Jane', 'ORG-A'),
      person('Doe', 'John', 'ORG-B')
    ]),
    undefined
  );
  assert.notEqual(identityOrganizationKey('Doe', 'Jane', 'ORG-A'), identityOrganizationKey('Doe', 'Jane', 'ORG-B'));
  assert.equal(identityOrganizationKey('doe ', ' jane', 'org-a'), identityOrganizationKey('DOE', 'JANE', 'ORG-A'));
});

test('Add User checks the person before any evidence is stored, and Sync uses the same key', () => {
  const addUser = readSource(new URL('../app/components/AddUser.tsx', import.meta.url), 'utf8'),
    check = addUser.indexOf(
      'const duplicatePerson=addUserDuplicatePersonMessage(u,existingUsers);if(duplicatePerson)throw new InputError(duplicatePerson);'
    );
  assert.ok(check > 0, 'the duplicate person check is present');
  assert.ok(check < addUser.indexOf('storeEvidenceArtifact(root,'), 'it runs before any evidence is stored');
  const page = readPageSource();
  assert.match(
    page,
    /import \{deletedUserScopes,identityOrganizationKey\} from '\.\/application\/user-identity-duplicate';/
  );
  assert.doesNotMatch(page, /function identityOrganizationKey\(/);
});
