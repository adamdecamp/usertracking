import assert from 'node:assert/strict';
import test from 'node:test';
import {
  falseEmailHistoryNote,
  falseEmailNoteText,
  falseEmailNoteWithDescriptionText
} from '../app/application/change-history-notes.ts';
import type {ChangeRecord} from '../app/domain/tracker-models.ts';
import {readSource} from './support/read-source.ts';

// Versions before 1.9.7 wrote "added missing Official Email" on saves that stored no email. The stored entries and
// audit lines stay as written; the User Record shows a note beside the ones known to be false.

const modal = readSource(new URL('../app/components/UserModal.tsx', import.meta.url), 'utf8');
const canned = 'Official Email added to a record where the SAAR parser did not recover it.';

function change(timestamp: string, action: string, description = 'Evidence updated'): ChangeRecord {
  return {timestamp, actor: 'Doe_Jane', action, description, rolesBefore: [], rolesAfter: [], files: []};
}

test('an email claim on a record that still has no Official Email is noted as false', () => {
  const changes = [change('2026-09-15T12:00:00Z', 'added missing Official Email; updated SAAR')];
  assert.equal(falseEmailHistoryNote('', changes, 0), falseEmailNoteText);
  assert.equal(falseEmailHistoryNote('   ', changes, 0), falseEmailNoteText);
});

test('the canned description is also called out when it was written with the false claim', () => {
  const changes = [change('2026-11-01T12:00:00Z', 'added missing Official Email', canned)];
  assert.equal(falseEmailHistoryNote('doe_jane@example.test', changes, 0), falseEmailNoteWithDescriptionText);
  assert.match(falseEmailNoteWithDescriptionText, /description above is also in error/);
});

test('a later Edit User Information that saved the email onto a blank record proves the earlier claim false', () => {
  const changes = [
    change('2026-09-15T12:00:00Z', 'added missing Official Email'),
    change('2026-09-16T12:00:00Z', 'updated SAAR'),
    change('2026-09-20T12:00:00Z', 'Edit User Information', 'Official Email blank to doe_jane@example.test')
  ];
  assert.equal(falseEmailHistoryNote('doe_jane@example.test', changes, 0), falseEmailNoteText);
});

test('an Edit User Information entry before the claim does not count as a later save', () => {
  const changes = [
    change('2026-09-10T12:00:00Z', 'Edit User Information', 'Official Email blank to doe_jane@example.test'),
    change('2026-09-15T12:00:00Z', 'added missing Official Email')
  ];
  assert.equal(falseEmailHistoryNote('doe_jane@example.test', changes, 1), null);
});

test('an entry written on or after local 2026-09-28 is false even when the record now has an email', () => {
  for (const at of [new Date(2026, 8, 28), new Date(2026, 8, 28, 1, 0)]) {
    const changes = [change(at.toISOString(), 'added missing Official Email; disabled user')];
    assert.equal(falseEmailHistoryNote('doe_jane@example.test', changes, 0), falseEmailNoteText);
  }
});

test('an entry late on local 2026-09-27 is not caught by the date rule', () => {
  const changes = [change(new Date(2026, 8, 27, 21, 0).toISOString(), 'added missing Official Email; disabled user')];
  assert.equal(falseEmailHistoryNote('doe_jane@example.test', changes, 0), null);
});

test('an older entry on a record that now has an email cannot be told apart from a real one and gets no note', () => {
  const changes = [change('2026-09-15T12:00:00Z', 'added missing Official Email', canned)];
  assert.equal(falseEmailHistoryNote('doe_jane@example.test', changes, 0), null);
});

test('entries without the exact email clause get no note', () => {
  const changes = [
    change('2026-11-01T12:00:00Z', 'disabled user; updated SAAR'),
    change('2026-11-02T12:00:00Z', 'Edit User Information', 'Official Email blank to doe_jane@example.test'),
    change('2026-11-03T12:00:00Z', 'added missing Official Email address')
  ];
  for (const index of [0, 1, 2]) assert.equal(falseEmailHistoryNote('', changes, index), null);
  assert.equal(falseEmailHistoryNote('', changes, 9), null);
});

test('the User Record history shows the note, worked out over the full history before keeping the last 5', () => {
  assert.ok(modal.includes("import {falseEmailHistoryNote} from '../application/change-history-notes';"));
  assert.ok(
    modal.includes(
      'recentAdministrativeChanges=(draft.changes??[]).map((change,index,all)=>({change,note:falseEmailHistoryNote(user.email,all,index)})).filter(({change})=>!isComplianceNotificationChange(change)).slice(-5).reverse()'
    )
  );
  assert.ok(modal.includes('recentAdministrativeChanges.map(({change,note},index)=>'));
  assert.ok(modal.includes('{change.description}{note&&<><br/><em>{note}</em></>}'));
});
