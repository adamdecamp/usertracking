import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';

import {describeOrganizationContactChanges, type OrganizationContact} from '../app/domain/organization-contacts.ts';

// Removing an organization contact used to stop for a confirmation dialog. It now saves at once and offers Undo, which
// puts the same contact back. Both steps go through the normal contact save, so both are audited.
const contacts = readSource(new URL('../app/components/OrganizationContacts.tsx', import.meta.url), 'utf8');

test('Remove Contact saves at once and offers Undo instead of asking first', () => {
  assert.doesNotMatch(contacts, /requestConfirmation/);
  assert.doesNotMatch(contacts, /globalThis\.confirm|window\.confirm/);
  assert.match(
    contacts,
    /const remove=async\(contact:OrganizationContact\)=>\{if\(await save\(contacts\.filter\(item=>item\.id!==contact\.id\),`Removed \$\{contact\.position\} \$\{contact\.name\} from \$\{contact\.organization\}\.`\)\)setRemoved\(contact\)\}/
  );
  assert.match(contacts, /onClick=\{\(\)=>void remove\(contact\)\}>Remove<\/button>/);
});

test('Undo restores the same contact and is offered only until the next change', () => {
  assert.match(
    contacts,
    /const undoRemove=async\(\)=>\{if\(!removed\|\|contacts\.some\(item=>item\.id===removed\.id\)\)return;if\(await save\(\[\.\.\.contacts,removed\],`Restored \$\{removed\.position\} \$\{removed\.name\} to \$\{removed\.organization\}\.`\)\)statusRef\.current\?\.focus\(\)\}/
  );
  // Any later saved change, Add Contact or Edit withdraws the offer; a failed save (removal or Undo) changes nothing.
  assert.match(
    contacts,
    /try\{await onSave\(sortContacts\(next\)\);markSaved\(formRef\.current\);setRemoved\(undefined\);[\s\S]*?return true\}catch/
  );
  // The status line (and its Undo button) stays up while a save runs and after it fails.
  assert.match(
    contacts,
    /const save=async\(next:OrganizationContact\[\],done:string\)=>\{setBusy\(true\);setError\(''\);try\{/
  );
  assert.match(
    contacts,
    /const startAdd=\(\)=>\{rememberOpener\(\);setError\(''\);setStatus\(''\);setRemoved\(undefined\);/
  );
  assert.match(
    contacts,
    /const startEdit=\(contact:OrganizationContact\)=>\{rememberOpener\(\);setError\(''\);setStatus\(''\);setRemoved\(undefined\);/
  );
  assert.match(
    contacts,
    /setError\(caught instanceof Error\?caught\.message:'The contacts could not be saved\.'\);return false\}/
  );
});

test('Undo is never offered in Read-Only Access and takes keyboard focus', () => {
  assert.match(
    contacts,
    /\{status&&removed&&!readOnly&&<> <button type="button" ref=\{undoRef\} disabled=\{busy\} onClick=\{\(\)=>void undoRemove\(\)\}>Undo<\/button><\/>\}/
  );
  assert.match(contacts, /<p className="dialog-message ok" role="status" ref=\{statusRef\} tabIndex=\{-1\}>/);
  assert.match(contacts, /useEffect\(\(\)=>\{if\(removed\)undoRef\.current\?\.focus\(\)\},\[removed\]\)/);
});

test('the audit log records the removal and the undo', () => {
  const issm: OrganizationContact = {
    id: 'c1',
    organization: 'GOV',
    position: 'ISSM',
    name: 'Pat Example',
    methods: [{type: 'Email', value: 'pat@example.test'}]
  };
  const removedText = describeOrganizationContactChanges([issm], []),
    restoredText = describeOrganizationContactChanges([], [issm]);
  assert.match(removedText, /^removed /);
  assert.match(restoredText, /^added /);
  assert.equal(
    removedText.replace(/^removed /, ''),
    restoredText.replace(/^added /, ''),
    'the same contact both times'
  );
});
