import assert from 'node:assert/strict';
import test from 'node:test';
import {identityEditPending, identityEditPendingNotice, submitLabel} from '../app/application/user-record-actions.ts';
import {missingOfficialEmailUpdate} from '../app/user-update-utils.ts';
import {readSource} from './support/read-source.ts';

// Field report on 1.9.6: an operator typed a user's email into Edit User Information, pressed the window's main
// button ("Save Official Email"), saw "User Record Saved ... added missing Official Email", and the email was still
// blank. The main button can never save an email; only Save User Information in that form does.

const modal = readSource(new URL('../app/components/UserModal.tsx', import.meta.url), 'utf8');

const stored = {
  last: 'Shaw',
  first: 'Vivian',
  middle: 'A',
  email: '',
  organization: 'GOV',
  affiliatedOrganizations: ['ALPHA', 'BRAVO']
};
const typedAsStored = {last: 'Shaw', first: 'Vivian', middle: 'A', email: '', organization: 'GOV'};

const organizations = ['GOV', 'NAVY'];

/** The check the window's gate rests on, with no extra guard of its own, so a blank entry has to be refused there. */
function emailUpdateReady(userEmail: string, draftEmail: string) {
  return missingOfficialEmailUpdate(userEmail, draftEmail).allowed;
}

test('a record missing its Official Email does not offer Save Official Email when nothing would be saved', () => {
  const ready = emailUpdateReady('', '');
  assert.equal(ready, false);
  assert.equal(
    submitLabel({statusChange: false, modifyPrivileges: false, disabled: false, emailUpdate: ready}),
    'Nothing to Save'
  );
  assert.equal(emailUpdateReady('', '   '), false);
  assert.equal(emailUpdateReady('kept@example.test', 'kept@example.test'), false);
  // Only a real new email for a record without one reads Save Official Email.
  const filled = emailUpdateReady('', 'vivian.shaw@example.test');
  assert.equal(filled, true);
  assert.equal(
    submitLabel({statusChange: false, modifyPrivileges: false, disabled: false, emailUpdate: filled}),
    'Save Official Email'
  );
  // A file still names the file, whatever the email state.
  assert.equal(
    submitLabel({statusChange: false, modifyPrivileges: false, disabled: false, files: 1, emailUpdate: false}),
    'Store 1 File'
  );
});

test('Edit User Information counts as unsaved only when something was really changed', () => {
  // Opening the form copies the record into it; that alone must not block the main button.
  assert.equal(identityEditPending(stored, typedAsStored, 'ALPHA, BRAVO', organizations), false);
  assert.equal(
    identityEditPending(stored, {...typedAsStored, last: ' Shaw '}, ' ALPHA ; BRAVO ', organizations),
    false
  );
  // Save User Information stores "gov" as the existing GOV and cuts the Middle Initial to 10 characters, so neither
  // is a change it would store.
  assert.equal(
    identityEditPending(stored, {...typedAsStored, organization: ' gov '}, 'ALPHA, BRAVO', organizations),
    false
  );
  assert.equal(
    identityEditPending(
      {...stored, middle: 'ABCDEFGHIJ'},
      {...typedAsStored, middle: 'ABCDEFGHIJK'},
      'ALPHA, BRAVO',
      organizations
    ),
    false
  );
  // A new organization keeps the spelling typed, so a case change to one not on the list is stored.
  assert.equal(
    identityEditPending(
      {...stored, organization: 'Acme'},
      {...typedAsStored, organization: 'ACME'},
      'ALPHA, BRAVO',
      organizations
    ),
    true
  );
  assert.equal(
    identityEditPending(stored, {...typedAsStored, email: 'vivian.shaw@example.test'}, 'ALPHA, BRAVO', organizations),
    true
  );
  assert.equal(
    identityEditPending(stored, {...typedAsStored, organization: 'NAVY'}, 'ALPHA, BRAVO', organizations),
    true
  );
  assert.equal(identityEditPending(stored, {...typedAsStored, middle: 'B'}, 'ALPHA, BRAVO', organizations), true);
  assert.equal(identityEditPending(stored, typedAsStored, 'ALPHA', organizations), true);
  assert.match(identityEditPendingNotice.message, /Save or cancel the User Information changes first/);
  assert.match(identityEditPendingNotice.message, /Save User Information/);
  assert.equal(identityEditPendingNotice.title, 'User Information Not Saved');
});

test('the User Record gates Save Official Email on a real email and wires the pieces together', () => {
  assert.match(modal, /emailUpdateReady=!user\.email\.trim\(\)&&!!draft\.email\.trim\(\)&&missingEmailUpdate\.allowed/);
  assert.match(
    modal,
    /identityChangesPending=editingInfo&&identityEditPending\(draft,identityDraft,affiliatedOrganizationText,organizations\)/
  );
  // The main button refuses, before anything is stored, while the form holds unsaved changes.
  assert.match(
    modal,
    /async function submit\(\)\{(?:\/\/[^\n]*\n)*if\(identityChangesPending\)\{notify\(identityEditPendingNotice\.message,'warning',identityEditPendingNotice\.title\);return\}const root=rootFor/
  );
  // The record never takes an email from the Edit form on the main button's path.
  const submitBody = modal.slice(
    modal.indexOf('async function submit()'),
    modal.indexOf('async function deleteRecord()')
  );
  assert.ok(submitBody.length > 0);
  assert.doesNotMatch(submitBody, /identityDraft\.email/);
});

test('"added missing Official Email" is written only when the stored record really gains one', () => {
  assert.match(modal, /savedEmail=draft\.email\.trim\(\)/);
  assert.match(modal, /emailAdded=emailUpdateReady&&!!savedEmail&&savedEmail!==user\.email\.trim\(\)/);
  assert.match(modal, /if\(emailAdded\)actionParts\.push\('added missing Official Email'\)/);
  assert.match(modal, /\(emailAdded&&!statusChange&&!modify&&!hasDirectUploads\?'Official Email added/);
  assert.match(modal, /email:draft\.email\.trim\(\),/);
  assert.doesNotMatch(modal, /if\(emailUpdateReady\)actionParts\.push/);
});

test('"Official Email Missing" offers Add Official Email, which opens the form at the email field', () => {
  assert.match(
    modal,
    /<span className="record-email-missing">Official Email Missing\{!systemArchived&&<button type="button" className="link-button" disabled=\{saving\} onClick=\{addOfficialEmail\}>Add Official Email<\/button>\}<\/span>/
  );
  assert.match(
    modal,
    /function addOfficialEmail\(\)\{if\(editingInfo\)\{emailInput\.current\?\.focus\(\);return\}focusEmailInput\.current=true;openIdentityEdit\(\)\}/
  );
  assert.match(modal, /<input type="email" ref=\{emailInput\}/);
  assert.match(
    modal,
    /useEffect\(\(\)=>\{if\(!focusEmailInput\.current\|\|!emailInput\.current\)return;focusEmailInput\.current=false;emailInput\.current\.focus\(\)\}\)/
  );
});
