import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import {readdirSync, readFileSync} from 'node:fs';
import {join} from 'node:path';
import {fileURLToPath} from 'node:url';
import test from 'node:test';

// Background Commit, BG-2: the worker that runs a saved Commit job through S1 (lease), S3 (publish) and S5 (finish).
// It is not wired into the launcher routes, the page or the tray yet. tests/PortableStorageTests.cs
// (RunCommitJobRetrySchedule and the tests after it) proves the hand-off, the resume at each journal phase, the lost
// lease, the moved fence, the pauses and the terminal outcomes.
const worker = readSource(new URL('../portable-launcher/PortableCommitJobWorker.cs', import.meta.url), 'utf8');
const lease = readSource(new URL('../portable-launcher/PortableCommitJobLease.cs', import.meta.url), 'utf8');
const queue = readSource(new URL('../portable-launcher/PortableStorageQueue.cs', import.meta.url), 'utf8');
const storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8');
const program = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');
const build = readSource(new URL('../scripts/build-portable.ps1', import.meta.url), 'utf8');
const storageTests = readSource(new URL('../scripts/Test-PortableStorage.ps1', import.meta.url), 'utf8');
const launcherTests = readSource(new URL('./PortableStorageTests.cs', import.meta.url), 'utf8');

function appSources(directory: string): string[] {
  return readdirSync(directory, {withFileTypes: true}).flatMap(entry => {
    const path = join(directory, entry.name);
    if (entry.isDirectory()) return appSources(path);
    return /\.(ts|tsx)$/.test(entry.name) ? [readFileSync(path, 'utf8')] : [];
  });
}

test('the worker is not wired into the launcher routes, the page or the tray yet', () => {
  assert.doesNotMatch(program, /CommitJob|commit-start|commit-status/);
  assert.doesNotMatch(storage, /CommitJob/);
  for (const source of appSources(fileURLToPath(new URL('../app', import.meta.url)))) {
    assert.doesNotMatch(source, /commit-start|commit-status|commit-job/);
  }
});

test('every lease check inside the background publish is OwnsLease, the real fence read', () => {
  assert.match(worker, /PublishWorkspace\(systemId, job\.Envelope, \(\) => OwnsLease\(systemId, job\.JobId\)\)/);
  for (const source of [worker, lease]) assert.doesNotMatch(source, /HoldsLease|LeaseCheckReadsFence/);
  const publish = storage.slice(
    storage.indexOf('internal string PublishWorkspace(string systemId, byte[] bytes, Func<bool> leaseHeld)'),
    storage.indexOf('private PublicationEvidence PreparePublicationDestination')
  );
  assert.match(
    storage,
    /public string PublishWorkspace\(string systemId, byte\[\] bytes\) \{ return PublishWorkspace\(systemId, bytes, null\); \}/
  );
  assert.match(
    publish,
    /foreach \(PublicationEvidence item in staged\) \{ requireLease\(\);\s*try \{ TransferPublicationEvidence/
  );
  assert.match(
    publish,
    /requireLease\(\);\s*var commitFileWarnings[^]*?SaveSharedSystemState\(systemId, bytes, commitFileWarnings\)/
  );
  assert.match(publish, /throw new PublicationLeaseLostException\(\)/);
});

test('the background publish takes the per-system slot the HTTP workspace-publish takes', () => {
  assert.match(queue, /Dictionary<string, SemaphoreSlim> storageOperations/);
  assert.match(
    program,
    /private SemaphoreSlim StorageQueue\(string systemId\) \{ return storage\.StorageQueue\(systemId\); \}/
  );
  assert.match(
    program,
    /SemaphoreSlim systemStorageOperations = serializedStorage \? StorageQueue\(systemId\) : null;/
  );
  assert.match(worker, /SemaphoreSlim slot = StorageQueue\(systemId\);/);
});

test('the hand-off re-keys the held lease under the lease lock without closing its handle', () => {
  const handOff = lease.slice(
    lease.indexOf('internal bool HandOffLeaseToCommitJob'),
    lease.indexOf('private CommitJobLeaseState EnsureCommitJobLease')
  );
  assert.match(handOff, /lock \(LeaseLock\(systemId\)\)/);
  assert.match(handOff, /LeaseFenceCurrent\(systemId, held\)/);
  assert.match(handOff, /held\.SessionId = job\.JobId;/);
  assert.match(handOff, /InitializeLeaseFence\(systemId, held\);/);
  assert.doesNotMatch(handOff, /DisposeLease|ReleaseLease|AcquireLease|Stream\.Dispose/);
});

test('the publication result is saved before the finish step, and the job file is deleted last', () => {
  assert.match(worker, /job\.ManifestCommitted = true;[^]*?SaveCommitJob\(job\);[^]*?slot\.Release\(\);/);
  assert.match(worker, /S3Result = new CommitJobS3Result[^]*?BoundCommitJobWarnings\(/);
  const finish = worker.slice(
    worker.indexOf('private void FinishCommitJob'),
    worker.indexOf('private CommitJobRunResult CommitJobFailure')
  );
  assert.match(
    finish,
    /ReleaseLease\(job\.SystemId, job\.JobId\);[^]*FinalizePendingBackups\(\);[^]*DeleteCommitJob\(job\.SystemId\); \}/
  );
  assert.match(worker, /if \(!job\.ManifestCommitted\) \{/);
});

test('failures follow the retry table', () => {
  assert.match(
    worker,
    /TimeSpan\.FromSeconds\(30\), TimeSpan\.FromMinutes\(1\), TimeSpan\.FromMinutes\(2\), TimeSpan\.FromMinutes\(5\), TimeSpan\.FromMinutes\(10\), TimeSpan\.FromMinutes\(15\)/
  );
  assert.match(worker, /CommitJobDiskFullDelay = TimeSpan\.FromMinutes\(15\)/);
  assert.match(worker, /IsPublicationBaseMoved\(error\)\)\s*return EndCommitJob\(job, "needs-reconciliation"/);
  assert.match(worker, /return EndCommitJob\(job, "failed", CommitJobRunOutcome\.Failed, message\);/);
  assert.match(
    worker,
    /CommitJobLoadStatus\.Unreadable\)\s*return CommitJobRun\(CommitJobRunOutcome\.Unreadable, null, load\.Reason\);/
  );
});

test('the new launcher partials are compiled into the release and the test build, and tested', () => {
  for (const file of ['PortableCommitJobLease.cs', 'PortableCommitJobWorker.cs', 'PortableStorageQueue.cs']) {
    assert.ok(build.includes(file), file);
    assert.ok(storageTests.includes(file), file);
  }
  for (const name of [
    'RunCommitJobRetrySchedule()',
    'RunCommitJobHandOff(Path.GetDirectoryName(root))',
    'RunCommitJobResumeEachPhase(Path.GetDirectoryName(root))',
    'RunCommitJobLeaseLostMidCopy(Path.GetDirectoryName(root))',
    'RunCommitJobFenceMovedWhilePaused(Path.GetDirectoryName(root))',
    'RunCommitJobPausesAndResumes(Path.GetDirectoryName(root))',
    'RunCommitJobKeepsStoredResult(Path.GetDirectoryName(root))',
    'RunCommitJobTerminalOutcomes(Path.GetDirectoryName(root))'
  ]) {
    assert.ok(launcherTests.includes(name + ';'), name);
  }
});
