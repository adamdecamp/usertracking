import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {
  canonicalPosition,
  contactPositionChoices,
  normalizeContact,
  type OrganizationContact
} from '../app/domain/organization-contacts.ts';

const officer: OrganizationContact = {
  id: 'c1',
  organization: 'GOV',
  position: 'Security Officer',
  name: 'Jordan Lee',
  methods: [{type: 'Email', value: 'jordan.lee@example.test'}]
};

test('a typed custom position keeps the spelling already used in the system', () => {
  const choices = contactPositionChoices([officer]);
  assert.equal(canonicalPosition('security officer', choices), 'Security Officer');
  assert.equal(canonicalPosition('isso', choices), 'ISSO');
  assert.equal(canonicalPosition('Records Custodian', choices), 'Records Custodian');
  const saved = normalizeContact(
    {...officer, id: 'c2', organization: 'gov', position: ' SECURITY   officer ', name: 'Pat Kim'},
    ['GOV'],
    choices
  );
  assert.equal(saved.position, 'Security Officer');
  assert.deepEqual(
    contactPositionChoices([officer, saved]).filter(value => value.toUpperCase() === 'SECURITY OFFICER'),
    ['Security Officer']
  );
});

test('Organization Contacts passes the positions already in use when it saves', () => {
  assert.match(
    readSource(new URL('../app/components/OrganizationContacts.tsx', import.meta.url), 'utf8'),
    /normalizeContact\(\{[^}]*\},allOrganizations,choices\)/
  );
});
