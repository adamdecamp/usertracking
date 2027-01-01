import assert from 'node:assert/strict';
import {test} from 'node:test';
import {
  CommitSaveGuard,
  refusalAfterStoring,
  SaveDuringCommitError,
  savedBeforeCommitMessage
} from '../app/application/commit-save-guard.ts';
import {automaticSaveFailure} from '../app/application/automatic-save.ts';
import {errorDetail} from '../app/error-utils.ts';
import {PortableStorageBusyError} from '../app/portable-request-utils.ts';
import {readSource} from './support/read-source.ts';

// A Commit publishes the records it was given and then loads the published ones. A record saved in between would be
// lost while its audit line is written, so no such save may succeed.
const later = <T>() => {
  let resolve: (value: T) => void = () => undefined,
    reject: (error: Error) => void = () => undefined;
  const promise = new Promise<T>((yes, no) => {
    resolve = yes;
    reject = no;
  });
  return {promise, resolve, reject};
};

test('a Commit runs from its start until its records are loaded, or it failed', async () => {
  const guard = new CommitSaveGuard(),
    first = later<string>(),
    second = later<string>(),
    same = async () => true;
  assert.equal(guard.running('s1'), false);
  const commit = guard.commit('s1', guard.changes(), same, () => first.promise),
    logOff = guard.commit('s1', guard.changes(), same, () => second.promise);
  assert.equal(guard.running('s1'), true, 'from the click on, not from the first request');
  assert.equal(guard.running('s2'), false);
  first.resolve('published');
  assert.equal(await commit, 'published');
  assert.equal(guard.running('s1'), true, 'the Commit of Log Off still runs');
  second.reject(new Error('synthetic failure'));
  await assert.rejects(logOff, /synthetic failure/);
  assert.equal(guard.running('s1'), false);
});

test('a Commit waits for an earlier save and stops when it does not have the saved change', async () => {
  for (const [unchanged, sameRecords, starts] of [
    [false, false, false],
    [false, true, true],
    [true, false, true]
  ] as const) {
    const guard = new CommitSaveGuard(),
      saving = later<{unchanged: boolean}>(),
      save = guard.save('s1', saving.promise);
    let started = false;
    const commit = guard.commit(
        's1',
        guard.changes(),
        async () => sameRecords,
        async () => {
          started = true;
        }
      ),
      outcome = commit.then(
        () => '',
        (error: unknown) => (error instanceof Error ? error.message : 'failed')
      );
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(started, false, 'the save is not finished');
    saving.resolve({unchanged});
    assert.deepEqual(await save, {unchanged});
    assert.equal(await outcome, starts ? '' : savedBeforeCommitMessage);
    assert.equal(started, starts);
    assert.equal(guard.running('s1'), false);
  }
});

test('a save that failed, was on the screen before, or is of another system does not stop a Commit', async () => {
  const guard = new CommitSaveGuard(),
    failing = later<{unchanged: boolean}>(),
    other = later<{unchanged: boolean}>(),
    failed = guard.save('s1', failing.promise),
    elsewhere = guard.save('s2', other.promise);
  await guard.save('s1', Promise.resolve({unchanged: false}));
  const commit = guard.commit(
    's1',
    guard.changes(),
    async () => false,
    async () => 'published'
  );
  failing.reject(new Error('synthetic failure'));
  await assert.rejects(failed, /synthetic failure/);
  assert.equal(await commit, 'published');
  other.resolve({unchanged: false});
  await elsewhere;
});

test('a save that ended between the click and the Commit stops a Commit that does not have it', async () => {
  for (const [unchanged, sameRecords, starts] of [
    [false, false, false],
    [false, true, true],
    [true, false, true]
  ] as const) {
    const guard = new CommitSaveGuard(),
      saving = later<{unchanged: boolean}>(),
      save = guard.save('s1', saving.promise),
      onScreen = guard.changes();
    // Log Off tells the launcher first; the save ends meanwhile and is no longer under way when the Commit begins.
    saving.resolve({unchanged});
    await save;
    let started = false;
    const commit = guard.commit(
      's1',
      onScreen,
      async () => sameRecords,
      async () => {
        started = true;
      }
    );
    if (starts) await commit;
    else await assert.rejects(commit, new Error(savedBeforeCommitMessage));
    assert.equal(started, starts);
    assert.equal(guard.running('s1'), false);
    // The next Commit is of the records on the screen now, which have the change.
    assert.equal(
      await guard.commit(
        's1',
        guard.changes(),
        async () => false,
        async () => 'published'
      ),
      'published'
    );
  }
});

