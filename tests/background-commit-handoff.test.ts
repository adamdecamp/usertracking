import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';
import {
  BackgroundCommitFailedError,
  CommitJobUnreachableError,
  commitJobEnded,
  commitPanelDetail,
  commitPanelPhase,
  completedCommitResponse,
  decodeCommitJobStatus,
  decodeCommitStartResponse,
  pollCommitJob,
  type CommitJobStatus
} from '../app/application/background-commit.ts';
import {decodeWorkspaceStatusResponse} from '../app/infrastructure/portable-contracts.ts';
import {CommitInProgressError, SessionLeaseLostError} from '../app/portable-request-utils.ts';
import {readPageSource} from './page-source.ts';

// Background Commit, BG-3: Commit Session and Log Off hand the Commit to the launcher's job (commit-start), follow it
// (commit-status) and reload the local copy when it completes. The launcher's switch is on; where workspace-status does
// not offer it (the version gate, Offline Files, or the switch off in a test) the page commits in the foreground as
// before. tests/PortableCommitJobRoutesTests.cs runs the routes with the switch off and on: the 409 gate, the hand-off,
// completion, Exit and the startup resume.
const page = readPageSource();
const request = readSource(new URL('../app/infrastructure/portable-storage-request.ts', import.meta.url), 'utf8');
const program = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');
const policy = readSource(new URL('../portable-launcher/LauncherPolicy.cs', import.meta.url), 'utf8');
const tray = readSource(new URL('../portable-launcher/PortableCommitJobTray.cs', import.meta.url), 'utf8');
const runner = readSource(new URL('../portable-launcher/PortableCommitJobRunner.cs', import.meta.url), 'utf8');
const startup = readSource(new URL('../portable-launcher/PortableCommitJobStartup.cs', import.meta.url), 'utf8');
const launcherTests = readSource(new URL('./PortableStorageTests.cs', import.meta.url), 'utf8');
const raceTests = readSource(new URL('./PortableCommitJobRaceTests.cs', import.meta.url), 'utf8');
const leaseSource = readSource(new URL('../portable-launcher/PortableCommitJobLease.cs', import.meta.url), 'utf8');
const routeTests = readSource(new URL('./PortableCommitJobRoutesTests.cs', import.meta.url), 'utf8');
const between = (source: string, start: string, end: string) => {
  const from = source.indexOf(start);
  assert.ok(from >= 0, start);
  const to = source.indexOf(end, from + start.length);
  assert.ok(to > from, end);
  return source.slice(from, to);
};
const commitInBackground = between(page, 'async function commitInBackground', 'async function runQueuedEvidenceMoves');
const publish = between(page, 'async function publishSystemWorkspace', 'async function commitInBackground');

const hash = 'a'.repeat(64);
function status(overrides: Partial<CommitJobStatus> = {}): Record<string, unknown> {
  return {
    enabled: true,
    active: true,
    jobId: 'job-1',
    handedOff: true,
    phase: 'publish',
    outcome: 'running',
    error: '',
    nextRetryUtc: '',
    finishedUtc: '',
    progressPhase: 'evidence-copy',
    processed: 3,
    total: 10,
    publishedFiles: 0,
    completedFiles: 0,
    warnings: [],
    finalManifestSha256: '',
    summary: {},
    ...overrides
  };
}

test('commit-start and commit-status answers are decoded strictly', () => {
  assert.deepEqual(decodeCommitStartResponse({accepted: true, handedOff: true, jobId: 'job-1'}), {
    jobId: 'job-1',
    handedOff: true
  });
  assert.throws(() => decodeCommitStartResponse({handedOff: true, jobId: '../x'}));
  const decoded = decodeCommitJobStatus(
    status({
      outcome: 'completed',
      active: false,
      finalManifestSha256: hash,
      summary: {saved: '2026-12-17T10:00:00Z', evidenceFastPath: true, publishedReports: 2}
    })
  );
  assert.equal(decoded.outcome, 'completed');
  assert.equal(decoded.summary.publishedReports, 2);
  assert.throws(() => decodeCommitJobStatus(status({outcome: 'running', finalManifestSha256: 'not-a-hash'})));
  assert.throws(() => decodeCommitJobStatus({...status(), outcome: 'exploded'}));
});

