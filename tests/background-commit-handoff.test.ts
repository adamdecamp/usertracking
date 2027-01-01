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
import {CommitInProgressError, SessionLeaseLostError, commitStartRefusedPrefix} from '../app/portable-request-utils.ts';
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
const leaseSource = readSource(new URL('../portable-launcher/PortableCommitJobHandOver.cs', import.meta.url), 'utf8');
const leftFile = readSource(new URL('../portable-launcher/PortableCommitJobLeftFile.cs', import.meta.url), 'utf8');
const routeTests = readSource(new URL('./PortableCommitJobRoutesTests.cs', import.meta.url), 'utf8');
const startSource = readSource(new URL('../app/application/background-commit-start.ts', import.meta.url), 'utf8');
const logOffSource = readSource(new URL('../app/application/log-off-commit.ts', import.meta.url), 'utf8');
const between = (source: string, start: string, end: string) => {
  const from = source.indexOf(start);
  assert.ok(from >= 0, start);
  const to = source.indexOf(end, from + start.length);
  assert.ok(to > from, end);
  return source.slice(from, to);
};
const followBackground = between(page, 'async function followBackgroundCommit', 'async function publishForShutdown');
const publish = between(page, 'async function publishSystemWorkspace', 'async function followBackgroundCommit');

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
  // Reserved for job files an older release wrote; the queued moves are recorded before hand-off (commit-preparation.ts).
  assert.equal(phase('queued-moves'), 'Recording queued file moves');
  assert.equal(phase('publish', 'prepared'), 'Preparing Evidence');
  assert.equal(phase('publish', 'moves-staging'), 'Preparing Evidence');
  assert.equal(phase('publish', 'move-copy'), 'Moving files on the system folder');
  assert.equal(phase('publish', 'start-checks'), 'Finishing the start-up checks before Commit…');
  assert.equal(phase('audit', 'start-checks'), 'Finishing', 'progress left from an earlier step is not repeated');
  assert.match(
    commitPanelDetail(decodeCommitJobStatus(status({phase: 'publish', progressPhase: 'start-checks', total: 0}))),
    /^Records and documents are copied to the system folder after the checks pass\. You may close this window/
  );
  assert.equal(phase('paused', 'move-copy'), 'Moving files on the system folder');
  assert.equal(phase('publish', 'move-retire'), 'Removing old copies');
  assert.equal(phase('publish', 'evidence-copy'), 'Committing');
  assert.equal(phase('publish', 'manifest-committed'), 'Verifying');
  assert.equal(phase('audit'), 'Finishing');
  const paused = decodeCommitJobStatus(status({outcome: 'paused', error: 'network unavailable.'}));
  assert.match(commitPanelDetail(paused), /^Commit paused: network unavailable\./);
  assert.match(commitPanelDetail(decodeCommitJobStatus(status())), /3 of 10 files/);
  const late = commitPanelDetail(decodeCommitJobStatus(status({phase: 'marker-clear-pending'})));
  assert.match(late, /^The records are in the system folder\. R\.A\.P\.T\.O\.R\. is finishing the Commit\./);
  assert.doesNotMatch(late, /edit|3 of 10/i, 'it says nothing of editing, which stays blocked');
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
      summary: {saved: '2026-12-17T10:00:00Z', noChanges: false, heldMoves: 5}
    })
  );
  assert.ok(commitJobEnded(done, 'job-1'));
  const response = completedCommitResponse(done);
  assert.equal(response.publishedFiles, 4);
  assert.equal(response.heldMoves, 5, 'the moves that wait for the open Sync review');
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
  // startCommit (background-commit-start.ts, tested in background-commit-start.test.ts) runs beforeHandOff, then
  // commit-start, and marks the system handed off only once commit-start was accepted.
  assert.match(
    publish,
    /const commit=await startCommit\(\{systemId,body:JSON\.stringify\(\{database,csv\}\),background:status\.backgroundCommit===true\?background:undefined,/
  );
  assert.match(publish, /offered:backgroundCommitOffered\.current,handedOff:commitHandedOff\.current,/);
  assert.match(
    publish,
    /if\(commit\.mode==='background'\)return followBackgroundCommit\(h,systemId,commit\.jobId,commit\.keepSession,signal,onPhase,work\.auditOnly\)/
  );
  assert.match(startSource, /background\.keepSession\?'commit-start\?keep=1':'commit-start'/);
  assert.match(followBackground, /'commit-status'/);
  // Completion: the copy on disk is reloaded, never the request that was sent; Log Off skips the reload.
  assert.match(followBackground, /'local-manifest'[^]*applyVerifiedSystemManifest\(systemId,\s*manifest\)/);
  assert.doesNotMatch(followBackground, /applyVerifiedSystemManifest\(systemId,\s*body/);
  assert.match(followBackground, /\.finally\(\(\)\s*=>\s*commitHandedOff\.current\.delete\(systemId\)\)/);
  // The outcome comes before Full Access: a completed Commit losing the lease afterwards is not reported as failed.
  const outcome = followBackground.indexOf('const result=completedCommitResponse(final,auditOnly)');
  assert.ok(outcome > 0 && outcome < followBackground.indexOf('acquireLease'));
  assert.ok(followBackground.indexOf('if(!keepSession)return result') < followBackground.indexOf('acquireLease'));
  assert.ok(followBackground.indexOf('acquireLease') < followBackground.indexOf("'local-manifest'"));
  assert.match(
    followBackground,
    /if\(!lease\?\.acquired\)\{[^}]*The Commit finished, but Full Access passed to another operator/
  );
  assert.doesNotMatch(followBackground, /throw new SessionLeaseLostError/);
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
    /if\(!result\.noChanges&&!handOff\.started\)warnAuditFailure\(await appendAudit\(withCommitTimes\(`COMMIT LOCAL WORKSPACE:/
  );
  assert.ok(commitSession.indexOf('publishSystemWorkspace(') < commitSession.indexOf('COMMIT LOCAL WORKSPACE:'));
  // Log Off: the request and its audit lines come from log-off-commit.ts (background-commit-start.test.ts runs them).
  const logOff = page.slice(page.indexOf('async function logOff'));
  assert.match(logOff, /logOffAudit=async\(line:string\)=>warnAuditFailure\(await appendAudit\(line,systemId\)\)/);
  assert.match(
    logOff,
    /logOffCommitRequest\(logOffAudit,\(\)=>setSessionMessage\('Log Off: R\.A\.P\.T\.O\.R\. is publishing/
  );
  assert.match(logOff, /publishForShutdown\(root,systemId,logOffRequest\)/);
  assert.match(
    logOff,
    /await finishLogOffCommit\(handOff,publication,logOffAudit,\(\)=>releaseLeaseForShutdown\(root\)\)/
  );
  assert.match(logOff, /finalPublicationComplete=false;await failLogOffCommit\(handOff,error,logOffAudit\);/);
  assert.match(logOffSource, /keepSession:false/);
  // started is set only once commit-start was accepted; the attempt line is worded as an attempt.
  assert.match(
    logOffSource,
    /beforeHandOff:async\(\)=>\{handOff\.attempted=true;[^}]*FULL ACCESS OPERATOR LOG OFF: starting a background Commit/
  );
  assert.match(logOffSource, /onHandedOff:\(\)=>\{handOff\.started=true;onHandedOff\(\);?\}/);
  assert.match(logOffSource, /handOff\.failed=handOff\.started&&error instanceof BackgroundCommitFailedError/);
  assert.match(logOffSource, /handOff\.unreachable=handOff\.started&&error instanceof CommitJobUnreachableError/);
  assert.match(
    logOff,
    /handOff\.started&&!handOff\.failed\?'Log Off is complete in this window\. R\.A\.P\.T\.O\.R\. keeps publishing/
  );
  assert.doesNotMatch(logOff + logOffSource, /background Commit completed|warningsRecorded/);
  assert.equal(logOffSource.match(/background Commit found no changes to publish/g)?.length, 1);
  assert.equal(logOffSource.match(/FULL ACCESS OPERATOR LOG OFF: starting a background Commit/g)?.length, 1);
  assert.doesNotMatch(logOff + logOffSource, /COMMIT LOCAL WORKSPACE/);
  assert.match(logOff, /\$\{logOffWarnings\?/);
  // The launcher went quiet after taking the Commit: neither a failure nor "keeps publishing".
  assert.match(logOff, /if\(!handOff\.unreachable\)\{void reportOperationalError\('The Commit at Log Off failed/);
  assert.match(
    logOff,
    /:handOff\.unreachable\?'Log Off is complete in this window\. R\.A\.P\.T\.O\.R\. stopped answering/
  );
});

test('every path that can start a background Commit runs the queued record moves first', () => {
  // Only Commit Session and Log Off pass a background request; idle, shutdown, switching to Read-Only, changing the
  // folder and the first map commit in the foreground. Every one of them calls publishSystemWorkspace, which runs the
  // v9 queued moves first (commit-preparation.ts) and hands the records they return to the publish, so a job never
  // starts from records whose queue was not run; a request the runner kept (busy, or another error) stays in those
  // records and is published with them for the next Commit.
  assert.equal(page.match(/keepSession:(?:true|false)/g)?.length, 1);
  assert.equal(logOffSource.match(/keepSession:(?:true|false)/g)?.length, 1);
  assert.match(
    between(page, 'async function commitSession', 'async function logOff'),
    /publishSystemWorkspace\(root,systemId,systems,users,undefined,[^]*?\{keepSession:true,/
  );
  assert.equal(page.match(/publishForShutdown\(root,systemId,logOffRequest\)/g)?.length, 1);
  assert.match(
    page,
    /async function publishForShutdown\(root:StorageRoot,systemId:string,background\?:BackgroundCommitRequest\)\{const result=await withOperationTimeout\(signal=>publishSystemWorkspace\(root,systemId,systems,users,signal,undefined,background\)/
  );
  assert.match(
    between(page, 'async function publishSystemWorkspace', 'async function publishRecords'),
    /\{return commitSaves\.commit\(systemId,savedChanges,async\(\)=>\(await systemCommitState\(nextSystems,nextUsers,systemId\)\)\.stateHash===committedStateHashes\.current\.get\(systemId\),async\(\)=>\{const queued=await afterStartChecks\(h,sessionId,\(\)=>recordQueuedMoves\(h,systemId,nextSystems,nextUsers,\(done,total,label\)=>onPhase\?\.\(queuedMovesPhase,label,done,total,'requests'\)\),\(\)=>onPhase\?\.\(publicationPhaseLabel\('start-checks'\)\),signal\);return withMoveWarnings\(await publishRecords\(h,systemId,queued\.systems,queued\.users,signal,onPhase,background\),queued\.warnings\);?\}\);?\}$/
  );
  // A background request is forwarded only by publishForShutdown and by publishSystemWorkspace to publishRecords; a
  // publish that waits for one already running loops instead of calling itself again.
  assert.equal(page.match(/,background\)/g)?.length, 2);
  assert.doesNotMatch(publish, /return publishSystemWorkspace\(|return publishRecords\(/);
});

test('not offered: the foreground Commit and Log Off run unchanged', () => {
  // With backgroundCommit absent or false, publishSystemWorkspace falls through to workspace-publish as before.
  assert.match(startSource, /request\('workspace-publish',body\)/);
  assert.equal(decodeWorkspaceStatusResponse(workspaceStatus()).backgroundCommit, undefined);
  assert.equal(decodeWorkspaceStatusResponse({...workspaceStatus(), backgroundCommit: false}).backgroundCommit, false);
  // Closing the window publishes as before unless background Commit is offered or already holds the lease.
  const shutdown = between(page, 'async function prepareShutdown', 'publishForShutdown(root,systemId);');
  assert.match(shutdown, /else if\s*\(commitHandedOff\.current\.has\(systemId\)\)/);
  assert.match(shutdown, /else if\s*\(backgroundCommitOffered\.current\.has\(systemId\)\)/);
  assert.match(runner + tray, /BackgroundCommitEnabled/);
  assert.match(
    policy,
    /!enabled\s*&&\s*\(\s*String\.Equals\(action, "commit-start", StringComparison\.Ordinal\)\s*\|\|\s*String\.Equals\(action, "commit-status", StringComparison\.Ordinal\)\s*\)\s*\)\s*return String\.Equals\(action, "commit-start", StringComparison\.Ordinal\)\s*\?\s*CommitStartOffMessage\s*:\s*BackgroundCommitOffMessage;/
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
  assert.match(
    program,
    /if \(await RefuseForCommitJob\(stream, systemId, action, parts\[0\], leaseSession, target\)\)/
  );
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

test('only a commit-start refusal the launcher marked falls back to the foreground Commit', () => {
  // The mark is the same on both sides, and only a 409 commit-start answer that starts with it is a refusal.
  assert.equal(commitStartRefusedPrefix, 'Background Commit did not start: ');
  assert.match(policy, /internal const string CommitStartRefusedPrefix = "Background Commit did not start: ";/);
  assert.match(
    request,
    /if\(stage==='commit-start'&&response\.status===409&&message\.startsWith\(commitStartRefusedPrefix\)\)throw new BackgroundCommitRefusedError\(message\.slice\(commitStartRefusedPrefix\.length\)\);throw new Error\(message\)/
  );
  assert.ok(
    request.indexOf('throw new SessionLeaseLostError(message)') < request.indexOf('new BackgroundCommitRefusedError')
  );
  // The storage catch-all answers CommitStartConflictException 409 with its text; everything else stays a plain 400.
  assert.match(program, /bool conflict = ex is CommitStartConflictException;/);
  assert.match(program, /\(conflict \? ex\.Message : StorageError\(ex, storageAction\)\)/);
  assert.match(program, /conflict \? 409 : 400,/);
  // StartCommitJob: the refusals before any job existed, and a saved job still pending (409 Commit in progress), are
  // its only marked answers; the hand-off refusal comes only after the new job file was deleted.
  const start = between(tray, 'private string StartCommitJob', 'private void RecordStorageSuccess');
  assert.doesNotMatch(start, /throw new (?:InvalidOperationException|InvalidDataException)/);
  assert.equal(start.match(/throw new CommitStartConflictException\(/g)?.length, 6);
  assert.match(start, /throw new CommitStartConflictException\(LauncherPolicy\.CommitInProgressMessage\)/);
  assert.ok(start.indexOf('storage.DeleteCommitJob(systemId);') < start.lastIndexOf('CommitStartConflictException('));
  assert.ok(start.lastIndexOf('CommitStartConflictException(') < start.indexOf('CommitJobs.Start('));
  // Every refusal says R.A.P.T.O.R. commits in the foreground; none says the changes stay in the local copy.
  assert.equal(start.match(/R\.A\.P\.T\.O\.R\. commits in the foreground instead\./g)?.length, 3);
  assert.doesNotMatch(start, /kept in the local copy/);
  assert.doesNotMatch(tray + policy, /Commit Session again/);
  // A job file that cannot be saved as handed over fails the hand-over, and one that then cannot be deleted is answered
  // without the mark. A receipt that cannot be written after commit-start is logged, not answered as a failure.
  assert.match(start, /catch \{ RequireNoLeftCommitJobAtStart\(systemId\);\s*throw;/);
  assert.match(start, /RequireNoLeftCommitJobAtStart\(systemId\);\s*throw new CommitStartConflictException/);
  assert.match(leftFile, /if \(refusal != null\)\s*throw new CommitStartConflictException\(refusal\);/);
  assert.match(
    leaseSource,
    /job\.Phase = "lease";\s*try\s*\{\s*SaveCommitJob\(job\);\s*\}\s*catch \(Exception error\)/
  );
  assert.match(program, /RecordStorageSuccess\(/);
  assert.doesNotMatch(program, /storage\.SaveOperationReceipt\(|storage\.CompleteRecoveryOperation\(/);
  assert.match(routeTests, /RunCommitStartAnswers\(context, storage, send, status\);/);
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
