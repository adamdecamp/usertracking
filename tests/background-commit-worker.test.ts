import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import {readdirSync, readFileSync} from 'node:fs';
import {join} from 'node:path';
import {fileURLToPath} from 'node:url';
import test from 'node:test';

// Background Commit, BG-2: the worker that runs a saved Commit job through S1 (lease), S3 (publish) and S5 (finish).
// BG-3 drives it from the launcher (CommitJobRunner), only while the background Commit switch is on; see
// tests/background-commit-handoff.test.ts. tests/PortableStorageTests.cs
// (RunCommitJobRetrySchedule and the tests after it) covers the hand-off, an interruption injected after each journal
// phase and a crash between evidence copies with their resumes, the lost lease, the moved fence, the pauses (a full
// disk while evidence is copied among them), errors after the records file was written and the terminal outcomes.
const worker = readSource(new URL('../portable-launcher/PortableCommitJobWorker.cs', import.meta.url), 'utf8');
const lease = readSource(new URL('../portable-launcher/PortableCommitJobLease.cs', import.meta.url), 'utf8');
const handOver = readSource(new URL('../portable-launcher/PortableCommitJobHandOver.cs', import.meta.url), 'utf8');
const leftFile = readSource(new URL('../portable-launcher/PortableCommitJobLeftFile.cs', import.meta.url), 'utf8');
const fencing = readSource(new URL('../portable-launcher/PortableLeaseFencing.cs', import.meta.url), 'utf8');
const queue = readSource(new URL('../portable-launcher/PortableStorageQueue.cs', import.meta.url), 'utf8');
const storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8');
const program = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');
const build = readSource(new URL('../scripts/build-portable.ps1', import.meta.url), 'utf8');
const storageTests = readSource(new URL('../scripts/Test-PortableStorage.ps1', import.meta.url), 'utf8');
const launcherTests = readSource(new URL('./PortableStorageTests.cs', import.meta.url), 'utf8');

// Every launcher source except the BG-1 and BG-2 files: routes, policy, the tray and every TrackerContext partial.
function launcherSources(): [string, string][] {
  const directory = fileURLToPath(new URL('../portable-launcher', import.meta.url));
  return readdirSync(directory)
    .filter(
      name => name.endsWith('.cs') && !/^PortableCommitJob.*\.cs$/.test(name) && name !== 'PortableStorageQueue.cs'
    )
    .map(name => [name, readFileSync(join(directory, name), 'utf8')]);
}

function appSources(directory: string): string[] {
  return readdirSync(directory, {withFileTypes: true}).flatMap(entry => {
    const path = join(directory, entry.name);
    if (entry.isDirectory()) return appSources(path);
    return /\.(ts|tsx)$/.test(entry.name) ? [readFileSync(path, 'utf8')] : [];
  });
}

test('only the launcher runner drives the worker, and only behind the background Commit switch', () => {
  const sources = launcherSources();
  for (const name of ['Program.cs', 'PortableStorage.cs', 'LauncherPolicy.cs']) {
    assert.ok(
      sources.some(([file]) => file === name),
      name
    );
  }
  // Outside the PortableCommitJob* files nothing runs the worker; Program.cs only reaches it through the tray partial.
  for (const [name, source] of sources) assert.doesNotMatch(source, /RunCommitJobOnce|commit-job\.json/, name);
  assert.match(worker, /private const bool BackgroundCommitReleased = true;/);
  assert.match(
    worker,
    /internal static bool BackgroundCommitEnabled \{ get \{ return BackgroundCommitReleased && !BackgroundCommitDisabledForTests; \} \}/
  );
  // The app names the routes only in the Commit path that uses them (the page and background-commit-start.ts), and the
  // transport gives them their time limits.
  const pageUses = appSources(fileURLToPath(new URL('../app', import.meta.url))).filter(source =>
    /'commit-start'|'commit-status'/.test(source)
  );
  assert.equal(pageUses.length, 3);
  assert.equal(pageUses.filter(source => source.includes('export const quickStepTimeouts')).length, 1);
});