test('the status panel shows the Part 3 phases', () => {
  const phase = (job: string, progress = '') => commitPanelPhase({phase: job, progressPhase: progress});
  assert.equal(phase('handed-off'), 'Checking');
  assert.equal(phase('queued-moves'), 'Applying Queued File Moves');
  assert.equal(phase('publish', 'prepared'), 'Preparing Evidence');
  assert.equal(phase('publish', 'evidence-copy'), 'Committing');
  assert.equal(phase('publish', 'manifest-committed'), 'Verifying');
  assert.equal(phase('audit'), 'Finishing');
  const paused = decodeCommitJobStatus(status({outcome: 'paused', error: 'network unavailable.'}));
  assert.match(commitPanelDetail(paused), /^Commit paused: network unavailable\./);
  assert.match(commitPanelDetail(decodeCommitJobStatus(status())), /3 of 10 files/);
});

test('polling follows the job until it ends and survives a failed status read', async () => {
  const answers: (CommitJobStatus | Error)[] = [
    decodeCommitJobStatus(status()),
    new Error('The launcher was busy.'),
    decodeCommitJobStatus(status({outcome: 'paused'})),
    decodeCommitJobStatus(status({active: false, outcome: 'completed', finalManifestSha256: hash}))
  ];
  const seen: string[] = [];
  let delays = 0;
  const final = await pollCommitJob(
    'job-1',
    async () => {
      const next = answers.shift();
      if (!next || next instanceof Error) throw next ?? new Error('no more answers');
      return next;
    },
    {onStatus: job => seen.push(job.outcome), delay: async () => void delays++}
  );
  assert.equal(final.outcome, 'completed');
  assert.deepEqual(seen, ['running', 'paused', 'completed']);
  assert.equal(delays, 3);
  await assert.rejects(
    pollCommitJob('job-2', async () => decodeCommitJobStatus(status()), {delay: async () => undefined}),
    /different background Commit/
  );
});

test('polling gives up after a run of failed status reads instead of waiting forever', async () => {
  let reads = 0;
  await assert.rejects(
    pollCommitJob(
      'job-1',
      async () => {
        reads++;
        throw new Error('The launcher closed.');
      },
      {delay: async () => undefined, maxFailedReads: 4}
    ),
    CommitJobUnreachableError
  );
  assert.equal(reads, 4);
  // A good read in between starts the count again.
  const answers: (CommitJobStatus | Error)[] = [
    new Error('busy'),
    new Error('busy'),
    decodeCommitJobStatus(status()),
    new Error('busy'),
    new Error('busy'),
    decodeCommitJobStatus(status({active: false, outcome: 'completed', finalManifestSha256: hash}))
  ];
  const final = await pollCommitJob(
    'job-1',
    async () => {
      const next = answers.shift();
      if (!next || next instanceof Error) throw next ?? new Error('no more answers');
      return next;
    },
    {delay: async () => undefined, maxFailedReads: 3}
  );
  assert.equal(final.outcome, 'completed');
  // commit-status reads are short, and commit-start waits and reconciles like workspace-publish.
  assert.match(request, /'commit-status':\{method:'GET',timeoutMs:20_000\}/);
  assert.match(request, /stage==='workspace-publish'\|\|(?:\/\/[^\n]*\n)?stage==='commit-start'\?4\*60\*60\*1000/);
  assert.match(
    request,
    /durablePublication=stage==='workspace-publish'\|\|stage==='audit-batch'\|\|stage==='commit-start'/
  );
});

test('a completed job gives the Commit summary its counts; any other end throws with the job error', () => {
  const done = decodeCommitJobStatus(
    status({
      active: false,
      outcome: 'completed',
      finalManifestSha256: hash,
      publishedFiles: 4,
      completedFiles: 4,
      warnings: ['One Incoming file was left in place.'],
      summary: {saved: '2026-12-17T10:00:00Z', noChanges: false}
    })
  );
  assert.ok(commitJobEnded(done, 'job-1'));
  const response = completedCommitResponse(done);
  assert.equal(response.publishedFiles, 4);
  assert.deepEqual(response.completionErrors, ['One Incoming file was left in place.']);
  assert.equal(response.manifestSha256, hash);
  const stopped = decodeCommitJobStatus(
    status({active: false, outcome: 'needs-reconciliation', error: 'The fence moved.'})
  );
  assert.ok(commitJobEnded(stopped, 'job-1'));
  assert.throws(() => completedCommitResponse(stopped), BackgroundCommitFailedError);
  assert.ok(!commitJobEnded(decodeCommitJobStatus(status({active: false, outcome: 'paused'})), 'job-1'));
});

