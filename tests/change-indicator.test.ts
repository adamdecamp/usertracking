import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {decodeWorkspaceStatusResponse} from '../app/infrastructure/portable-contracts.ts';
import {readPageSource} from './page-source.ts';

// The page hashes {systems, users, recognitionAliases} with JSON.stringify; the launcher stores a hash of {systems, users}
// from its own serializer. The two never match, so the change indicator showed "Database changes pending" even right
// after a commit. It now uses whether the page's state is saved locally and whether the launcher has unpublished saves.
const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
const hash = 'a'.repeat(64),
  base = {
    noChanges: false,
    stateHash: hash,
    databaseChangePending: true,
    pendingEvidenceCount: 0,
    interruptedRecovery: false,
    evidenceWorkPending: false,
    saved: '2026-11-30T03:15:09Z',
    backup: '2026-11-30T03:15:09Z'
  };

test('the launcher reports whether the local database has saves not yet published', () => {
  assert.match(
    read('../portable-launcher/PortableWorkspaceStatus.cs'),
    /\{ "metadataCurrent", metadataCurrent \}, \{ "dirty", state != null && state\.Dirty \} \}\);/
  );
});

test('the status decoder keeps dirty and metadataCurrent when present, and accepts their absence', () => {
  assert.deepEqual(decodeWorkspaceStatusResponse({...base, dirty: false, metadataCurrent: true}), {
    ...base,
    dirty: false,
    metadataCurrent: true
  });
  assert.deepEqual(decodeWorkspaceStatusResponse(base), base);
  assert.throws(() => decodeWorkspaceStatusResponse({...base, dirty: 'no'}));
});

test('the indicator is clean once the page state is saved and nothing awaits publication', () => {
  assert.match(
    readPageSource(),
    /const databaseChangePending=status\.dirty===undefined\|\|status\.metadataCurrent===undefined\?status\.databaseChangePending:committedStateHashes\.current\.get\(effectiveSelected\)!==stateHash\|\|status\.dirty\|\|!status\.metadataCurrent,recordsClean=!databaseChangePending&&!status\.evidenceWorkPending&&!status\.pendingFileCount,clean=recordsClean&&!status\.moveAuditPending;/
  );
});