test('no document is stored while a Commit runs, and a later refusal names the stored ones', async () => {
  const guard = new CommitSaveGuard(),
    publishing = later<string>(),
    commit = guard.commit(
      's1',
      guard.changes(),
      async () => true,
      () => publishing.promise
    );
  assert.throws(() => guard.refuseWhileRunning('s1'), SaveDuringCommitError);
  guard.refuseWhileRunning('s2');
  publishing.resolve('published');
  await commit;
  guard.refuseWhileRunning('s1');

  const refused = new SaveDuringCommitError(),
    other = new Error('synthetic failure');
  assert.equal(refusalAfterStoring(other, [{filename: 'one.zip'}]), other);
  assert.equal(errorDetail(refusalAfterStoring(refused, [])), refused.message);
  assert.equal(
    errorDetail(refusalAfterStoring(refused, [], 'add the user again')),
    'A Commit is running, so this change was not saved. When the Commit has finished, add the user again.'
  );
  assert.equal(
    errorDetail(refusalAfterStoring(refused, [{filename: 'one.zip'}, {filename: 'two.zip'}], 'add the user again')),
    'A Commit is running, so this change was not saved. Documents already stored can reach the system folder with the Commit. When it has finished, add the user again with the same documents. Stored: one.zip; two.zip'
  );
});

test('Add User and Update User ask before each document is stored, and say what was stored', () => {
  const page = readSource('app/page.tsx', 'utf8'),
    addUser = readSource('app/components/AddUser.tsx', 'utf8'),
    userModal = readSource('app/components/UserModal.tsx', 'utf8');
  assert.match(page, /beforeStore=\{\(\)=>commitSaves\.refuseWhileRunning\(system\.id\)\} onAdd=/);
  assert.match(
    page,
    /beforeStore=\{\(\)=>commitSaves\.refuseWhileRunning\(activeUser\.systemId\)\} onSave=\{saveUser\}/
  );
  for (const [source, stores] of [
    [addUser, 1],
    [userModal, 2]
  ] as const) {
    assert.equal(source.match(/await storeEvidenceArtifact\(/g)?.length, stores);
    assert.equal(
      source.match(/beforeStore\(\);(?:artifacts\.push\(|replacements\.set\([^,]+,)await storeEvidenceArtifact\(/g)
        ?.length,
      stores
    );
  }
  assert.match(addUser, /refusalAfterStoring\(error,artifacts,'add the user again'\)/);
  assert.match(userModal, /refusalAfterStoring\(error,\[\.\.\.replacements\.values\(\)\]\)/);
});

test('every save of records and every Commit of the page goes through the guard', () => {
  const page = readSource('app/page.tsx', 'utf8'),
    save = page.slice(
      page.indexOf('async function writeSystemManifest('),
      page.indexOf('async function saveRecognitionAliases(')
    ),
    publish = page.slice(
      page.indexOf('async function publishSystemWorkspace('),
      page.indexOf('async function publishRecords(')
    );
  // Refused before anything is shown or sent; records that are saved already need no save.
  assert.match(
    save,
    /ofCommit=false\)\{(?:\/\/[^\n]*\n)*if\(!ofCommit&&commitSaves\.running\(systemId\)\)\{const\{stateHash\}=await systemCommitState\(nextSystems,nextUsers,systemId,nextAliases\);if\(committedStateHashes\.current\.get\(systemId\)!==stateHash\)throw new SaveDuringCommitError\(\);/
  );
  assert.ok(save.indexOf('SaveDuringCommitError') < save.indexOf('updateHealth('));
  assert.match(save, /const result=await\(ofCommit\?saving:commitSaves\.save\(systemId,saving\)\);/);
  assert.equal(page.match(/trackedBackupWrite\(/g)?.length, 1, 'no other save of records');
  assert.match(
    publish,
    /return commitSaves\.commit\(systemId,savedChanges,async\(\)=>\(await systemCommitState\(nextSystems,nextUsers,systemId\)\)\.stateHash===committedStateHashes\.current\.get\(systemId\),async\(\)=>\{const queued=await afterStartChecks\(/
  );
  // The count is read with the records of the render, and the listeners that keep a render's records follow it.
  assert.match(page, /savedChanges=commitSaves\.changes\(\);/);
  assert.equal(page.match(/sessionState,(?:systems,users,)?savedChanges\]\)/g)?.length, 2);
  // The fifth is the save of Log Off while the last Commit writes its copies: it is held to the same records.
  assert.equal(page.match(/\bsavedChanges\b/g)?.length, 5);
  assert.match(
    page,
    /save:\(\)=>commitSaves\.commit\(systemId,savedChanges,async\(\)=>false,\(\)=>writeSystemManifest\(root,systemId,systems,users,undefined,undefined,true\)\)/
  );
  assert.equal(
    page.match(/undefined,undefined,true\)|signal,undefined,true\)/g)?.length,
    3,
    "only the Commit's own saves, and the one Log Off makes under the same guard"
  );
  // The automatic save tries again without using up its attempts while a Commit runs.
  assert.match(
    page,
    /automaticSaveFailure\(error,attempt,commitSaves\.running\(systemId\),lateCopies\.running\(systemId\)\)/
  );
  assert.match(page, /void save\(failure\.nextAttempt\)/);
  const refusal = new SaveDuringCommitError(),
    during = automaticSaveFailure(refusal, 4, true),
    after = automaticSaveFailure(refusal, 4, false);
  assert.ok(during.kind === 'wait' && during.nextAttempt === 4);
  assert.ok(after.kind === 'wait' && after.nextAttempt === 5);
  assert.ok(refusal instanceof PortableStorageBusyError, 'the automatic save waits and tries again');
  assert.equal(errorDetail(refusal), refusal.message, 'the operator reads the sentence only');
  assert.match(refusal.message, /this change was not saved/);
});
