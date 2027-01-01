import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';

import {decodeWorkspaceStatusResponse} from '../app/infrastructure/portable-contracts.ts';

const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
const launcher = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');
const launcherSession = readSource(
  new URL('../app/infrastructure/launcher-session-client.ts', import.meta.url),
  'utf8'
);

test('workspace status decoder accepts the bounded local preflight contract', () => {
  const hash = 'a'.repeat(64),
    result = decodeWorkspaceStatusResponse({
      noChanges: true,
      stateHash: hash,
      databaseChangePending: false,
      pendingEvidenceCount: 0,
      interruptedRecovery: false,
      evidenceWorkPending: false,
      saved: '2026-10-19T12:00:00.000Z',
      backup: '2026-10-19T12:00:00.000Z'
    });
  assert.equal(result.noChanges, true);
  assert.equal(result.stateHash, hash);
  assert.equal(result.databaseChangePending, false);
  assert.equal(result.pendingEvidenceCount, 0);
  assert.equal(result.interruptedRecovery, false);
  assert.equal(result.evidenceWorkPending, false);
  assert.equal(result.saved, '2026-10-19T12:00:00.000Z');
  assert.equal(result.backup, '2026-10-19T12:00:00.000Z');
});

test('workspace status decoder rejects malformed and contradictory status records', () => {
  const hash = 'b'.repeat(64),
    base = {
      noChanges: false,
      stateHash: hash,
      databaseChangePending: false,
      pendingEvidenceCount: 1,
      interruptedRecovery: false,
      evidenceWorkPending: true,
      saved: '2026-10-19T12:00:00.000Z',
      backup: '2026-10-19T12:00:00.000Z'
    };
  assert.throws(() => decodeWorkspaceStatusResponse({...base, stateHash: 'bad'}), /state hash/i);
  assert.throws(
    () => decodeWorkspaceStatusResponse({...base, pendingEvidenceCount: -1}),
    /pendingEvidenceCount|pending evidence/i
  );
  assert.throws(
    () => decodeWorkspaceStatusResponse({...base, pendingEvidenceCount: 1.5}),
    /pendingEvidenceCount|pending evidence/i
  );
  assert.throws(
    () => decodeWorkspaceStatusResponse({...base, noChanges: true, databaseChangePending: true}),
    /no changes|contradict/i
  );
  assert.throws(
    () => decodeWorkspaceStatusResponse({...base, evidenceWorkPending: false}),
    /evidence work|contradict/i
  );
});

test('Session Commit checks local state before renewing the shared lease or publishing', () => {
  const publish = page.slice(
    page.indexOf('async function publishSystemWorkspace'),
    page.indexOf('async function publishForShutdown')
  );
  const statusIndex = publish.indexOf("'workspace-status"),
    noChangeIndex = publish.indexOf('.noChanges'),
    leaseIndex = publish.indexOf('requireActiveLease(h)'),
    // The publication itself: startCommit (background-commit-start.ts) runs commit-start or workspace-publish.
    publicationIndex = publish.indexOf('startCommit(');
  assert.match(
    readSource(new URL('../app/application/background-commit-start.ts', import.meta.url), 'utf8'),
    /request\('workspace-publish',body\)/
  );
  assert.ok(statusIndex >= 0, 'Session Commit must request local workspace status.');
  assert.ok(noChangeIndex > statusIndex, 'Session Commit must evaluate the local no-change result.');
  assert.match(
    publish.slice(statusIndex, noChangeIndex),
    /JSON\.stringify\(\{stateHash\}\)/,
    'Local preflight must send only the bounded state hash, not the full database or CSV.'
  );
  assert.ok(
    leaseIndex < 0 || leaseIndex > noChangeIndex,
    'A no-op Session Commit must return before any explicit shared-drive lease renewal.'
  );
  assert.ok(publicationIndex > noChangeIndex, 'Only a real pending change may proceed to shared publication.');
  const firstSharedAction = leaseIndex >= 0 ? Math.min(leaseIndex, publicationIndex) : publicationIndex;
  assert.match(
    publish.slice(noChangeIndex, firstSharedAction),
    /\breturn\b/,
    'The local no-change path must return before any shared action.'
  );
  assert.match(
    launcher,
    /action == "workspace-status"[\s\S]*?WorkspaceStatus/,
    'The loopback launcher must expose the local-only status operation.'
  );
});

