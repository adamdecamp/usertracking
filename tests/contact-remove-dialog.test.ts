import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';

// Removing an organization contact was the only action that asked through the browser's own confirm() box. It now uses
// the application's accessible confirmation dialog like every other destructive action.
const contacts = readSource(new URL('../app/components/OrganizationContacts.tsx', import.meta.url), 'utf8');

test('removing an organization contact asks through the application confirmation dialog', () => {
  assert.match(contacts, /import \{requestConfirmation\} from '\.\/ConfirmationCenter';/);
  assert.match(
    contacts,
    /const remove=async\(contact:OrganizationContact\)=>\{if\(await requestConfirmation\(\{title:`Remove \$\{contact\.position\} \$\{contact\.name\}\?`,[\s\S]*?confirmLabel:'Remove Contact',danger:true\}\)\)void save\(/
  );
  assert.doesNotMatch(contacts, /globalThis\.confirm|window\.confirm/);
  assert.match(contacts, /onClick=\{\(\)=>void remove\(contact\)\}>Remove<\/button>/);
});
