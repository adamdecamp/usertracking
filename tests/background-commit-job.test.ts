import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';

// Background Commit, BG-1: the job record and its persistence. It is not wired into Commit, routes, the page or the
// tray yet. tests/PortableStorageTests.cs (RunCommitJobRecord) proves the round-trip, restart and unreadable cases.
const job = readSource(new URL('../portable-launcher/PortableCommitJob.cs', import.meta.url), 'utf8');
const storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8');
const program = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');
const build = readSource(new URL('../scripts/build-portable.ps1', import.meta.url), 'utf8');
const storageTests = readSource(new URL('../scripts/Test-PortableStorage.ps1', import.meta.url), 'utf8');
const launcherTests = readSource(new URL('./PortableStorageTests.cs', import.meta.url), 'utf8');

test('the job file is protected for this Windows user and written atomically in the local copy', () => {
  assert.match(job, /CommitJobFilename = "commit-job\.json"/);
  assert.match(job, /Path\.Combine\(LocalWorkspaceRoot\(systemId\), CommitJobFilename\)/);
  assert.match(job, /ProtectedData\.Protect\(clear, CommitJobEntropy\(\), DataProtectionScope\.CurrentUser\)/);
  assert.match(job, /AtomicWrite\(path, encrypted\)/);
});

test('an unreadable job is reported and never deleted or rewritten by a load', () => {
  const load = job.slice(
    job.indexOf('internal CommitJobLoadResult LoadCommitJobAt'),
    job.indexOf('internal void DeleteCommitJob')
  );
  assert.match(load, /CommitJobLoadStatus\.Unreadable/);
  assert.doesNotMatch(load, /File\.Delete|TryDelete|AtomicWrite|File\.Write/);
});

test('the stored request keeps the limits workspace-publish enforces', () => {
  assert.match(job, /envelope\.LongLength > ManifestLimit \* 2/);
  assert.match(job, /Encoding\.UTF8\.GetByteCount\(csv\) > ManifestLimit/);
  assert.match(job, /ValidateDatabaseObject\(ObjectDictionary\(value\["database"\]\)\)/);
});

test('the job is not wired into Commit or the launcher routes yet', () => {
  assert.doesNotMatch(storage, /CommitJob/);
  assert.doesNotMatch(program, /CommitJob|commit-start|commit-status/);
});

test('the new launcher partial is compiled into the release and the test build, and tested', () => {
  assert.match(build, /PortableCommitJob\.cs/);
  assert.match(storageTests, /PortableCommitJob\.cs/);
  assert.match(launcherTests, /RunCommitJobRecord\(Path\.GetDirectoryName\(root\)\);/);
});
