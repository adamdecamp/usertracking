import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';

import {auditContinuationPrefix, auditEntryLimit, auditEntryParts} from '../app/application/audit-entry.ts';
import {elementAt} from './support/defined.ts';

const rejoin = (parts: string[]) =>
  parts.map((part, index) => (index ? part.slice(auditContinuationPrefix.length) : part)).join(' ');
const words = (text: string) => text.split(/\s+/).filter(Boolean);

test('keeps a short audit entry as one entry and removes line breaks', () => {
  assert.deepEqual(auditEntryParts('  APPROVE EXCEPTION: Doe, Jane\r\nReason: travel\u0007  '), [
    'APPROVE EXCEPTION: Doe, Jane  Reason: travel'
  ]);
  assert.deepEqual(auditEntryParts('   '), []);
  assert.deepEqual(auditEntryParts('x'.repeat(auditEntryLimit)), ['x'.repeat(auditEntryLimit)]);
});

test('the launcher knows the continued parts of a long entry by the same start', () => {
  assert.ok(
    readSource('portable-launcher/PortableWaitingAuditShown.cs', 'utf8').includes(
      `AuditContinuationPrefix = "${auditContinuationPrefix}";`
    )
  );
});

test('splits a long audit entry into continued entries without losing text', () => {
  const changes = Array.from(
    {length: 40},
    (_, index) => `Setting ${index + 1} changed from "old value ${index}" to "new value ${index}"`
  );
  const action = `EDIT SYSTEM: Example System (ex-001): ${changes.join('; ')}`;
  const parts = auditEntryParts(action);
  assert.ok(parts.length > 1);
  assert.ok(parts.every(part => part.length <= auditEntryLimit));
  assert.ok(parts.slice(1).every(part => part.startsWith(auditContinuationPrefix)));
  assert.ok(!elementAt(parts, 0).startsWith(auditContinuationPrefix));
  assert.deepEqual(words(rejoin(parts)), words(action));
  // Parts end after a "; " separator where one is near, so a single change is not split across entries.
  assert.ok(parts.slice(0, -1).every(part => part.endsWith(';')));
});

test('splits text with no spaces at the limit', () => {
  const action = 'A'.repeat(auditEntryLimit * 2 + 10);
  const parts = auditEntryParts(action);
  assert.equal(parts.length, 3);
  assert.ok(parts.every(part => part.length <= auditEntryLimit));
  assert.equal(rejoin(parts).replace(/ /g, ''), action);
});

test('caps a runaway entry at twenty parts and marks it shortened', () => {
  const parts = auditEntryParts('word '.repeat(10_000));
  assert.equal(parts.length, 20);
  assert.ok(parts.every(part => part.length <= auditEntryLimit));
  assert.ok(elementAt(parts, 19).endsWith('(entry shortened)'));
});

test('audit writes split long entries instead of cutting them off', () => {
  const source = readSource(new URL('../app/storage-session.ts', import.meta.url), 'utf8');
  assert.match(source, /cleanActions=actions\.flatMap\(action=>auditEntryParts\(withoutPathLengthFile\(action\)\)\)/);
  assert.doesNotMatch(source, /cleanActions=actions\.map\(oneLine\)/);
});
