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
const request = readSource(new URL('../app/infrastructure/portable-storage-request.ts', import.meta.url), 'utf8');
const saarForm = readSource(new URL('../portable-launcher/PortableSaarForm.cs', import.meta.url), 'utf8');

test("Session Commit sends its queued file moves' audit lines as one batch", () => {
  const moves = page.slice(
    page.indexOf('async function runQueuedEvidenceMoves'),
    page.indexOf('async function publishForShutdown')
  );
  assert.ok(moves.length > 0, 'runQueuedEvidenceMoves must still precede publishForShutdown in app/page.tsx');
  assert.match(moves, /if\(result\.audit\.length\)warnAuditFailure\(await appendAudits\(result\.audit,systemId\)\)/);
  assert.doesNotMatch(moves, /for\(const line of result\.audit\)/, 'one shared audit append per line is gone');
});

test('a storage request reads the Full Access fence once, after queueing', () => {
  assert.equal(
    launcher.split('storage.OwnsLease(').length - 1,
    2,
    'Program.cs checks the fence after queueing and in the batch lease callback, nowhere else'
  );
  assert.ok(
    launcher.indexOf('!storage.HoldsLease(systemId, leaseSession)') <
      launcher.indexOf('!storage.OwnsLease(systemId, leaseSession, LauncherPolicy.LeaseFenceReuse(action, parts[0]))'),
    'the in-memory lease check comes before the queue, the fenced check after it'
  );
  const holds = shareTouch.slice(
    shareTouch.indexOf('public bool HoldsLease'),
    shareTouch.indexOf('private bool LeaseFenceCurrent')
  );
  assert.doesNotMatch(holds, /LeaseFence|File\.|Root\(/, 'the pre-queue check reads nothing from the system folder');
});

test('only requests that write nothing but the local copy may reuse a recent fence check', () => {
  assert.match(policy, /LocalOnlyFenceReuse = TimeSpan\.FromSeconds\(60\)/);
  const localOnly = policy.slice(
    policy.indexOf('internal static bool StorageActionWritesOnlyLocalCopy'),
    policy.indexOf('internal static bool StorageActionUsesOperationReceipt')
  );
  const actions = [...localOnly.matchAll(/String\.Equals\(action, "([a-z-]+)"/g)].map(match => match[1]);
  assert.deepEqual(actions, [
    'state-commit',
    'workspace-status',
    'sync-job',
    'last-results',
    'organizations',
    'sync-job',
    'last-results'
  ]);
  assert.match(
    storage,
    /public bool OwnsLease\(string systemId, string sessionId\) \{ return OwnsLease\(systemId, sessionId, TimeSpan\.Zero\);/
  );
  assert.match(shareTouch, /held\.FenceCheckedTimestamp = matches \? now : 0;/, 'a failed fence check ends reuse');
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
