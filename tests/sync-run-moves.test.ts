import {readSource} from './support/read-source.ts';
import {defined} from './support/defined.ts';
import assert from 'node:assert/strict';
import test from 'node:test';
import {
  followOrganizedFile,
  heldMovesNote,
  keptAfterCommitMessage,
  organizingEvidenceDetail,
  queuedMoveGoneMessage,
  queuedMovesKeptWarning,
  queuedMovesStand,
  queuedMovesStopNote,
  recordedQueuedPaths,
  syncEndedEarly,
  syncReviewNotCleared,
  syncReviewNotClearedMessage,
  syncRunMoves,
  withoutStaleSyncReview
} from '../app/application/sync-run-moves.ts';
import {
  decodeSavedSyncReview,
  recordsFingerprint,
  type SavedLastResults,
  type SavedSyncReview
} from '../app/application/last-results.ts';
import {CommitInProgressError, PortableStorageBusyError, SessionLeaseLostError} from '../app/portable-request-utils.ts';
import {decodePathMutationResponse, decodePublishResponse} from '../app/infrastructure/portable-contracts.ts';
import type {UserRecord} from '../app/domain/tracker-models.ts';
import type {CollisionCandidate, SyncCandidate, SyncNewUser} from '../app/tracker-workflow-types.ts';

// The file moves of a Full Rescan run (local-first PR 9d and 9e): the page's part. The launcher's is tested in
// tests/PortableSyncRunTests.cs and tests/PortableShareMovesRunTests.cs. All names are synthetic.
const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
const folder = 'Organizations/ORG/ORG DTA Training/';
const user = (id: string, path?: string) =>
  ({id, systemId: 'sys-1', artifacts: path ? [{kind: 'SAAR', filename: 'a.pdf', path}] : []}) as unknown as UserRecord;
const answered = (results: unknown[]) => {
  const bodies: unknown[] = [];
  return {
    bodies,
    request: async (action: string, init?: RequestInit) => {
      assert.equal(action, 'evidence-batch');
      const items: unknown = JSON.parse(String(init?.body));
      assert.ok(Array.isArray(items));
      bodies.push(items);
      return new Response(JSON.stringify(results.splice(0, items.length)));
    }
  };
};
const confirmed = (value: boolean) => ({ok: true, result: {confirmed: value}});

/** The source of one page function, up to the next one named. */
const section = (from: string, to: string) => {
  const start = page.indexOf(from),
    end = page.indexOf(to, start);
  assert.ok(start >= 0 && end > start, `${from} … ${to}`);
  return page.slice(start, end);
};

test('Apply asks only about queued paths that it is about to record, whatever their case or slashes', () => {
  const candidate = (id: string, path: string) => ({id, path}) as unknown as SyncCandidate,
    collision = (id: string, incoming: string, existing: string) =>
      ({id, incoming: {path: incoming}, existing: {path: existing}}) as unknown as CollisionCandidate,
    review = {
      queuedMoves: ['recorded', 'approved', 'declined', 'added', 'decided', 'undecided'].map(
        name => `${folder}${name}.pdf`
      ),
      users: [user('u1', `Organizations\\ORG\\ORG DTA Training\\RECORDED.pdf`), user('u2')],
      candidates: [candidate('c1', `${folder}approved.pdf`), candidate('c2', `${folder}declined.pdf`)],
      collisionCandidates: [
        collision('x1', `${folder}decided.pdf`, `${folder}other.pdf`),
        collision('x2', `${folder}undecided.pdf`, `${folder}other.pdf`)
      ]
    },
    added = [{id: 'n1', record: user('u3', `${folder}added.pdf`)}] as unknown as SyncNewUser[];
  assert.deepEqual(
    recordedQueuedPaths(review, new Set(['c1']), added, new Map([['x1', 'incoming']])),
    ['recorded', 'approved', 'added', 'decided'].map(name => `${folder}${name}.pdf`)
  );
  assert.deepEqual(
    recordedQueuedPaths({...review, queuedMoves: undefined}, new Set(['c1']), added, new Map()),
    [],
    'a review with no queued move asks nothing'
  );
});