test('Session Commit reports distinct local, publication, verification, and finalization phases', () => {
  const commit = page.slice(page.indexOf('async function commitSession'), page.indexOf('async function logOff'));
  const publish = page.slice(
    page.indexOf('async function publishSystemWorkspace'),
    page.indexOf('async function publishForShutdown')
  );
  assert.match(commit, /Checking Local Changes/);
  assert.match(publish, /Preparing Evidence/);
  assert.match(publish, /Committing to System Folder/);
  assert.match(publish, /Verifying Commit/);
  assert.match(publish, /Finishing Commit/);
  assert.match(
    publish,
    /monitorWorkspacePublication/,
    'Manual Session Commit must poll the durable launcher journal while publication is running.'
  );
  assert.match(
    page,
    /progress\.processed,progress\.total/,
    'The status bar must show file movement progress, not only an indeterminate stage.'
  );
  assert.doesNotMatch(
    commit,
    /Checking for Pending Changes/,
    'The former catch-all phase must not conceal network publication work.'
  );
});

test('Session Commit owns a renewable long-operation hold until its final result', () => {
  const commit = page.slice(page.indexOf('async function commitSession'), page.indexOf('async function logOff'));
  assert.ok(
    commit.indexOf('syncInProgress.current=true') < commit.indexOf("startProcessing('Commit Session'"),
    'The browser idle guard must be active before Commit starts.'
  );
  assert.ok(
    commit.indexOf('startLauncherProtectedOperation()') < commit.indexOf('publishSystemWorkspace'),
    'The launcher hold must be active before publication starts.'
  );
  assert.match(
    launcherSession,
    /setInterval\(\(\)=>void setLauncherLongOperation\(true,true\),30\*1000\)/,
    'A slow publication must renew its launcher hold.'
  );
  assert.match(
    commit,
    /finally\{finishLauncherOperation\?\.\(\);syncInProgress\.current=false;lastActivity\.current=Date\.now\(\)\}/,
    'The idle timer must restart only after Commit finishes.'
  );
  assert.match(
    launcherSession,
    /window\.clearInterval\(keepalive\);if\(ended\)return;ended=true;if\(!--protectedOperations\)void setLauncherLongOperation\(false,true\)/,
    'Finishing Commit must release its launcher hold.'
  );
});

test('Session Commit queue wait matches its long-running transport window', () => {
  const policy = readSource('portable-launcher/LauncherPolicy.cs', 'utf8');
  const request = readSource('app/infrastructure/portable-storage-request.ts', 'utf8');
  assert.match(
    policy,
    /String\.Equals\(action, "workspace-publish"[\s\S]*?4 \* 60 \* 60 \* 1000/,
    'The launcher must not reject Session Commit after the ordinary two-minute mutation queue wait.'
  );
  assert.match(
    request,
    /stage==='scan'\|\|stage==='rework-retention'\|\|stage==='sync-pipeline'\|\|stage==='workspace-publish'\|\|(?:\/\/[^\n]*\n)?stage==='commit-start'\?4\*60\*60\*1000/,
    'The browser transport must remain open for the same long Session Commit window.'
  );
});

test('logoff rechecks local evidence after a clean manual commit even when React state is unchanged', () => {
  const shutdown = page.slice(
    page.indexOf('async function publishForShutdown'),
    page.indexOf('async function releaseLeaseForShutdown')
  );
  const statusPath = page.slice(
    page.indexOf('async function publishSystemWorkspace'),
    page.indexOf('async function publishForShutdown')
  );
  assert.match(
    shutdown,
    /const result=await withOperationTimeout\(signal=>publishSystemWorkspace\(root,systemId,systems,users,signal,undefined,background\)/,
    'Every shutdown path enters the same local preflight used by manual Session Commit.'
  );
  assert.match(
    statusPath,
    /async function publishSystemWorkspace\([^]*?\{const queued=await afterStartChecks\(h,sessionId,\(\)=>recordQueuedMoves\(h,systemId,nextSystems,nextUsers,/,
    'publishSystemWorkspace runs the queued file moves before that preflight, for every shutdown path too.'
  );
  assert.match(
    statusPath,
    /'workspace-status'/,
    'The shared shutdown path must observe evidence-only Incoming changes through protected local status.'
  );
  assert.match(
    statusPath,
    /if\(nothingToPublish\)[\s\S]*?return/,
    'Only a no-change result backed by the launcher may skip workspace-publish.'
  );
  assert.match(
    statusPath,
    /committedStateHashes\.current\.get\(systemId\)===stateHash&&!status\.dirty&&status\.metadataCurrent&&!status\.evidenceWorkPending/,
    'the launcher still decides about unpublished saves and local evidence'
  );
  assert.doesNotMatch(
    shutdown,
    /stateHash[\s\S]*?return\{performed:false/,
    'A matching browser state hash must not bypass the local evidence check.'
  );
});
