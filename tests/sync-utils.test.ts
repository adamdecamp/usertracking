import test from 'node:test';
import assert from 'node:assert/strict';
import {
  createSyncIndex,
  isSyncCancellation,
  readSyncIndex,
  syncIndexEntryMatches,
  syncIndexKey,
  throwIfSyncCancelled,
  unpackPortableScan,
  type SyncIndexEntry
} from '../app/sync-utils.ts';
import {elementAt} from './support/defined.ts';

test('allows an active Sync and throws a recognizable cancellation after Stop Sync', () => {
  const controller = new AbortController();
  assert.doesNotThrow(() => throwIfSyncCancelled(controller.signal));
  controller.abort();
  assert.throws(
    () => throwIfSyncCancelled(controller.signal),
    error => isSyncCancellation(error)
  );
});

test('reuses a validated Sync entry only when its path, name, size, and modification time are unchanged', () => {
  const cached: SyncIndexEntry = {
    path: 'User Evidence/GOV/Shaw_Vivian/file.pdf.zip',
    name: 'file.pdf.zip',
    size: 2048,
    lastModifiedUnixMs: 1787770000123,
    accepted: true,
    error: ''
  };
  assert.equal(syncIndexKey(cached.path), 'user evidence/gov/shaw_vivian/file.pdf.zip');
  assert.equal(syncIndexEntryMatches(cached, {...cached}), true);
  assert.equal(syncIndexEntryMatches(cached, {...cached, size: 2049}), false);
  assert.equal(syncIndexEntryMatches(cached, {...cached, lastModifiedUnixMs: cached.lastModifiedUnixMs + 1}), false);
  assert.equal(syncIndexEntryMatches(cached, {...cached, path: 'User Evidence/GOV/Other/file.pdf.zip'}), false);
});

test('accepts only a bounded Sync index for the active rule set', () => {
  const entry: SyncIndexEntry = {
      path: 'User Evidence/GOV/Shaw_Vivian/file.pdf.zip',
      name: 'file.pdf.zip',
      size: 2048,
      lastModifiedUnixMs: 1787770000123,
      accepted: true,
      error: '',
      encryptedPdf: true
    },
    index = createSyncIndex('rules-1', [entry], '2026-08-27T00:00:00.000Z');
  assert.deepEqual(readSyncIndex(index, 'rules-1')?.files, [entry]);
  assert.equal(readSyncIndex(index, 'rules-2'), undefined);
  assert.equal(readSyncIndex({...index, version: 2}, 'rules-1'), undefined);
  assert.equal(readSyncIndex({...index, files: [{...entry, size: -1}]}, 'rules-1'), undefined);
  assert.equal(readSyncIndex({...index, files: [{...entry, encryptedPdf: 'yes'}]}, 'rules-1'), undefined);
});

test('accepts both legacy and journaled portable scan responses', () => {
  const item = {
    name: 'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf',
    path: 'Organizations/LM/DoD Cyber Cert/file.pdf'
  };
  assert.deepEqual(unpackPortableScan([item]), {items: [item]});
  assert.deepEqual(unpackPortableScan({runId: 'run-123', resumedFiles: 7, items: [item]}), {
    runId: 'run-123',
    resumedFiles: 7,
    items: [item]
  });
  assert.throws(() => unpackPortableScan({runId: 'run-123'}), /invalid structure/i);
});

test('a long rejection message does not make the saved Sync index unreadable', () => {
  const reason = `Example_Avery_(GOV)_${'Long_Descriptive_Name_'.repeat(8)}User_Agreement_08JAN2026.pdf is not digitally signed. This information system requires User Agreement evidence to carry a digital signature. Ask the user for a digitally signed copy.`;
  assert.ok(reason.length > 300 && reason.length <= 500, 'Sync keeps error text up to 500 characters');
  const files = [
    {path: 'Organizations/GOV/a.pdf', name: 'a.pdf', size: 10, lastModifiedUnixMs: 1, accepted: false, error: reason},
    {path: 'Organizations/GOV/b.pdf', name: 'b.pdf', size: 10, lastModifiedUnixMs: 1, accepted: true, error: ''}
  ];
  const saved = JSON.parse(JSON.stringify(createSyncIndex('rules-1', files)));
  const read = readSyncIndex(saved, 'rules-1');
  assert.ok(read, 'the index is still read, so unchanged files are not revalidated');
  assert.equal(read.files.length, 2);
  assert.equal(elementAt(read.files, 0).error, reason.slice(0, 300));
  assert.equal(elementAt(files, 0).error, reason, 'the entries Sync is still using keep the whole message');
});