test('the page hands off only when asked and offered, and reloads the local copy after completion', () => {
  assert.match(publish, /if\(status\.backgroundCommit===true\)backgroundCommitOffered\.current\.add\(systemId\)/);
  assert.match(
    publish,
    /if\(background&&status\.backgroundCommit===true\)try\{return await commitInBackground\(h,systemId,JSON\.stringify\(\{database,csv\}\)/
  );
  // Hand-off: the hook (the LOG OFF audit line) runs before commit-start, then the session stops renewing the lease.
  assert.ok(commitInBackground.indexOf('beforeHandOff') < commitInBackground.indexOf("'commit-start'"));
  assert.ok(commitInBackground.indexOf("'commit-start'") < commitInBackground.indexOf('commitHandedOff.current.add'));
  assert.match(commitInBackground, /'commit-status'/);
  // Handed off only once commit-start was accepted.
  assert.ok(
    commitInBackground.indexOf('commitHandedOff.current.add') < commitInBackground.indexOf('background.onHandedOff?.()')
  );
  assert.match(commitInBackground, /background\.keepSession\?'commit-start\?keep=1':'commit-start'/);
  // Completion: the copy on disk is reloaded, never the request that was sent; Log Off skips the reload.
  assert.match(commitInBackground, /'local-manifest'[^]*applyVerifiedSystemManifest\(systemId,\s*manifest\)/);
  assert.doesNotMatch(commitInBackground, /applyVerifiedSystemManifest\(systemId,\s*body/);
  assert.match(commitInBackground, /\.finally\(\(\)\s*=>\s*commitHandedOff\.current\.delete\(systemId\)\)/);
  // The outcome comes before Full Access: a completed Commit losing the lease afterwards is not reported as failed.
  const outcome = commitInBackground.indexOf('const result=completedCommitResponse(final)');
  assert.ok(outcome > 0 && outcome < commitInBackground.indexOf('acquireLease'));
  assert.ok(
    commitInBackground.indexOf('if(!background.keepSession)return result') < commitInBackground.indexOf('acquireLease')
  );
  assert.ok(commitInBackground.indexOf('acquireLease') < commitInBackground.indexOf("'local-manifest'"));
  assert.match(
    commitInBackground,
    /if\(!lease\?\.acquired\)\{[^}]*The Commit finished, but Full Access passed to another operator/
  );
  assert.doesNotMatch(commitInBackground, /throw new SessionLeaseLostError/);
});

test('Commit Session and Log Off ask for the background path; the page writes COMMIT only in the foreground', () => {
  const commitSession = between(page, 'async function commitSession', 'async function logOff');
  // BG-4: the job writes the COMMIT line (S4, PortableCommitJobAudit.cs), so the page writes its own only when no job
  // took the Commit: switch off, or the launcher did not offer it.
  assert.match(commitSession, /const handOff=\{started:false\}/);
  assert.match(commitSession, /\{keepSession:true,onHandedOff:\(\)=>\{handOff\.started=true;?\}\}/);
  assert.equal(commitSession.match(/COMMIT LOCAL WORKSPACE:/g)?.length, 1);
  assert.match(
    commitSession,
    /if\(!result\.noChanges&&!handOff\.started\)warnAuditFailure\(await appendAudit\(`COMMIT LOCAL WORKSPACE:/
  );
  assert.ok(commitSession.indexOf('publishSystemWorkspace(') < commitSession.indexOf('COMMIT LOCAL WORKSPACE:'));
  const logOff = page.slice(page.indexOf('async function logOff'));
  assert.match(logOff, /publishForShutdown\(root,\s*systemId,\s*\{\s*keepSession:\s*false/);
  // The LOG OFF line before commit-start is worded as an attempt; started is set only once commit-start was accepted.
  assert.match(
    logOff,
    /beforeHandOff:async\(\)=>\{handOff\.attempted=true;[^}]*FULL ACCESS OPERATOR LOG OFF: starting a background Commit/
  );
  assert.match(
    logOff,
    /onHandedOff:\(\)=>\{handOff\.started=true;setSessionMessage\('Log Off: R\.A\.P\.T\.O\.R\. is publishing/
  );
  assert.doesNotMatch(between(logOff, 'beforeHandOff:', 'onHandedOff:'), /handOff\.started=true|setSessionMessage/);
  // Foreground, or commit-start refused: the usual LOG OFF line and lease release.
  assert.match(
    logOff,
    /if\(!handOff\.started\)\{warnAuditFailure\(await appendAudit\(publication\.performed[^]*?await releaseLeaseForShutdown\(root\)\}/
  );
  // commit-start failed without a refusal: a follow-up line, the failure report and the "not confirmed" message, never
  // "keeps publishing". A refusal falls through to the foreground Commit instead (the test below).
  assert.match(
    logOff,
    /if\(handOff\.attempted&&!handOff\.started&&!handOff\.refused\)warnAuditFailure\(await appendAudit\('FULL ACCESS OPERATOR LOG OFF: the background Commit did not start/
  );
  assert.match(logOff, /handOff\.failed=handOff\.started&&error instanceof BackgroundCommitFailedError/);
  assert.match(
    logOff,
    /handOff\.started&&!handOff\.failed\?'Log Off is complete in this window\. R\.A\.P\.T\.O\.R\. keeps publishing/
  );
  // The job completed: when it published it wrote the COMMIT line with the publication warnings, so Log Off writes no
  // closing line; one LOG OFF line (before commit-start) and one COMMIT line (the job's) each. When its publish
  // answered noChanges the job wrote no such line, so Log Off writes the one closing line.
  assert.doesNotMatch(logOff, /background Commit completed|warningsRecorded/);
  assert.match(
    logOff,
    /if\(handOff\.started&&publication\.result\.noChanges===true\)warnAuditFailure\(await appendAudit\(`FULL ACCESS OPERATOR LOG OFF: background Commit found no changes to publish; shared-folder lock released\$\{publication\.auditSuffix\}`/
  );
  assert.equal(logOff.match(/background Commit found no changes to publish/g)?.length, 1);
  assert.equal(logOff.match(/FULL ACCESS OPERATOR LOG OFF: starting a background Commit/g)?.length, 1);
  assert.doesNotMatch(logOff, /COMMIT LOCAL WORKSPACE/);
  assert.match(logOff, /\$\{logOffWarnings\?/);
  // The launcher went quiet after taking the Commit: neither a failure nor "keeps publishing".
  assert.match(logOff, /handOff\.unreachable=handOff\.started&&error instanceof CommitJobUnreachableError/);
  assert.match(logOff, /if\(!handOff\.unreachable\)\{void reportOperationalError\('The Commit at Log Off failed/);
  assert.match(
    logOff,
    /:handOff\.unreachable\?'Log Off is complete in this window\. R\.A\.P\.T\.O\.R\. stopped answering/
  );
});

test('every path that can start a background Commit runs the queued record moves first', () => {
  // Only Commit Session and Log Off pass a background request; idle, shutdown, switching to Read-Only, changing the
  // folder and the first map commit in the foreground. Both run the v9 queued moves (runQueuedEvidenceMoves) and hand
  // the records they return to the publish, so a job never starts from records whose queue was not run; a request the
  // runner kept (busy, or another error) stays in those records and is published with them for the next Commit.
  assert.equal(page.match(/keepSession:/g)?.length, 2);
  assert.match(
    between(page, 'async function commitSession', 'async function logOff'),
    /const queued=await runQueuedEvidenceMoves\(root,systemId,[^]*?publishSystemWorkspace\(root,systemId,queued\.systems,queued\.users,undefined,[^]*?\{keepSession:true,/
  );
  assert.equal(page.match(/publishForShutdown\(root,systemId,\{/g)?.length, 1);
  assert.match(page, /publishForShutdown\(root,systemId,\{keepSession:false,/);
  assert.match(
    page,
    /async function publishForShutdown\(root:StorageRoot,systemId:string,background\?:BackgroundCommitRequest\)\{const queued=await runQueuedEvidenceMoves\(root,systemId\),result=await withOperationTimeout\(signal=>publishSystemWorkspace\(root,systemId,queued\.systems,queued\.users,signal,undefined,background\)/
  );
  // A background request is forwarded only by publishForShutdown and by the re-run after an in-flight publish.
  assert.equal(page.match(/,background\)/g)?.length, 2);
});

test('not offered: the foreground Commit and Log Off run unchanged', () => {
  // With backgroundCommit absent or false, publishSystemWorkspace falls through to workspace-publish as before.
  assert.match(publish, /'workspace-publish'/);
  assert.equal(decodeWorkspaceStatusResponse(workspaceStatus()).backgroundCommit, undefined);
  assert.equal(decodeWorkspaceStatusResponse({...workspaceStatus(), backgroundCommit: false}).backgroundCommit, false);
  // Closing the window publishes as before unless background Commit is offered or already holds the lease.
  const shutdown = between(page, 'async function prepareShutdown', 'publishForShutdown(root,systemId);');
  assert.match(shutdown, /else if\s*\(commitHandedOff\.current\.has\(systemId\)\)/);
  assert.match(shutdown, /else if\s*\(backgroundCommitOffered\.current\.has\(systemId\)\)/);
  assert.match(runner + tray, /BackgroundCommitEnabled/);
  assert.match(
    policy,
    /!enabled\s*&&\s*\(\s*String\.Equals\(action, "commit-start", StringComparison\.Ordinal\)\s*\|\|\s*String\.Equals\(action, "commit-status", StringComparison\.Ordinal\)\s*\)\s*\)\s*return BackgroundCommitOffMessage;/
  );
});

function workspaceStatus() {
  return {
    noChanges: true,
    stateHash: hash,
    databaseChangePending: false,
    pendingEvidenceCount: 0,
    interruptedRecovery: false,
    saved: '2026-12-17T10:00:00Z',
    backup: '2026-12-17T10:00:00Z',
    evidenceWorkPending: false,
    pendingFileCount: 0
  };
}

test('409 Commit in progress becomes its own error; lease-renew after the hand-off is not Full Access lost', () => {
  assert.match(
    request,
    /if\s*\(response\.status\s*===\s*409\s*&&\s*\/\^Commit in progress\/\.test\(message\)\)\s*throw new CommitInProgressError\(message\)/
  );
  assert.ok(!(new CommitInProgressError('Commit in progress.') instanceof SessionLeaseLostError));
  const renew = between(page, 'const protectedOperationActive', 'leaseRenewPending.current=false');
  assert.ok(renew.indexOf('commitHandedOff.current.has(systemId))return') < renew.indexOf('renewOrReacquireLease'));
  assert.match(policy, /CommitInProgressMessage =\s*"Commit in progress: /);
});

test('the launcher gate, routes and Exit are wired and tested', () => {
  assert.match(program, /if \(await RefuseForCommitJob\(stream, systemId, action, parts\[0\]\)\)/);
  assert.match(program, /if \(await RefuseForCommitJob\(stream, null, "session-downgrade", parts\[0\]\)\)/);
  assert.match(program, /storageBusy = LifecycleBusy\(activeStorageRequests, longOperationActive, CommitJobActive\);/);
  assert.match(
    program,
    /bool operationBusy = LifecycleBusy\(activeStorageRequests, longOperationActive, CommitJobActive\);/
  );
  assert.match(tray, /return activeStorageRequests > 0 \|\| longOperationActive \|\| commitJobActive;/);
  // The downgrade that lost the queue race keeps the job's lease; the resume makes no shared write before S1.
  assert.match(program, /storage\.ReleaseAllLeasesExcept\(CommitJobs\.ActiveJobId\);/);
  assert.match(runner, /storage\.MapForCommitJob\(system, mappedPath, uncPath\);/);
  assert.doesNotMatch(runner, /storage\.Map\(/);
  assert.doesNotMatch(startup, /storage\.Map\(/);
  assert.match(
    leaseSource,
    /internal bool HandCommitJobLeaseBack\(string systemId, string jobId, string toSessionId\)/
  );
  assert.match(
    tray,
    /CommitJobs\.StopAtCheckpoint\(Timeout\.InfiniteTimeSpan\);\s*RequestShutdown\("operator-exit"\);/
  );
  for (const name of [
    'RunCommitJobGatePolicy();',
    'RunCommitJobShutdownTables();',
    'RunCommitJobTrayText();',
    'RunCommitJobRoutes(Path.GetDirectoryName(root));',
    'RunCommitJobResumeForeignLease(Path.GetDirectoryName(root));',
    'RunCommitJobLifecycleAndDowngrade(Path.GetDirectoryName(root));'
  ])
    assert.ok(launcherTests.includes(name), name);
  assert.match(routeTests, /PortableStorage\.BackgroundCommitDisabledForTests = true;/);
  assert.match(routeTests, /commit-start\?session=e2e-session&keep=1/);
  assert.match(raceTests, /"recover-transactions "/);
  assert.match(raceTests, /DowngradeSessionAndReleaseLeases/);
});

test('a refused commit-start falls through to the foreground Commit in the same call, and Log Off then publishes', () => {
  // Refused before hand-off (no 202, onHandedOff not called): no job took the Commit, so publishSystemWorkspace runs
  // workspace-publish itself. Any other failure (no answer, a running job, a lost lease, a failed job) still throws.
  assert.match(
    publish,
    /if\(background&&status\.backgroundCommit===true\)try\{return await commitInBackground\(h,systemId,JSON\.stringify\(\{database,csv\}\),background,signal,onPhase\);?\}catch\(error\)\{if\(!\(error instanceof BackgroundCommitRefusedError\)\)throw error;backgroundCommitOffered\.current\.delete\(systemId\);await background\.onRefused\?\.\(error\.message\);?\}/
  );
  assert.ok(publish.indexOf('BackgroundCommitRefusedError') < publish.indexOf("'workspace-publish'"));
  // The refusal is classified where the launcher's answer is read: only commit-start, only an answered refusal.
  assert.match(
    request,
    /throw new SessionLeaseLostError\(message\);(?:\/\/[^\n]*\n)?if\(stage==='commit-start'\)throw new BackgroundCommitRefusedError\(message\);throw new Error\(message\)/
  );
  assert.ok(
    request.indexOf('throw new SessionLeaseLostError(message)') < request.indexOf('new BackgroundCommitRefusedError')
  );
  // Log Off: the refusal gets its own audit line, then the usual foreground LOG OFF line and lease release; the
  // "did not start" failure line is kept for a commit-start that failed without a refusal.
  const logOff = page.slice(page.indexOf('async function logOff'));
  assert.match(logOff, /const handOff=\{attempted:false,started:false,refused:false,failed:false,unreachable:false\}/);
  assert.match(
    logOff,
    /onRefused:async reason=>\{handOff\.refused=true;warnAuditFailure\(await appendAudit\(`FULL ACCESS OPERATOR LOG OFF: the background Commit did not start \(\$\{oneLine\(reason\)\.slice\(0,500\)\}\); committing in the foreground`/
  );
  assert.match(
    logOff,
    /if\(handOff\.attempted&&!handOff\.started&&!handOff\.refused\)warnAuditFailure\(await appendAudit\('FULL ACCESS OPERATOR LOG OFF: the background Commit did not start/
  );
  // The launcher's refusals no longer tell the operator to Commit again: the page commits in the foreground itself.
  assert.match(tray + policy, /R\.A\.P\.T\.O\.R\. commits in the foreground instead\./);
  assert.doesNotMatch(tray + policy, /Commit Session again/);
});

test('closing the window skips the Commit only when the last status for this system offered it', () => {
  // Per system, and cleared when commit-start is refused, so a refusal or another system's status cannot make a
  // window close without publishing.
  assert.match(page, /backgroundCommitOffered=useRef\(new Set<string>\(\)\)/);
  assert.match(
    publish,
    /if\(status\.backgroundCommit===true\)backgroundCommitOffered\.current\.add\(systemId\);else backgroundCommitOffered\.current\.delete\(systemId\);/
  );
  const shutdown = between(page, 'async function prepareShutdown', 'publishForShutdown(root,systemId);');
  assert.match(shutdown, /else if\(backgroundCommitOffered\.current\.has\(systemId\)\)/);
  assert.doesNotMatch(page, /backgroundCommitOffered\.current(?:\s*=|\))/);
});
