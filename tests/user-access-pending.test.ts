import assert from 'node:assert/strict';
import test from 'node:test';
import {privilegedTypeTextFor, withAccessOf} from '../app/application/user-access-pending.ts';
import type {UserRecord} from '../app/domain/tracker-models.ts';
import {readSource} from './support/read-source.ts';

// In the User Record window a privilege change (roles and Privileged User Types under Modify Privileges) stays
// pending until Submit stores it with its confirmation. Record Exception, Revoke, recording a training date and
// preparing an Outlook draft store the record with the access fields as stored; saving the user information or any
// of those keeps the pending change in the form; clearing Modify Privileges discards it.

const stored: UserRecord = {
  id: 'u1',
  systemId: 's1',
  organization: 'GOV',
  affiliatedOrganizations: [],
  last: 'Example',
  first: 'Avery',
  middle: '',
  email: 'avery@example.test',
  disabled: false,
  roles: ['General'],
  privilegedUsernames: [],
  privilegedTypes: [],
  artifacts: [],
  extractionProvenance: {
    identity: {source: 'Filename', detail: 'Name from the SAAR filename.', verifiedAtUtc: '2026-12-01T00:00:00Z'},
    accountType: {source: 'Filename', detail: 'General from the SAAR filename.', verifiedAtUtc: '2026-12-01T00:00:00Z'}
  }
};
const pending: UserRecord = {
  ...stored,
  last: 'Example-Lee',
  roles: ['Privileged'],
  privilegedTypes: ['DTA'],
  privilegedUsernames: ['avery_dta'],
  extractionProvenance: {
    ...stored.extractionProvenance,
    accountType: {
      source: 'Operator',
      detail: 'Privileged User Type edited by the operator.',
      verifiedAtUtc: '2026-12-02T00:00:00Z'
    }
  }
};

test('a record takes only the access fields of another', () => {
  const saved = withAccessOf(pending, stored);
  assert.equal(saved.last, 'Example-Lee', 'other edits are kept');
  assert.deepEqual(saved.roles, ['General']);
  assert.deepEqual(saved.privilegedTypes, []);
  assert.deepEqual(saved.privilegedUsernames, []);
  assert.deepEqual(saved.extractionProvenance?.accountType, stored.extractionProvenance?.accountType);
  assert.deepEqual(saved.extractionProvenance?.identity, stored.extractionProvenance?.identity);
  const form = withAccessOf(saved, pending);
  assert.deepEqual(form.roles, ['Privileged'], 'the form keeps the pending change on top of the saved record');
  assert.deepEqual(form.privilegedTypes, ['DTA']);
  assert.equal(form.extractionProvenance?.accountType?.source, 'Operator');
  const noAccountType = withAccessOf(pending, {...stored, extractionProvenance: undefined});
  assert.equal(noAccountType.extractionProvenance?.accountType, undefined);
  assert.ok(noAccountType.extractionProvenance?.identity, 'other provenance is kept');
  assert.equal(
    withAccessOf({...pending, extractionProvenance: undefined}, {...stored, extractionProvenance: undefined})
      .extractionProvenance,
    undefined
  );
  assert.equal(privilegedTypeTextFor({privilegedTypes: ['SA', '_DTA']}), '_SA, _DTA');
});

test('the User Record window stores a privilege change only through Submit', () => {
  const modal = readSource(new URL('../app/components/UserModal.tsx', import.meta.url), 'utf8');
  assert.match(modal, /\[stored,setStored\]=useState\(user\)/);
  assert.equal(
    modal.match(/committedRecordWithExceptions\(withAccessOf\(draft,stored\),exceptions\)/g)?.length,
    2,
    'Record Exception and Revoke store the roles as stored'
  );
  assert.doesNotMatch(modal, /committedRecordWithExceptions\(draft,/);
  assert.match(modal, /recorded=\{\.\.\.withAccessOf\(draft,stored\),trainingCompletions\}/, 'a training date too');
  assert.match(
    modal,
    /\.\.\.\(modify\?draft:withAccessOf\(draft,stored\)\),email:draft\.email\.trim\(\)/,
    'Submit without Modify Privileges'
  );
  for (const saved of ['updated', 'result\\.user'])
    assert.match(
      modal,
      new RegExp(`setStored\\(${saved}\\);setDraft\\(current=>withAccessOf\\(${saved},current\\)\\)`),
      `after a save the form keeps its pending access fields (${saved})`
    );
  assert.equal(modal.match(/setStored\(updated\);setDraft\(current=>withAccessOf\(updated,current\)\)/g)?.length, 4);
  assert.doesNotMatch(modal, /setDraft\(result\.user\)/);
  assert.match(
    modal,
    /\}else\{\/\/ Clearing Modify Privileges discards the access changes made under it\.\s*setDraft\(current=>withAccessOf\(current,stored\)\);setPrivilegedTypeText\(privilegedTypeTextFor\(stored\)\)\}/
  );
});
