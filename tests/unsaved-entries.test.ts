import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {forgetSavedEntries} from '../app/components/unsaved-entries.ts';

// A window asks "Close this window?" only while it holds entries that were not saved. Without a way to say the
// entries were saved, Manage Systems kept asking after Save Changes, and × and Escape seemed to do nothing.
const read = (name: string) =>
  readSource(new URL(`../app/components/${name}`, import.meta.url), 'utf8').replace(/\r\n/g, '\n');
const section = (...fields: string[]) => ({contains: (field: string) => fields.includes(field)});

test('saving a section forgets only the fields inside it', () => {
  const changed = new Set(['edit-name', 'edit-type', 'add-name']);
  forgetSavedEntries(changed, section('edit-name', 'edit-type'));
  assert.deepEqual([...changed], ['add-name'], 'a typed but unsaved field elsewhere in the window still asks');
  forgetSavedEntries(changed, section('add-name'));
  assert.equal(changed.size, 0, 'once everything is saved the window closes without asking');
});

test('a missing section forgets nothing and no section forgets everything', () => {
  const changed = new Set(['field']);
  forgetSavedEntries(changed, null);
  assert.equal(changed.size, 1, 'a section that is not on screen must not clear unsaved entries');
  forgetSavedEntries(changed);
  assert.equal(changed.size, 0);
});

test('AccessibleModal asks only about changed fields and lets its windows mark entries saved', () => {
  const source = read('AccessibleModal.tsx');
  assert.match(source, /export function useMarkSaved\(\)/);
  assert.match(source, /changed\.current\.add\(target\)/, 'each changed field is remembered');
  assert.match(
    source,
    /if\(changed\.current\.size>0\)\{asking\.current=true;const discard=await requestConfirmation\(/,
    'the prompt stays for unsaved entries'
  );
  assert.match(source, /forgetSavedEntries\(changed\.current,section\)/);
  assert.match(
    source,
    /<MarkSavedContext\.Provider value=\{markSaved\}><LeaveWindowContext\.Provider value=\{leaveWindow\}>\{children\}<\/LeaveWindowContext\.Provider><\/MarkSavedContext\.Provider>/,
    'every window can reach it'
  );
});

test('windows that save in place mark the saved section, not the whole window', () => {
  const cases: [string, RegExp[]][] = [
    [
      'SystemsModal.tsx',
      [
        /timeZone:editTimeZone\|\|undefined\}\);markSaved\(editRef\.current\);setEditing\(false\)/,
        /markSaved\(addRef\.current\);setName\(''\)/,
        /className="form-grid add-system" ref=\{addRef\}/,
        /className="form-grid system-edit" ref=\{editRef\}/
      ]
    ],
    [
      'OrganizationsModal.tsx',
      [/markSaved\(addRef\.current\);setName\(''\)/, /className="form-grid add-system" ref=\{addRef\}/]
    ],
    [
      'OrganizationContacts.tsx',
      [
        /await onSave\(sortContacts\(next\)\);markSaved\(formRef\.current\)/,
        /className="organization-contact-form" ref=\{formRef\}/,
        /aria-label="Filter Contacts by Organization" data-ignore-unsaved/
      ]
    ],
    [
      'UserModal.tsx',
      [
        /markSaved\(identityRef\.current\);setEditingInfo\(false\)/,
        /className="change-box identity-edit" ref=\{identityRef\}/,
        /markSaved\(exceptionRef\.current\);setStored\(updated\);setDraft\(current=>withAccessOf\(updated,current\)\)/,
        /className="change-box exception-form" ref=\{exceptionRef\}/
      ]
    ]
  ];
  for (const [name, patterns] of cases) {
    const source = read(name);
    assert.match(
      source,
      /import \{(?:useLeaveWindow,)?useMarkSaved\} from '\.\/AccessibleModal';/,
      `${name} uses the shared helper`
    );
    assert.doesNotMatch(
      source,
      /markSaved\(\)/,
      `${name} never clears the whole window, which could hide unsaved entries`
    );
    for (const pattern of patterns) assert.match(source, pattern, `${name}: ${pattern}`);
  }
});