test('Apply refuses when a queued path has nothing behind it, and stops when one cannot be checked', async () => {
  const none = answered([]);
  assert.equal(await queuedMovesStand(none.request, []), true);
  assert.deepEqual(none.bodies, [], 'no request without a queued path');
  assert.equal(await queuedMovesStand(undefined, ['a']), true, 'a browser folder has no waiting moves');
  const paths = Array.from({length: 12}, (_, index) => `${folder}${index}.pdf`),
    all = answered(paths.map(() => confirmed(true)));
  assert.equal(await queuedMovesStand(all.request, paths), true);
  assert.deepEqual(all.bodies, [
    paths.slice(0, 10).map(path => ({action: 'confirm-move', path})),
    paths.slice(10).map(path => ({action: 'confirm-move', path}))
  ]);
  assert.equal(await queuedMovesStand(answered([confirmed(true), confirmed(false)]).request, ['a', 'b']), false);
  assert.equal(await queuedMovesStand(answered([{ok: true, result: {}}]).request, ['a']), false);
  await assert.rejects(
    queuedMovesStand(answered([{ok: false, error: 'The system folder could not be read.'}]).request, ['a']),
    /could not be read/
  );
  assert.match(queuedMoveGoneMessage, /no longer waiting\. The review was discarded without changing anything\./);
});

test('Apply checks its queued paths before any action, and treats the review as stale when one is gone', () => {
  const apply = section('async function applyVerifiedSync(', 'function resetFilters('),
    check = apply.indexOf('await queuedMovesStand(outlookRequest(pendingSync.systemId),recorded)');
  assert.ok(check > 0);
  for (const action of ['applyConfirmedUserMatches(', 'resolveEvidenceCollision(', 'writeSystemManifest('])
    assert.ok(apply.indexOf(action) > check, `${action} comes after the check`);
  assert.match(
    apply.slice(check),
    /^await queuedMovesStand\(outlookRequest\(pendingSync\.systemId\),recorded\)\)\)\{dropSyncReview\(pendingSync\.systemId\);setModal\(null\);failProcessing\([^;]*;notify\(queuedMoveGoneMessage,'warning',staleSyncReviewTitle\);return;?\}/
  );
});

test('every place that drops a Sync review clears its saved copy, which ends the hold on its moves', () => {
  assert.match(
    page,
    /const dropSyncReview=\(systemId:string\)=>\{pendingSyncBySystem\.current\.delete\(systemId\);setPendingSync\(current=>\(?current\?\.systemId===systemId\?null:current\)?\);void rememberSyncReview\(systemId,null\);?\};/
  );
  const drops = {
    'a stale review at Apply': section('async function applyVerifiedSync(', 'const matchedDiscoveries='),
    'a user deleted with SAAR requests': section('async function saveSaarRequests(', 'async function auditSaarBatch('),
    'a user deleted': section('async function deleteUserRecord(', 'async function openEvidenceLocation(')
  };
  for (const [name, source] of Object.entries(drops)) assert.match(source, /dropSyncReview\(/, name);
  assert.match(
    page,
    /\);dropSyncReview\(previous\.systemId\);const notice=userInformationEditNotice\(/,
    'a user edited'
  );
  // The other places are a finished Apply, a Sync and a change of the system folder, which clear it themselves.
  const memoryOnly = [...page.matchAll(/pendingSyncBySystem\.current\.delete\(([^)]*)\)/g)].map(match =>
    defined(match[1], 'the system id')
  );
  assert.deepEqual(memoryOnly, [
    'systemId', // dropSyncReview
    'replaced.id', // another system folder, after its clear
    'systemId', // a Sync starts, after its clear
    'sourceSystem.id', // a Sync with nothing to review, cleared when it started
    'pendingSync.systemId' // Apply finished, after rememberSyncReview(…, null)
  ]);
});

