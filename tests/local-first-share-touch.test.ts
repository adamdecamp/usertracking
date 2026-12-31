import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';

// Local first, system folder at Commit: the request path and Session Commit keep their system-folder
// operations to the ones that matter. tests/PortableStorageTests.cs counts the operations themselves.
const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
const launcher = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');
const policy = readSource(new URL('../portable-launcher/LauncherPolicy.cs', import.meta.url), 'utf8');
const storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8');
const shareTouch = readSource(new URL('../portable-launcher/PortableShareTouch.cs', import.meta.url), 'utf8');
const fencing = readSource(new URL('../portable-launcher/PortableLeaseFencing.cs', import.meta.url), 'utf8');
const markerLease = readSource(
  new URL('../portable-launcher/PortableCommitJobMarkerLease.cs', import.meta.url),
  'utf8'
);
const request = readSource(new URL('../app/infrastructure/portable-storage-request.ts', import.meta.url), 'utf8');
const saarForm = readSource(new URL('../portable-launcher/PortableSaarForm.cs', import.meta.url), 'utf8');

test("Session Commit sends its queued file moves' audit lines as one batch", () => {
  // The queued moves run in commit-preparation.ts, called for publishSystemWorkspace by recordQueuedMoves with one
  // batched audit callback.
  const preparation = readSource(new URL('../app/application/commit-preparation.ts', import.meta.url), 'utf8'),
    publish = page.slice(page.indexOf('const recordQueuedMoves=('), page.indexOf('async function publishRecords'));
  assert.ok(
    page.indexOf('const recordQueuedMoves=(') >= 0 && publish.includes('async function publishSystemWorkspace'),
    'recordQueuedMoves and publishSystemWorkspace must still precede publishRecords in app/page.tsx'
  );
  assert.match(
    publish,
    /\{const queued=await afterStartChecks\(h,sessionId,\(\)=>recordQueuedMoves\(h,systemId,nextSystems,nextUsers,/
  );
  assert.match(
    publish,
    /audit:async\(lines,movedAtOnce\)=>warnAuditFailure\(await appendAudits\(lines,systemId,movedAtOnce\)\)/
  );
  assert.match(preparation, /if\(result\.audit\.length\)await input\.audit\(result\.audit,result\.movedAtOnce\);/);
  assert.doesNotMatch(
    preparation + publish,
    /for\(const line of result\.audit\)/,
    'one shared audit append per line is gone'
  );
});

const postQueueCheck =
  '!(LauncherPolicy.LeaseCheckReadsFence(action, parts[0]) ? storage.OwnsLease(systemId, leaseSession) : storage.HoldsLease(systemId, leaseSession))';

test('a storage request reads the Full Access fence at most once, after queueing', () => {
  assert.equal(
    launcher.split('storage.OwnsLease(').length - 1,
    2,
    'Program.cs checks the fence after queueing and in the batch lease callback, nowhere else'
  );
  assert.ok(
    launcher.indexOf('!storage.HoldsLease(systemId, leaseSession)') < launcher.indexOf(postQueueCheck),
    'the in-memory lease check comes before the queue, the fenced check after it'
  );
  const holds = shareTouch.slice(shareTouch.indexOf('public bool HoldsLease'));
  assert.doesNotMatch(holds, /LeaseFence|File\.|Root\(/, 'the in-memory check reads nothing from the system folder');
});

test('requests that write nothing but the local copy make no fence check at all', () => {
  assert.doesNotMatch(policy, /FenceReuse|FromSeconds\(60\)/, 'the 60-second reuse window is gone');
  assert.doesNotMatch(fencing + shareTouch + storage, /FenceCheckedTimestamp/);
  assert.match(
    policy,
    /internal static bool LeaseCheckReadsFence\(string action, string method\) \{ return !StorageActionWritesOnlyLocalCopy\(action, method\);/
  );
  const localOnly = policy.slice(
    policy.indexOf('internal static bool StorageActionWritesOnlyLocalCopy'),
    policy.indexOf('internal static bool StorageActionUsesOperationReceipt')
  );
  const actions = [...localOnly.matchAll(/String\.Equals\(action, "([a-z-]+)"/g)].map(match => match[1]);
  assert.deepEqual(actions, [
    'state-commit',
    'evidence',
    'evidence-pdf',
    'workspace-status',
    'sync-job',
    'last-results',
    'organizations',
    'renamer-queue',
    'report',
    'saar-copy',
    'new-saar-open',
    'new-saar-handle',
    'new-saar-restore',
    'new-saar-move',
    'share-move-review',
    'sync-job',
    'last-results',
    'renamer-queue',
    'renamer-queue',
    'new-saar-list',
    'new-saar-file',
    'share-move-review'
  ]);
  assert.equal(storage.split('public bool OwnsLease(').length - 1, 1, 'one OwnsLease, and it always reads the fence');
  const owns = storage.slice(storage.indexOf('public bool OwnsLease('), storage.indexOf('public void ReleaseLease('));
  assert.match(owns, /&& LeaseFenceCurrent\(systemId, held\);/);
});

test('the background Full Access check runs every two minutes off the request path and never calls a failed read or a missing fence lost', () => {
  assert.match(fencing, /DefaultFullAccessWatchInterval = TimeSpan\.FromMinutes\(2\);/);
  const pass = fencing.slice(
    fencing.indexOf('internal void CheckFullAccessNow()'),
    fencing.indexOf('private void RecordFullAccessWatch')
  );
  assert.ok(pass.length > 0);
  assert.doesNotMatch(pass, /RootLock|LeaseLock|StorageQueue/, 'the background pass takes no storage lock');
  assert.match(pass, /ReadLeaseFence\(lease\.Key, lease\.Value, false, out reason\)/);
  const read = fencing.slice(
    fencing.indexOf('private LeaseFenceState ReadLeaseFence'),
    fencing.indexOf('internal static readonly TimeSpan DefaultFullAccessWatchInterval')
  );
  assert.equal(read.split('return LeaseFenceState.Lost;').length - 1, 2, 'lock closed or taken over');
  assert.match(
    read,
    /reason = Directory\.Exists\(Path\.GetDirectoryName\(path\)\) \? "fence-missing" : "unreachable";\s*return LeaseFenceState\.Unknown;/,
    'a missing fence is unknown, not lost: File.Exists is also false after a transient share error'
  );
  assert.equal(read.split('reason = "unreadable";return LeaseFenceState.Unknown;').length - 1, 2);
  const record = fencing.slice(
    fencing.indexOf('private void RecordFullAccessWatch'),
    fencing.indexOf('public string RenewLeaseJson')
  );
  assert.match(
    record,
    /if \(\s*readStart < watch\.CheckedTick\s*\|\| \(readStart == watch\.CheckedTick && state == LeaseFenceState\.Current && watch\.State == "lost"\)\s*\)\s*return;/,
    'a result whose read started earlier never replaces a newer one'
  );
  assert.equal(fencing.split('long readStart = System.Diagnostics.Stopwatch.GetTimestamp();').length - 1, 2);
  const refresh = storage.slice(
    storage.indexOf('private bool RefreshLease('),
    storage.indexOf('private void WriteLeaseMetadata(')
  );
  assert.match(refresh, /if \(!LeaseFenceCurrent\(systemId, held\)\)/, 'a refresh records its fence read');
  // AcquireLease registers the lease in PortableCommitJobMarkerLease.cs (BG-5).
  assert.match(markerLease, /heldLeases\[systemId\] = held;StartFullAccessWatch\(\);/);
  assert.match(launcher, /response = storage\.RenewLeaseJson\(systemId, QueryValue\(target, "session"\)\);/);
});

test('reading the fence or a DD 2875 form never creates folders on the system folder', () => {
  assert.match(fencing, /return SystemFilePath\(Root\(systemId\), "exclusive-editor-fence\.json"\)/);
  const formPath = saarForm.slice(
    saarForm.indexOf('private string SaarFormPath'),
    saarForm.indexOf('public string SaarFormSetting')
  );
  assert.doesNotMatch(formPath, /CreateDirectory/);
  const helpers = storage.slice(
    storage.indexOf('private static string SupportDirectory('),
    storage.indexOf('private static void MigrateSupportDirectories')
  );
  assert.equal(
    helpers.split('EnsureDirectory(').length - 1,
    2,
    'SupportDirectory and SystemFile reuse recently ensured folders'
  );
  assert.doesNotMatch(helpers, /Directory\.CreateDirectory/);
});

test('a stale or superseded Full Access lease is refused with wording that is true without a wait', () => {
  assert.doesNotMatch(launcher, /lease was released while this operation was waiting to begin/);
  assert.equal(
    launcher.split('"The exclusive Full Access lease is missing or is owned by another session."').length - 1,
    2,
    'the pre-queue and post-queue refusals use the same neutral wording'
  );
  assert.match(request, /\/exclusive Full Access lease\/i\.test\(message\)/, 'the client still recognizes the refusal');
});

test('a records save into an uninitialized local copy only checks the shared manifest', () => {
  assert.match(storage, /if \(File\.Exists\(SystemFilePath\(Root\(systemId\), ManifestFilename\)\)\)/);
  assert.doesNotMatch(storage, /string sharedManifest = SystemFile\(Root\(systemId\), ManifestFilename\);/);
});
