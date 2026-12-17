import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';

// Local first, PR 5: scratch files that only this Windows user needs stay on this computer.
// tests/PortableStorageTests.cs proves the behaviour end to end with ShareTouchProbe and file snapshots.
const storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8');
const scratch = readSource(new URL('../portable-launcher/PortableScratchFiles.cs', import.meta.url), 'utf8');
const policy = readSource(new URL('../portable-launcher/LauncherPolicy.cs', import.meta.url), 'utf8');
const systemStorage = readSource(new URL('../app/system-storage.ts', import.meta.url), 'utf8');
const build = readSource(new URL('../scripts/build-portable.ps1', import.meta.url), 'utf8');
const storageTests = readSource(new URL('../scripts/Test-PortableStorage.ps1', import.meta.url), 'utf8');

test('the Document Renamer queue lives in the protected local copy, never in the system folder', () => {
  assert.doesNotMatch(storage, /RenamerQueueFilename\)/, 'PortableStorage.cs no longer opens the shared queue file');
  assert.doesNotMatch(storage, /public string (Read|Save|Clear)RenamerQueue/);
  const queue = scratch.slice(
    scratch.indexOf('private static string RenamerQueuePath'),
    scratch.indexOf('private string SyncIndexDirectory')
  );
  assert.match(queue, /ReadProtectedLocalJson\(path, "renamer-queue", RenamerQueueLimit\)/);
  assert.match(
    queue,
    /WriteProtectedLocalJson\(RenamerQueuePath\(LocalWorkspaceRoot\(systemId\)\), "renamer-queue", text\)/
  );
  assert.match(queue, /TryDelete\(RenamerQueuePath\(LocalWorkspaceRoot\(systemId\)\)\)/);
  assert.doesNotMatch(queue, /SystemFile\(|[^A-Za-z]Root\(systemId\)|AtomicWrite/);
});

test('the queue requests check only the in-memory Full Access lease, and Read-Only still cannot use them', () => {
  const localOnly = policy.slice(
    policy.indexOf('internal static bool StorageActionWritesOnlyLocalCopy'),
    policy.indexOf('internal static bool StorageActionUsesOperationReceipt')
  );
  assert.equal(localOnly.split('"renamer-queue"').length - 1, 3, 'POST, DELETE and GET');
  const readOnly = policy.slice(
    policy.indexOf('internal static bool ReadOnlyStorageActionAllowed'),
    policy.indexOf('internal static long RequestBodyLimit')
  );
  assert.doesNotMatch(readOnly, /renamer-queue/);
  const save = systemStorage.slice(
    systemStorage.indexOf('export async function saveRenamerQueue'),
    systemStorage.indexOf('export async function commitSyncRuns')
  );
  assert.ok(save.length > 0);
  for (const portable of save.matchAll(/if \(isPortableRoot\(root\)\) \{[\s\S]*?return; \}/g))
    assert.doesNotMatch(portable[0], /requireActiveLease/, 'a portable queue save renews no lease over the network');
  assert.equal(save.split('await requireActiveLease(root);').length - 1, 2, 'the browser-folder path still renews');
});

test('a Full Rescan of the system folder keeps no Sync Index and no retention marker anywhere', () => {
  assert.match(
    scratch,
    /private static string SyncIndexDirectory\(string root\) \{ return Path\.Combine\(root, SystemDirectoryName, SyncIndexDirectoryName\); \}/
  );
  assert.doesNotMatch(scratch + storage, /Full Rescan Sync Index|Full Rescan Markers|RetentionMarkerDirectory/);
  assert.doesNotMatch(storage, /Path\.Combine\(root, SystemDirectoryName, SyncIndexDirectoryName\)/);
  assert.match(storage, /if \(!scanningSharedRoot\) SaveSyncIndex\(root, cleanRuleSet, next, cleanOrganization\);/);
  assert.match(
    storage,
    /allPrevious = scanningSharedRoot \? new Dictionary<string, Dictionary<string, object>>\(StringComparer\.OrdinalIgnoreCase\) : LoadSyncIndex\(root, cleanRuleSet, cleanOrganization\),/
  );
  // Retention on the system folder only happens in a Full Rescan, which always sweeps in full.
  assert.match(storage, /dailyFullSweep = forceFull \|\| !localWorkspace;/);
  assert.match(storage, /if \(!fastDaily && localWorkspace\) \{ Directory\.CreateDirectory\(markerDirectory\);/);
});

test('no change watcher runs on the shared Organizations tree', () => {
  assert.doesNotMatch(storage, /FileSystemWatcher|ChangeHint|threadPriorityOrganization|PrioritizedDirectories/);
  assert.doesNotMatch(storage, /changeHint(Available|NoChanges|Organization)|dirtyHintCount/);
});

test('the new launcher partial is compiled into the release and the test build', () => {
  assert.match(build, /PortableScratchFiles\.cs/);
  assert.match(storageTests, /PortableScratchFiles\.cs/);
});
