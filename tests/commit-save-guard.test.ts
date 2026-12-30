import assert from 'node:assert/strict';
import {test} from 'node:test';
import {
  CommitSaveGuard,
  SaveDuringCommitError,
  savedBeforeCommitMessage
} from '../app/application/commit-save-guard.ts';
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
  const commit = guard.commit('s1', same, () => first.promise),
    logOff = guard.commit('s1', same, () => second.promise);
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

test('a save that failed, ended before, or is of another system does not stop a Commit', async () => {
  const guard = new CommitSaveGuard(),
    failing = later<{unchanged: boolean}>(),
    other = later<{unchanged: boolean}>(),
    failed = guard.save('s1', failing.promise),
    elsewhere = guard.save('s2', other.promise);
  await guard.save('s1', Promise.resolve({unchanged: false}));
  const commit = guard.commit(
    's1',
    async () => false,
    async () => 'published'
  );
  failing.reject(new Error('synthetic failure'));
  await assert.rejects(failed, /synthetic failure/);
  assert.equal(await commit, 'published');
  other.resolve({unchanged: false});
  await elsewhere;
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
    /return commitSaves\.commit\(systemId,async\(\)=>\(await systemCommitState\(nextSystems,nextUsers,systemId\)\)\.stateHash===committedStateHashes\.current\.get\(systemId\),async\(\)=>\{const queued=await afterStartChecks\(/
  );
  assert.equal(
    page.match(/undefined,undefined,true\)|signal,undefined,true\)/g)?.length,
    2,
    "only the Commit's own saves"
  );
  // The automatic save tries again without using up its attempts while a Commit runs.
  assert.match(page, /void save\(commitSaves\.running\(systemId\)\?attempt:attempt\+1\)/);
  const refusal = new SaveDuringCommitError();
  assert.ok(refusal instanceof PortableStorageBusyError, 'the automatic save waits and tries again');
  assert.equal(errorDetail(refusal), refusal.message, 'the operator reads the sentence only');
  assert.match(refusal.message, /this change was not saved/);
});