test('a Sync clears the saved review before its first request and does not start when that fails', () => {
  const start = section('async function syncMapped(', 'await persistSyncJob(h,syncJob);');
  assert.match(
    start,
    /const uncleared=await rememberSyncReview\(systemId,null\);if\(uncleared\)throw syncReviewNotCleared\(uncleared\.error\);const prior=/
  );
  assert.equal(syncReviewNotClearedMessage, 'The saved Sync review could not be cleared. Try again.');
  assert.ok(!start.slice(0, start.indexOf('const uncleared')).includes('commitSyncRuns('));
  const finish = section('const saving=rememberSyncReview(', "setModal('sync-review')");
  assert.match(
    finish,
    /unsaved=forceFull&&\(await saving\);if\(unsaved\)await showOperationalError\(reviewNotSavedMessage/
  );
});

test('a Sync whose clear failed keeps the error that says what to do', () => {
  for (const cause of [
    new SessionLeaseLostError('Another operator has Full Access.'),
    new CommitInProgressError('Commit in progress.'),
    new PortableStorageBusyError('The launcher is busy.')
  ])
    assert.equal(syncReviewNotCleared(cause), cause, 'a lost lease still blocks the session');
  const cause = new Error('The file is locked.'),
    other = syncReviewNotCleared(cause);
  assert.equal(other.message, syncReviewNotClearedMessage);
  assert.equal(other.cause, cause);
});

test('a change of the system folder ends the open review while the old folder and its lease are still held', () => {
  const change = section('async function mapFolder(', 'async function scan(');
  assert.match(
    change,
    /await confirmFolder\(\);if\(replaced\)\{(?:\/\/[^\n]*\n)?if\(!readOnly\)await rememberSyncReview\(replaced\.id,null\);pendingSyncBySystem\.current\.delete\(replaced\.id\);setPendingSync\(null\);?\}/
  );
  const clear = change.indexOf('await rememberSyncReview(replaced.id,null)');
  for (const later of ['releaseLease(replacedRoot', 'releaseLease(leavingRoot', 'systemRoots().delete(replaced.id)'])
    assert.ok(clear > 0 && change.indexOf(later) > clear, later);
  assert.match(change, /pendingSyncBySystem\.current\.has\(leaving\.id\)\?\['Its open Sync review is discarded\./);
});

test('saves and clears of the review keep their order, and a clear that fails is reported', () => {
  const remember = section('const rememberSyncReview=', 'const dropSyncReview=');
  assert.match(remember, /return syncReviewWrites\(systemId,async\(\)=>\{/);
  assert.match(remember, /\.catch\(\(error:unknown\)=>\{/);
  assert.match(remember, /return\{error\};?\}\)/);
  assert.match(
    section('async function discardLastResult(', 'useEffect('),
    /catch\(error\)\{await showOperationalError\('The saved results could not be discarded\.'/
  );
});

const saved = {
  sync: {savedAtUtc: '2026-12-20T10:00:00.000Z', review: {fullRescan: true}} as unknown as SavedSyncReview,
  reconciliation: null
} satisfies SavedLastResults;

test('a saved review that no longer matches the records is cleared when the saved results are read', async () => {
  const calls: string[] = [],
    request = async (action: string, init?: RequestInit) => {
      calls.push(`${init?.method} ${action}`);
      return new Response('{}');
    },
    cleared = await withoutStaleSyncReview(request, saved);
  assert.deepEqual(calls, ['DELETE last-results?kind=sync']);
  assert.equal(cleared.saved.sync, null);
  assert.match(cleared.notice, /^The saved Full Rescan Review from .* was discarded because records changed after/);
  const kept = await withoutStaleSyncReview(async () => {
    throw new Error('locked');
  }, saved);
  assert.deepEqual(kept, {saved, notice: ''}, 'one that cannot be cleared stays listed');
  assert.deepEqual(await withoutStaleSyncReview(request, {sync: null, reconciliation: null}), {
    saved: {sync: null, reconciliation: null},
    notice: ''
  });
  assert.equal(calls.length, 1);
  assert.match(
    section('async function loadLastResults(', 'const rememberSyncReview='),
    /if\(!syncCurrent&&accessModeCanWrite\(accessMode\)&&systems\.some\(item=>item\.id===systemId\)&&!syncInProgress\.current&&!pendingSyncBySystem\.current\.has\(systemId\)\)\(\{saved,notice:stale\}=await withoutStaleSyncReview\(request,saved\)\);/
  );
});

test('a saved review keeps the queued paths and refuses a list that is not one', () => {
  const lists = Object.fromEntries(
      [
        'syncRunIds',
        'systems',
        'users',
        'evidence',
        'externalSharedAdditions',
        'candidates',
        'archiveCandidates',
        'zipCandidates',
        'reworkCandidates',
        'collisionCandidates',
        'newUsers',
        'disabledStatusUpdates',
        'reactivationCandidates',
        'unmatched',
        'rejected',
        'contentDuplicates',
        'identityConflicts'
      ].map(key => [key, []])
    ),
    wire = (queuedMoves?: unknown) => ({
      version: 1,
      kind: 'sync',
      systemId: 'sys-1',
      savedAtUtc: '2026-12-20T10:00:00.000Z',
      savedBy: 'Synthetic Operator',
      baseStateHash: 'a'.repeat(64),
      review: {
        ...lists,
        systemId: 'sys-1',
        fullRescan: true,
        mode: 'full',
        scanned: 1,
        unchanged: 0,
        validated: 1,
        ignored: 0,
        scanDurationMs: 1,
        ...(queuedMoves === undefined ? {} : {queuedMoves})
      }
    });
  assert.ok(decodeSavedSyncReview(wire(), 'sys-1', 'storage-1'), 'older reviews without the field still decode');
  assert.deepEqual(decodeSavedSyncReview(wire(['a.pdf']), 'sys-1', 'storage-1')?.review.queuedMoves, ['a.pdf']);
  for (const bad of ['a.pdf', [7], {}]) assert.equal(decodeSavedSyncReview(wire(bad), 'sys-1', 'storage-1'), null);
});

test('a Commit says how many moves wait for the open review', () => {
  const response = {saved: '2026-12-20T10:00:00.000Z', moves: {applied: 1, held: 2}};
  assert.equal(decodePublishResponse(response).heldMoves, 2);
  assert.equal(decodePublishResponse({saved: response.saved}).heldMoves, undefined);
  assert.equal(heldMovesNote(2), ' 2 file moves wait for the open Sync review.');
  assert.equal(heldMovesNote(1), ' 1 file move waits for the open Sync review.');
  assert.equal(heldMovesNote(0) + heldMovesNote(), '');
  assert.equal(page.split('${heldNote}').length, 3);
});

const artifact = (path: string, sha256?: string) => ({
  kind: 'DTA Training',
  filename: path.split('/').pop() ?? path,
  path,
  ...(sha256 ? {sha256} : {})
});
const one = '1'.repeat(64),
  two = '2'.repeat(64),
  from = 'Organizations/ORG/ORG DoD Cyber Cert/a.pdf',
  to = `${folder}a.pdf`;

test('the records follow a queued organize: the path only, and only in the records of that file', () => {
  const users = [
      {
        id: 'u1',
        artifacts: [artifact('Organizations\\ORG\\ORG DoD Cyber Cert\\A.pdf', one), artifact('other.pdf', one)]
      },
      {id: 'u2', artifacts: [artifact(from, two)]},
      {id: 'u3', artifacts: [artifact(from)]}
    ],
    next = followOrganizedFile(users, from, {path: to, queued: true, hashes: [one]});
  assert.deepEqual(
    next.map(item => item.artifacts.map(entry => [entry.path, entry.filename])),
    [
      [
        [to, users[0]?.artifacts[0]?.filename],
        ['other.pdf', 'other.pdf']
      ],
      [[from, 'a.pdf']],
      [[to, 'a.pdf']]
    ],
    'the record of another file at the path stays, and no filename changes'
  );
  assert.equal(next[1], users[1]);
  const hashed = users.slice(0, 2);
  for (const result of [
    {path: to},
    {path: from, queued: true, collisionPath: to},
    {path: to, queued: true, hashes: ['3'.repeat(64)]}
  ])
    assert.equal(followOrganizedFile(hashed, from, result), hashed, 'made at once, a collision, another file');
  assert.equal(followOrganizedFile(users, 'elsewhere.pdf', {path: to, queued: true}), users, 'an unrecorded file');
});

test('a path-only change is a change of the records, so a run with nothing to review saves it', async () => {
  const hash = async (text: string) => text,
    users = [{...user('u1', from), organization: 'ORG'}] as UserRecord[],
    moved = followOrganizedFile(users, from, {path: to, queued: true}),
    print = (list: UserRecord[]) => recordsFingerprint([], list, [], 'sys-1', hash);
  assert.notEqual(await print(moved), await print(users));
  assert.equal(
    await print(followOrganizedFile(moved, to, {path: from, queued: true, cancelled: true})),
    await print(users)
  );
  const sync = section('async function syncMapped(', 'async function sync(');
  // The organize step changes the working users, from which both the review and the saved records are made.
  const step = sync.indexOf('sourceUsers=followOrganizedFile(sourceUsers,source,result);'),
    next = sync.indexOf('nextUsers=[...baseUsers.filter(u=>u.systemId!==sourceSystem.id),...sourceUsers]');
  assert.ok(step > 0 && next > step);
  assert.match(sync.slice(next), /^[^;]*users:nextUsers,/);
  assert.match(
    sync,
    /const recordsChanged=\(?await recordsFingerprint\(nextSystems,nextUsers,[^;]*\)!==\(?await recordsFingerprint\(baseSystems,baseUsers,[^;]*;if\(recordsChanged\)\{setSystems\(nextSystems\);setUsers\(nextUsers\);await writeSystemManifest\(h,sourceSystem\.id,nextSystems,nextUsers\);?\}/
  );
});

test('a run keeps the last path of each waiting move, and every audit line until it is written', async () => {
  const appended: [string[], string][] = [],
    renamed: string[] = [],
    run = syncRunMoves(
      (item: {path: string}, result: {path: string; queued?: boolean; cancelled?: boolean; collisionPath?: string}) => {
        renamed.push(result.path);
        if (!result.collisionPath) item.path = result.path;
      },
      async (lines, systemId) => {
        appended.push([lines, systemId]);
      }
    ),
    item = {path: 'a'},
    clash = {path: 'c'};
  assert.deepEqual(run.review(), {}, 'no list when nothing waits');
  assert.equal(run.summary(), '');
  run.apply(item, {path: 'b', queued: true});
  run.apply(item, {path: 'd', queued: true});
  run.apply(clash, {path: 'c', collisionPath: 'x', queued: true});
  run.apply({path: 'e'}, {path: 'f'});
  assert.deepEqual(run.review(), {queuedMoves: ['d']});
  assert.equal(run.summary(), ' 1 file move on the system folder waits for Commit.');
  run.archived('compressed');
  run.archived('at once', undefined);
  run.archived('queued', 'saar.zip');
  run.archived('renamed before', 'D');
  assert.deepEqual(run.review(), {queuedMoves: ['d']}, 'an archive is not one that Apply records');
  assert.equal(run.summary(), ' 2 file moves on the system folder wait for Commit.', 'each file once');
  assert.deepEqual(run.audits.splice(0), ['compressed', 'at once', 'queued', 'renamed before']);
  run.apply(item, {path: 'a', queued: true, cancelled: true});
  assert.deepEqual(run.review(), {}, 'a move that was taken back');
  assert.deepEqual(renamed, ['b', 'd', 'c', 'f', 'a']);
  await run.write('sys-1');
  assert.deepEqual(appended, [], 'nothing to write');
  run.audits.push('one', 'two');
  await run.write('sys-1');
  await run.write('sys-1');
  run.audits.push('three');
  await run.write('sys-2');
  assert.deepEqual(appended, [
    [['one', 'two'], 'sys-1'],
    [['three'], 'sys-2']
  ]);
});

test('a name that a move of this run frees at Commit is no collision to decide', () => {
  const run = syncRunMoves(
      (item: {path: string}, result: {path: string; queued?: boolean; cancelled?: boolean; collisionPath?: string}) => {
        if (!result.collisionPath) item.path = result.path;
      },
      async () => undefined
    ),
    first = {path: `${folder}N.pdf`},
    second = {path: `${folder}REWORK_wrong.pdf`, filename: 'wrong.pdf'},
    rows = [
      {filename: 'wrong.pdf', path: second.path.replaceAll('/', '\\'), reason: 'The name is not accepted.'},
      {filename: 'other.pdf', path: 'other.pdf', reason: 'Unreadable.'},
      {filename: 'nowhere.pdf', reason: 'No path.'}
    ],
    waits = (path: string) => run.waitsForName('Filename Normalization', second, path);
  assert.equal(waits(first.path), false, 'nothing moved yet: a collision');
  assert.equal(run.withWaitingNames(rows), rows);
  run.apply(first, {path: first.path, collisionPath: 'x', queued: true});
  assert.equal(waits(first.path), false, 'a move that was not made');
  run.apply(first, {path: `${folder}N2.pdf`, queued: true});
  run.apply(first, {path: `${folder}N3.pdf`, queued: true});
  assert.equal(waits(`${folder}N2.pdf`), false, 'no file has the name in between, so another file took it');
  assert.equal(waits(`${folder}N3.pdf`), false, 'the new name is the other file’s');
  assert.equal(waits(`${folder}n.PDF`.replaceAll('/', '\\')), true);
  assert.deepEqual(run.withWaitingNames(rows), [
    ...rows.slice(1),
    {
      filename: 'REWORK_wrong.pdf',
      path: second.path,
      reason:
        'Another file has the name n.PDF until the next Commit moves it, so this file was left unchanged. After that Commit, the next Full Rescan or the Document Renamer can give this file the name.'
    }
  ]);
  const organized = {path: `${folder}b.pdf`, filename: 'b.pdf'};
  run.archived('a flattened SAAR', `${folder}s.pdf`);
  assert.equal(run.waitsForName('Document-Type Organization', organized, `${folder}s.pdf`), true);
  assert.match(run.withWaitingNames([])[1]?.reason ?? '', /After that Commit, the next Full Rescan can move this file/);
  run.apply(first, {path: `${folder}N.pdf`, queued: true, cancelled: true});
  assert.equal(waits(first.path), false, 'the move was taken back');
  const atOnce = {path: 'old.pdf'};
  run.apply(atOnce, {path: 'new.pdf'});
  assert.equal(waits('old.pdf'), false, 'a move made at once frees its name at once');
});

test('a file that waited for a name and is archived in the same run is not listed as left unchanged', () => {
  const run = syncRunMoves(
      (item: {path: string}, result: {path: string; queued?: boolean}) => {
        item.path = result.path;
      },
      async () => undefined
    ),
    saar = {path: `${folder}N.pdf`},
    flattened = {path: `${folder}B.pdf`, filename: 'B.pdf'},
    other = {path: `${folder}C.pdf`, filename: 'C.pdf'},
    archivedRow = {filename: 'B.pdf', path: `${folder}Archive/B.zip`, reason: 'Flattened SAAR: moved.'};
  run.apply(saar, {path: `${folder}N2.pdf`, queued: true});
  assert.equal(run.waitsForName('Filename Normalization', flattened, `${folder}N.pdf`), true);
  assert.equal(run.waitsForName('Filename Normalization', other, `${folder}N.pdf`), true);
  // The flattened-SAAR step archives the file, at once or at Commit; the page gives the paths as its scan keys.
  run.archived('a flattened SAAR', flattened.path);
  run.gone(new Set([flattened.path.toUpperCase(), 'ORGANIZATIONS/ORG/NEVER WAITED.PDF']));
  assert.deepEqual(
    run.withWaitingNames([archivedRow]).map(row => row.path),
    [archivedRow.path, other.path],
    'the archived file has its archive row only; another waiting file keeps its row'
  );
  run.gone([other.path.replaceAll('/', '\\')]);
  const rows = [archivedRow];
  assert.equal(run.withWaitingNames(rows), rows);
  const sync = section('async function syncMapped(', 'async function sync(');
  assert.match(sync, /saarFields\?\.fillable,run\.archived\);run\.gone\(flattened\.removedPaths\);/);
});

test('the Sync lists a file that waits for a name and makes no collision review or audit line of it', () => {
  const sync = section('async function syncMapped(', 'async function sync(');
  assert.match(
    sync,
    /normalizationCollisionPaths\.add\(incomingPath\);if\(run\.waitsForName\(stage,incoming,targetPath\)\)return false;if\(!collisionDrafts\.some\(/
  );
  assert.match(
    sync,
    /if\(queueCollision\('Document-Type Organization',entry\.item,result\.collisionPath,entry\.item\.filename,entry\.folder\)\)organizationAudits\.push\(`COLLISION REVIEW: /
  );
  // The rows are made after every scan of the run, and have no file handle, so none is offered for Rework.
  const rows = sync.indexOf('scanResult.rejected=run.withWaitingNames(scanResult.rejected).filter(');
  assert.ok(rows > sync.lastIndexOf('scanResult=await scan(') && rows < sync.indexOf('correctionSources:'));
});

test('the automatic steps of a Sync give their queued paths to the review and lose no audit line when it stops', () => {
  const sync = section('async function syncMapped(', 'async function sync(');
  // Clear REWORK, normalize, the Renamer, new-user SAARs and organize.
  assert.equal(sync.split('run.apply(').length - 1, 5);
  // The Renamer's second row for the same file is only renamed on the page.
  assert.equal(sync.split('applyEvidenceRename(').length - 1, 1);
  assert.match(sync, /reworkCandidates,\.\.\.run\.review\(\),/);
  assert.equal(sync.split('await run.write(sourceSystem.id)').length - 1, 3, 'once per group of steps');
  assert.match(sync, /\}finally\{await run\.write\(systemId\);/);
  assert.match(sync, /state:'complete',detail:`\$\{ended\.stopped\}\$\{stopNote\}`\}/);
  assert.equal(sync.split('showOperationalError(`${ended.paused}${stopNote}`,error,systemId,').length - 1, 1);
  assert.equal(sync.split('showOperationalError(`${ended.failed}${stopNote}`,error,systemId)').length - 1, 1);
  assert.deepEqual(syncEndedEarly(false), {
    stopped: 'Sync was stopped. No scan results or record changes were applied.',
    paused: 'Sync paused because Full Access was lost. The saved records were not replaced.',
    failed: 'Sync failed. The saved records were not replaced.',
    refusedPhase: 'Sync not started',
    refused: 'Sync not started. No scan results or record changes were applied.'
  });
  assert.match(sync, /stopNote=isPortableRoot\(h\)\?queuedMovesStopNote:''/);
  // A Full Rescan that starts before a Commit cancels the moves that its settle step covers (local-first PR 9f).
  assert.equal(
    queuedMovesStopNote,
    ' File moves already queued are cancelled or applied at the next Commit, or cancelled before that by a Full Rescan that covers their folder.'
  );
});

// Local-first PR 9f: a Full Rescan starts while file moves wait. The launcher's listings show only the moves it has
// recorded, so the queue of record changes is run and its records are saved before the first request of the run
// (Archive recovery, then the Sync pipeline), as at a Commit and before the run is open. The launcher's part, the settle
// step, is tested in tests/PortableSyncRunCasesTests.cs.
test('a Full Rescan with the launcher records the queued file moves and saves the records before its first request', () => {
  const sync = section('async function syncMapped(', 'async function sync('),
    start = sync.slice(sync.indexOf('try{'), sync.indexOf('throwIfSyncCancelled(controller.signal)'));
  assert.equal(
    start,
    "try{finishLauncherOperation=await startLauncherProtectedOperation();if(forceFull)await requireChecksForFullRescan(h,sessionId);const uncleared=await rememberSyncReview(systemId,null);if(uncleared)throw syncReviewNotCleared(uncleared.error);const prior=pendingSyncBySystem.current.get(systemId);if(prior)await commitSyncRuns(h,prior.syncRunIds);pendingSyncBySystem.current.delete(systemId);setPendingSync(null);await persistSyncJob(h,syncJob);if(forceFull&&isPortableRoot(h)){({systems:baseSystems,users:baseUsers}=await recordQueuedMoves(h,systemId,baseSystems,baseUsers,(done,total,label)=>updateProcessing(queuedMovesPhase,done,total,label,'requests'),()=>(ended=syncEndedEarly(true)),true));const kept=queuedMovesKeptWarning(baseSystems,systemId);if(kept)notify(kept,'warning')}setFullRescanRun(forceFull);const shared=await readManifest(h,controller.signal,true);"
  );
  // Both requests of the run come after it, and the run reads the records that the drain saved.
  const read = sync.indexOf('const shared=await readManifest(h,controller.signal,true);'),
    recovery = sync.indexOf('await restoreActiveArchivedEvidence(h,sourceUsers,');
  assert.ok(read > 0 && read < recovery && recovery < sync.indexOf('const query=`sync-pipeline?'));
  assert.equal(sync.split('recordQueuedMoves(').length - 1, 1);
  // Archive recovery, the first request, says which one organization the Full Rescan covers: the launcher then cancels
  // only the leftover moves from or to that organization's folder (SettleMovesBeforeFullRescan).
  assert.match(sync, /await restoreActiveArchivedEvidence\(h,sourceUsers,controller\.signal,organization\)/);
  assert.match(
    readSource(new URL('../app/evidence-storage.ts', import.meta.url), 'utf8'),
    /portableRequest\(root,'restore-active',\{method:'POST',headers:\{'Content-Type':'application\/json'\},body:JSON\.stringify\(\{items:eligible,\.\.\.\(organization\?\{organization\}:\{\}\)\}\),signal\}\)/
  );
  // The review's fingerprint is taken from the records that the drain saved.
  assert.match(sync, /rememberSyncReview\(sourceSystem\.id,review,baseSystems,baseUsers\)/);
  // The drain says when it saved, so a Sync that ends early does not say that nothing was saved.
  assert.match(
    page,
    /save:async\(saved,savedUsers\)=>\{await writeSystemManifest\(h,systemId,saved,savedUsers,undefined,undefined,true\);onSaved\?\.\(\);setSystems\(saved\);setUsers\(savedUsers\);?\}/
  );
  assert.match(sync, /let finishLauncherOperation:\(\(\)=>void\)\|undefined,ended=syncEndedEarly\(false\);/);
  assert.deepEqual(syncEndedEarly(true), {
    stopped:
      'Sync was stopped. Recording queued file moves ran first and saved the records. No scan results were applied.',
    paused:
      'Sync paused because Full Access was lost. Recording queued file moves ran first and saved the records. After that the saved records were not replaced.',
    failed:
      'Sync failed. Recording queued file moves ran first and saved the records. After that the saved records were not replaced.',
    refusedPhase: 'Sync stopped',
    refused: 'Sync stopped. Recording queued file moves ran first and saved the records. No scan results were applied.'
  });
});

test('a queued request that could not be run stays queued, and the Full Rescan says how many and goes on', () => {
  const queue = (count: number) => [
    {id: 'other', pendingEvidenceMoves: [{}]},
    {id: 'system-1', ...(count ? {pendingEvidenceMoves: Array.from({length: count}, () => ({}))} : {})}
  ];
  assert.equal(queuedMovesKeptWarning(queue(0), 'system-1'), '');
  assert.equal(queuedMovesKeptWarning(queue(2), 'missing'), '');
  assert.equal(
    queuedMovesKeptWarning(queue(1), 'system-1'),
    '1 queued file move request could not be recorded and stays queued for the next Commit or Full Rescan. This Full Rescan continues.'
  );
  assert.equal(
    queuedMovesKeptWarning(queue(3), 'system-1'),
    '3 queued file move requests could not be recorded and stay queued for the next Commit or Full Rescan. This Full Rescan continues.'
  );
});

test('only the launcher leaves the organize step for Commit, and the flattened SAARs it queues are counted', () => {
  const sync = section('async function syncMapped(', 'async function sync('),
    evidence = readSource(new URL('../app/evidence-storage.ts', import.meta.url), 'utf8');
  assert.match(organizingEvidenceDetail(true), /a file on the system folder moves at Commit\. Corrected files/);
  assert.equal(
    organizingEvidenceDetail(false),
    'Moving accepted evidence into document-type folders. Corrected files that pass every rule lose the REWORK marker.'
  );
  assert.match(sync, /organizingEvidenceDetail\(isPortableRoot\(h\)\),'files'/);
  assert.match(sync, /saarFields\?\.fillable,run\.archived\)/);
  assert.match(evidence, /\$\{atCommitSuffix\(\{queued\}\)\}`,queued\?original\.path:undefined\);/);
});

test('a Sync does not start while a Commit or a record change runs, nor a Commit while a Sync runs', () => {
  assert.match(
    page,
    /if\(syncAbort\.current\)return;if\(syncInProgress\.current\|\|publicationBySystem\.current\.has\(systemId\)\)\{notify\(syncBusyMessage,'warning'\);return;?\}const controller=new AbortController\(\);/
  );
  assert.match(
    section('async function commitSession(', 'async function logOff('),
    /if\(syncInProgress\.current\)return;/
  );
});

test('a kept incoming file whose name is free only after the Commit says who finishes the rename', () => {
  const evidence = readSource(new URL('../app/evidence-storage.ts', import.meta.url), 'utf8');
  assert.match(
    evidence,
    /if\(archivedAtCommit&&scanPathKey\(result\.collisionPath\)===scanPathKey\(candidate\.existing\.path\)\)return\{archived,archivedAtCommit,winnerPath:candidate\.incoming\.path,winnerFilename:candidate\.incoming\.filename,followUpError:keptAfterCommitMessage\(candidate\.stage\)\};/
  );
  assert.match(keptAfterCommitMessage('Filename Normalization'), /current name until then;.* or the Document Renamer /);
  const folderOnly = keptAfterCommitMessage('Document-Type Organization');
  assert.match(folderOnly, /stays in its current folder until then; the next Full Rescan after that Commit puts it/);
  assert.doesNotMatch(folderOnly, /Document Renamer|name/);
});

test('the answer of a relabel is read although it gives one hash and not a list', () => {
  const relabel = decodePathMutationResponse('path', 'Evidence reassignment');
  assert.deepEqual(relabel({path: to, filename: 'a.pdf', sha256: one, queued: true}), {
    path: to,
    collision: undefined,
    existing: undefined,
    missing: undefined,
    queued: true,
    cancelled: undefined,
    unrecorded: undefined,
    sha256: undefined
  });
});
