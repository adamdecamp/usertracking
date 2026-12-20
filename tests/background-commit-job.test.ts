import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';

// Background Commit, BG-1: the job record and its persistence. BG-3 wires it to commit-start, behind the switch.
// tests/PortableStorageTests.cs (RunCommitJobRecord and the tests after it) proves the round-trip, restart,
// unreadable, size-bound, denied-access and held-file cases.
const job = readSource(new URL('../portable-launcher/PortableCommitJob.cs', import.meta.url), 'utf8');
const jobFile = readSource(new URL('../portable-launcher/PortableCommitJobFile.cs', import.meta.url), 'utf8');
const storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8');
const program = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');
const build = readSource(new URL('../scripts/build-portable.ps1', import.meta.url), 'utf8');
const storageTests = readSource(new URL('../scripts/Test-PortableStorage.ps1', import.meta.url), 'utf8');
const launcherTests = readSource(new URL('./PortableStorageTests.cs', import.meta.url), 'utf8');

test('the job file is protected for this Windows user and written atomically in the local copy', () => {
  assert.match(job, /CommitJobFilename = "commit-job\.json"/);
  assert.match(jobFile, /Path\.Combine\(LocalWorkspaceRoot\(systemId\), CommitJobFilename\)/);
  assert.match(jobFile, /ProtectedData\.Protect\(clear, CommitJobEntropy\(\), DataProtectionScope\.CurrentUser\)/);
  assert.match(jobFile, /ReplaceCommitJobFile\(path, encrypted\)/);
});

test('the job file is only swapped in with File.Replace or File.Move, never copied over', () => {
  const replace = jobFile.slice(jobFile.indexOf('private static void ReplaceCommitJobFile'));
  assert.match(replace, /File\.Replace\(temporary, path, null, true\)/);
  assert.match(replace, /File\.Move\(temporary, path\)/);
  assert.doesNotMatch(replace, /File\.Copy|AtomicWrite|VerifiedCopyReplace/);
});

test('an unreadable job is reported and never deleted or rewritten by a load', () => {
  const load = jobFile.slice(
    jobFile.indexOf('internal CommitJobLoadResult LoadCommitJobAt'),
    jobFile.indexOf('internal void DeleteCommitJob')
  );
  assert.match(load, /CommitJobLoadStatus\.Unreadable/);
  assert.doesNotMatch(load, /File\.Exists|File\.Delete|TryDelete|AtomicWrite|File\.Write/);
  assert.doesNotMatch(jobFile, /File\.Exists|Directory\.Exists/);
});

test('the record limits fit inside the header budget, and warnings are bounded before saving', () => {
  assert.match(job, /CommitJobHeaderLimit = 1024 \* 1024/);
  assert.match(job, /CommitJobWarningLimit = 200/);
  assert.match(job, /CommitJobWarningLength = 300/);
  assert.match(jobFile, /BoundCommitJob\(job\);\s*ValidateCommitJob\(job, job\.SystemId\);/);
});

test('the stored request keeps the limits workspace-publish enforces', () => {
  assert.match(job, /envelope\.LongLength > ManifestLimit \* 2/);
  assert.match(job, /Encoding\.UTF8\.GetByteCount\(csv\) > ManifestLimit/);
  assert.match(job, /ValidateDatabaseObject\(ObjectDictionary\(value\["database"\]\)\)/);
});

test('the launcher reaches the job only through the routes BG-3 added, never by reading the file itself', () => {
  assert.doesNotMatch(storage, /CommitJob/);
  assert.doesNotMatch(program, /LoadCommitJob|CreateCommitJob|DeleteCommitJob|commit-job\.json/);
  assert.match(program, /action == "commit-start" && parts\[0\] == "POST"/);
  assert.match(program, /action == "commit-status" && parts\[0\] == "GET"/);
});

test('the new launcher partials are compiled into the release and the test build, and tested', () => {
  for (const file of ['PortableCommitJob.cs', 'PortableCommitJobFile.cs']) {
    assert.ok(build.includes(file), file);
    assert.ok(storageTests.includes(file), file);
  }
  assert.match(launcherTests, /RunCommitJobRecord\(Path\.GetDirectoryName\(root\)\);/);
  assert.match(launcherTests, /RunCommitJobBounds\(Path\.GetDirectoryName\(root\)\);/);
  assert.match(launcherTests, /RunCommitJobDeniedAndHeld\(Path\.GetDirectoryName\(root\)\);/);
});