test('every lease check inside the background publish is OwnsLease, the real fence read', () => {
  // The lease check also stops at the checkpoint when the launcher exits (BG-3): the cancellation throws before it.
  assert.match(
    worker,
    /PublishWorkspace\(\s*systemId,\s*job\.Envelope,\s*\(\) =>\s*\{\s*options\.Cancellation\.ThrowIfCancellationRequested\(\);\s*return OwnsLease\(systemId, job\.JobId\);\s*\},\s*null,\s*\(database, csv, heads, backup\) => NoteLateCopies\(job, database, csv, heads, backup\)\s*\)/
  );
  for (const source of [worker, lease, handOver, leftFile])
    assert.doesNotMatch(source, /HoldsLease|LeaseCheckReadsFence/);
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
    /requireLease\(\);\s*if \(beside != null\) beside\.ThrowIfFailed\(\);\s*resultText = [^]*?SaveSharedSystemState\(systemId, bytes, commitFileWarnings, beside, late\)/
  );
  assert.match(publish, /leaseHeld == null \? null : requireLease/);
  // Once more when every file written side by side is there, straight before the records file.
  assert.match(
    storage,
    /if \(beside != null\) beside\.JoinBeforeRecords\(transaction, \(\) => RequireJournalAfterWait\(transaction\)\);\s*CommitStep\("records"\);\s*try \{ AtomicReplace\(manifest, manifestBytes, transaction\);/
  );
  assert.match(
    readFileSync(new URL('../portable-launcher/PortableCommitBeside.cs', import.meta.url), 'utf8'),
    /void JoinBeforeRecords\(string journal, Action requireUntouched\)\s*\{\s*try\s*\{\s*Join\(\);\s*\(requireLease \?\? requireUntouched\)\(\);\s*\}/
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

test('the hand-over changes only the lease in memory, after the job was saved as handed over', () => {
  const between = (start: string, end: string) => handOver.slice(handOver.indexOf(start), handOver.indexOf(end));
  const handOff = between('internal bool HandOffLeaseToCommitJob', 'internal bool HandCommitJobLeaseBack');
  const handBack = between('internal bool HandCommitJobLeaseBack', 'private static void NoteCommitJobFence');
  for (const step of [handOff, handBack]) {
    assert.match(step, /lock \(LeaseLock\(systemId\)\)/);
    assert.match(step, /LeaseFenceCurrent\(systemId, held\)/);
    // The Full Access record and the lock file are not written, and the lock file stays open.
    assert.doesNotMatch(
      step,
      /InitializeLeaseFence|WriteLeaseMetadata|DisposeLease|ReleaseLease|AcquireLease|Dispose\(/
    );
  }
  // Fence read, then the saved job, then the move in memory, with nothing after it that can fail.
  assert.match(
    handOff,
    /LeaseFenceCurrent[^]*job\.HandedOver = true;[^]*SaveCommitJob\(job\);[^]*catch[^]*if \(!RemoveFailedCommitJob\(systemId, job\.JobId, 3, held\)\)\s*WithdrawLeftCommit\(held\);\s*return false;[^]*held\.SessionId = job\.JobId;\s*return true;/
  );
  assert.match(handBack, /LeftCommitJobRefusal\(systemId, false\) != null/);
  assert.match(handBack, /held\.SessionId = toSessionId;/);
  // Every check compares the record with the name it was written with.
  assert.match(fencing, /String\.Equals\(sessionId, held\.RecordSessionId, StringComparison\.Ordinal\)/);
  assert.doesNotMatch(fencing, /String\.Equals\(sessionId, held\.SessionId/);
  // A job file that could not be deleted holds up every local save and every Commit.
  for (const method of [
    'public string SaveSystemState\\(string systemId, byte\\[\\] bytes\\)',
    'private string PublishWorkspace\\([^)]*\\)'
  ])
    assert.match(storage, new RegExp(`${method} \\{ RequireNoLeftCommit\\(systemId\\);`));
  // The record gets a new generation as soon as the delete failed. When that write failed too, it is tried again at a
  // refused request and before the lock file closes. The lock file is proved to be held before the record is read and
  // again before it is put in place.
  assert.match(
    leftFile,
    /RequireLeaseLockHeld\(held\);\s*if \(!TryReadLeaseFenceOwnerAt[^]*beforeFencePlaced = \(\) => RequireLeaseLockHeld\(held\);\s*WriteLeaseRecord\(/
  );
  assert.match(
    storage,
    /private void DisposeLease\(HeldLease held, bool markReleased\) \{ if \(held == null\)\s*return;\s*WithdrawLeftCommit\(held\);/
  );
  assert.match(launcherTests, /RunCommitJobHandOver\(Path\.GetDirectoryName\(root\)\);/);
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
    /ReleaseLease\(job\.SystemId, job\.JobId\);[^]*FlushBackupsAfterJob\(job\);[^]*DeleteCommitJob\(job\.SystemId\); \}/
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
  // A job whose records may already be written pauses instead of failing.
  assert.match(
    worker,
    /if \(CommitJobRecordsMayBeCommitted\(job\)\)\s*return PauseCommitJob\(job, options, message, false\);\s*return EndCommitJob\(job, "failed"/
  );
  // The evidence loop's failure keeps a full disk visible and marks validation or SHA-256 failures.
  assert.match(
    storage,
    /throw PublicationEvidenceFailed\([^]*?publicationFailures\.Take\(20\)\),\s*publicationErrors\s*\);/
  );
  assert.match(lease, /errors\.FirstOrDefault\(IsDiskFull\)/);
  assert.match(worker, /IsPublicationEvidenceUnverified\(error\) && job\.Attempt \+ 1 >= CommitJobRetryDelays\.Length/);
  assert.match(
    worker,
    /CommitJobLoadStatus\.Unreadable\)\s*return CommitJobRun\(CommitJobRunOutcome\.Unreadable, null, load\.Reason\);/
  );
});

test('the new launcher partials are compiled into the release and the test build, and tested', () => {
  for (const file of [
    'PortableCommitJobHandOver.cs',
    'PortableCommitJobLeftFile.cs',
    'PortableCommitJobLease.cs',
    'PortableCommitJobWorker.cs',
    'PortableStorageQueue.cs'
  ]) {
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
    'RunCommitJobResumeMidCopy(Path.GetDirectoryName(root))',
    'RunCommitJobResumesAfterManifestError(Path.GetDirectoryName(root))',
    'RunCommitJobEvidenceFailures(Path.GetDirectoryName(root))',
    'RunCommitJobTerminalOutcomes(Path.GetDirectoryName(root))'
  ]) {
    assert.ok(launcherTests.includes(name + ';'), name);
  }
});

test('BG-4: the job writes its COMMIT line once, inside the audit locks, from the stored result', () => {
  const audit = readSource(new URL('../portable-launcher/PortableCommitJobAudit.cs', import.meta.url), 'utf8');
  const auditTests = readSource(new URL('./PortableCommitJobAuditTests.cs', import.meta.url), 'utf8');
  // S4 runs after S3 saved the result and before S5, and is skipped once the job recorded it.
  assert.match(
    worker,
    /PublishCommitJob\(job, options\); \}\s*if \(!job\.AuditRecorded\) AuditCommitJob\(job\);\s*FinishLateCopies\(job, options\);\s*FinishCommitJob\(job, options\);/
  );
  assert.match(worker, /bool resumed = job\.PublishStarted;\s*job\.Phase = "publish";\s*job\.PublishStarted = true;/);
  // The line is built from the stored result only, and the step is recorded after the append.
  const step = audit.slice(
    audit.indexOf('private void AuditCommitJob'),
    audit.indexOf('internal static string CommitJobAuditLine')
  );
  assert.match(step, /CommitJobAuditLine\(job\)/);
  // The earliest S4 time is saved before the append, so a later run reads the daily file that append named.
  assert.match(step, /job\.AuditFromUtc = now;\s*SaveCommitJob\(job\);[^]*?AppendAuditBatchIfAbsent\(/);
  assert.doesNotMatch(step, /PublishWorkspace|PublishResponse/);
  assert.match(step, /AppendAuditBatchIfAbsent\([^]*?job\.AuditRecorded = true;[^]*?SaveCommitJob\(job\);/);
  assert.match(audit, /CommitJobS3Result s3 = job\.S3Result;/);
  // The check runs inside AppendAuditBatch's RootLock and audit file lock, after the chain is verified.
  assert.match(
    audit,
    /return AppendAuditBatch\(\s*systemId,\s*new\[\] \{ action \},\s*directory => CommitJobAuditLinePresent\(directory, jobId, first\)\s*\);/
  );
  assert.match(
    storage,
    /lock \(RootLock\(systemId\)\) \{[^]*?AcquireAuditFileLock\(directory\)[^]*?VerifyAuditChainIncrementalWithRetry\(directory, true\);\s*EnsureAuditAnchor\(directory, state, true\);\s*if \(present != null && present\(directory\)\) return false;/
  );
  assert.match(
    storage,
    /public void AppendAuditBatch\(string systemId, string\[\] actions\) \{ AppendAuditBatch\(systemId, actions, null\); \}/
  );
  // It reads the daily files on disk, not the checkpoint.
  assert.match(audit, /foreach \(string path in ListAuditFiles\(directory\)\)/);
  assert.doesNotMatch(audit, /ReadAuditCheckpoint|state\.Recent/);
  assert.ok(build.includes('PortableCommitJobAudit.cs'));
  assert.ok(
    storageTests.includes('PortableCommitJobAudit.cs') && storageTests.includes('PortableCommitJobAuditTests.cs')
  );
  for (const name of [
    'RunCommitJobAuditLineFormat()',
    'RunCommitJobAuditIfAbsent(Path.GetDirectoryName(root))',
    'RunCommitJobAuditAfterManifestCrash(Path.GetDirectoryName(root))',
    'RunCommitJobAuditCrashPoints(Path.GetDirectoryName(root))',
    'RunCommitJobAuditNoChanges(Path.GetDirectoryName(root))',
    'RunCommitJobAuditDays(Path.GetDirectoryName(root))'
  ]) {
    assert.ok(launcherTests.includes(name + ';'), name);
    assert.ok(auditTests.includes('private static void ' + name.slice(0, name.indexOf('(')) + '('), name);
  }
});
