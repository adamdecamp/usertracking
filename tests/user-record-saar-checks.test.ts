import assert from 'node:assert/strict';
import test from 'node:test';

import {
  disabledSaarUploadRefusal,
  reenableSaarRefusal,
  userRecordSaarDifferenceNote,
  userRecordSaarDifferences,
  userRecordSaarRefusal,
  userRecordSubmitSaarRefusal
} from '../app/application/user-record-saar.ts';
import {notFillableSaarError} from '../app/application/saar-read-result.ts';
import {readSource} from './support/read-source.ts';

const active = 'Doe_Jane_(EXAMPLE)_GEN_SAAR_15APR2026.pdf.zip',
  older = 'Doe_Jane_(EXAMPLE)_GEN_SAAR_15JAN2026.pdf.zip',
  disabledName = 'Doe_Jane_(EXAMPLE)_GEN_SAAR_DISABLED_01MAR2026.pdf.zip',
  record = {last: 'Doe', first: 'Jane', email: 'jane.doe@example.test'},
  disabledUser = {
    disabled: true,
    artifacts: [],
    changes: [{timestamp: '2026-03-01T12:00:00.000Z', action: 'disabled user', description: 'Left', files: []}]
  };

test('a User Record SAAR is refused when it is not a fillable form, as in Add User', () => {
  assert.equal(userRecordSaarRefusal(active, {error: notFillableSaarError}, false), `SAAR: ${notFillableSaarError}`);
  // An encrypted SAAR (or one with a blank email field) follows Add User's manual-entry rule and is accepted.
  assert.equal(
    userRecordSaarRefusal(active, {error: 'The SAAR is encrypted.', manualEntryAllowed: true}, false),
    undefined
  );
  assert.equal(userRecordSaarRefusal(active, {}, false), undefined);
});

test('a DISABLED SAAR is accepted only for Disable User', () => {
  assert.equal(userRecordSaarRefusal(disabledName, {}, false), disabledSaarUploadRefusal);
  assert.equal(userRecordSaarRefusal(disabledName, {}, true), undefined);
  assert.equal(
    userRecordSubmitSaarRefusal({
      user: {...disabledUser, disabled: false},
      statusChange: false,
      rowSaar: {filename: disabledName}
    }),
    disabledSaarUploadRefusal
  );
  // Chosen for Disable User, then the change was switched to Modify Privileges.
  assert.equal(
    userRecordSubmitSaarRefusal({
      user: {...disabledUser, disabled: false},
      statusChange: false,
      updatedSaar: {filename: disabledName}
    }),
    disabledSaarUploadRefusal
  );
  assert.equal(
    userRecordSubmitSaarRefusal({
      user: {...disabledUser, disabled: false},
      statusChange: true,
      updatedSaar: {filename: disabledName}
    }),
    undefined
  );
});

test('a SAAR form that names someone else is reported; spacing, case, and blanks are not differences', () => {
  assert.deepEqual(
    userRecordSaarDifferences(record, {identity: {last: 'Roe', first: 'Jane'}, email: 'JANE.DOE@example.test'}),
    ['Name on the SAAR: Roe, Jane (record: Doe, Jane)']
  );
  assert.deepEqual(
    userRecordSaarDifferences(record, {identity: {last: 'Doe', first: 'Jane'}, email: 'other@example.test'}),
    ['Official Email on the SAAR: other@example.test (record: jane.doe@example.test)']
  );
  assert.deepEqual(
    userRecordSaarDifferences(
      {...record, last: 'Doe-Smith'},
      {identity: {last: 'DOE SMITH', first: 'jane'}, email: ''}
    ),
    []
  );
  assert.deepEqual(userRecordSaarDifferences({...record, email: ''}, {email: 'other@example.test'}), []);
  assert.equal(
    userRecordSaarDifferenceNote(['Official Email on the SAAR: other@example.test (record: jane.doe@example.test)']),
    'SAAR differs from the record, confirmed by the operator: Official Email on the SAAR: other@example.test (record: jane.doe@example.test)'
  );
  assert.equal(userRecordSaarDifferenceNote([]), '');
});

test('Re-enable with a SAAR needs a SAAR newer than the disable, as Sync does', () => {
  assert.match(
    reenableSaarRefusal(disabledUser, older) ?? '',
    /not newer than the recorded disabled SAAR\. The account remains Disabled\./
  );
  assert.equal(reenableSaarRefusal(disabledUser, active), undefined);
  assert.match(
    userRecordSubmitSaarRefusal({
      user: disabledUser,
      statusChange: true,
      updatedSaar: {filename: 'scan.pdf', storedAs: older}
    }) ?? '',
    /cannot be used to re-enable the user/
  );
  // A row SAAR also satisfies Re-enable, so it gets the same check.
  assert.match(
    userRecordSubmitSaarRefusal({
      user: disabledUser,
      statusChange: true,
      rowSaar: {filename: 'scan.pdf', storedAs: older}
    }) ?? '',
    /cannot be used to re-enable the user/
  );
  assert.equal(
    userRecordSubmitSaarRefusal({
      user: disabledUser,
      statusChange: true,
      updatedSaar: {filename: 'scan.pdf', storedAs: active}
    }),
    undefined
  );
  // Re-enable with no SAAR keeps its documented override path.
  assert.equal(userRecordSubmitSaarRefusal({user: disabledUser, statusChange: true}), undefined);
});

test('the User Record reads a chosen SAAR, confirms a difference, and checks it again at Submit', () => {
  const modal = readSource(new URL('../app/components/UserModal.tsx', import.meta.url), 'utf8');
  assert.match(
    modal,
    /const read=await readSaarFile\(file\),refusal=userRecordSaarRefusal\(file\.name,read,disabling\);/
  );
  assert.match(modal, /if\(refusal\)throw new InputError\(refusal\);/);
  assert.match(modal, /title:'SAAR Differs from the User Record'/);
  assert.match(
    modal,
    /if\(kind==='SAAR'\)\{const note=await checkChosenSaar\(file,false\);if\(note===undefined\)return;/
  );
  assert.match(modal, /note=await checkChosenSaar\(file,disabling\);if\(note===undefined\)return;/);
  assert.match(modal, /const saarRefusal=userRecordSubmitSaarRefusal\(\{user:stored,statusChange,/);
  assert.match(modal, /notify\(saarRefusal,'warning','Check the Selected SAAR'\);return\}/);
  assert.match(modal, /saarNote=\(saar\?saarNotes\.updated:uploads\.SAAR\?saarNotes\.row:''\)\?\?''/);
  // The Submit check runs before the change is confirmed or any file is stored.
  assert.ok(
    modal.indexOf('userRecordSubmitSaarRefusal({') < modal.indexOf("title:statusChange?(user.disabled?'Re-enable User'")
  );
});
