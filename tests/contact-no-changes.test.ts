import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {normalizeContact, sameContact, type OrganizationContact} from '../app/domain/organization-contacts.ts';

const saved: OrganizationContact = {
  id: 'c1',
  organization: 'GOV',
  position: 'ISSO',
  name: 'Jordan Lee',
  methods: [{type: 'Email', value: 'jordan.lee@example.test'}]
};

test('a contact saved again with the same details is recognized as unchanged', () => {
  const resubmitted = normalizeContact(
    {
      ...saved,
      organization: 'gov',
      position: ' isso ',
      name: '  Jordan   Lee ',
      methods: [{type: 'Email', value: ' Jordan.Lee@Example.test '}]
    },
    ['GOV']
  );
  assert.equal(sameContact(saved, resubmitted), true, 'cleaning the typed values gives the stored contact back');
  assert.equal(sameContact(saved, {...saved, name: 'Pat Kim'}), false);
  assert.equal(
    sameContact(saved, {...saved, methods: [...saved.methods, {type: 'Phone', value: '(555) 555-0100'}]}),
    false
  );
});

test('Organization Contacts says there is nothing to save instead of reporting an update', () => {
  const component = readSource(new URL('../app/components/OrganizationContacts.tsx', import.meta.url), 'utf8');
  assert.match(
    component,
    /if\(existing&&sameContact\(existing,contact\)\)\{markSaved\(formRef\.current\);setDraft\(undefined\);setError\(''\);setStatus\(`No changes to save for \$\{contact\.position\} \$\{contact\.name\}\.`\);return\}void save\(/
  );
});
