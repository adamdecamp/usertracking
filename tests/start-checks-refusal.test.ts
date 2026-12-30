import assert from 'node:assert/strict';
// registerHooks first shipped in Node 22.15.0 (CI and .node-version pin 22.23.3), so this file needs Node 22.15 or later.
import {registerHooks} from 'node:module';
import {test} from 'node:test';
import {
  drainQueuedEvidenceMoves,
  queuedMoveOperations,
  type QueuedMoveStorage
} from '../app/application/commit-preparation.ts';
import {commitFailureWords} from '../app/application/background-commit.ts';
import {editedUserEvidenceReconciliation} from '../app/application/sync-user-match-application.ts';
import {newPendingEvidenceMove, type PendingEvidenceMoveWork} from '../app/domain/pending-evidence-moves.ts';
import type {SystemRecord, UserRecord} from '../app/domain/tracker-models.ts';
import {
  SessionLeaseLostError,
  StartChecksRefusedError,
  StartChecksUnfinishedError
} from '../app/portable-request-utils.ts';
import type {PortableRoot} from '../app/tracker-workflow-types.ts';
import {readSource} from './support/read-source.ts';

// The launcher refuses a change to the system folder until the start-up checks have passed. Such a refusal must not use
// up work that waits in a queue, and a Full Rescan must not begin. The real page modules run here against synthetic
// launcher answers.

// The storage modules use extensionless relative imports (resolved by Next), which Node's ESM loader refuses. Retry such
// imports with .ts; the notices are a React component and are left out. Hooks apply to this test process only.
registerHooks({
  resolve(specifier, context, nextResolve) {
    if (specifier.endsWith('/components/NotificationCenter'))
      return {url: 'data:text/javascript,export const notify=()=>undefined;', format: 'module', shortCircuit: true};
    try {
      return nextResolve(specifier, context);
    } catch (error) {
      if (
        specifier.startsWith('.') &&
        error instanceof Error &&
        'code' in error &&
        error.code === 'ERR_MODULE_NOT_FOUND'
      )
        return nextResolve(`${specifier}.ts`, context);
      throw error;
    }
  }
});
Object.assign(globalThis, {window: globalThis, __trackerSessionId: 'synthetic-session'});
const evidence = await import('../app/evidence-storage.ts'),
  {withStorageMutationTimeout} = await import('../app/system-storage.ts'),
  {afterStartChecks, requireChecksForFullRescan} = await import('../app/storage-session.ts');

const running = 'The start-up checks are still running. Try again when the health line shows they are finished.',
  notFinished =
    'The start-up checks of the system folder have not finished, so this change to the system folder was not made. Select Verify Storage to run the complete check, then try again.',
  finding =
    'A check of the system folder found a problem on 2026-12-30 10:05 UTC: Synthetic records failure. This change to the system folder was not made. Select Verify Storage to run the complete check again.',
  unreadable =
    'The record of the start-up checks kept on this computer could not be read just now, so this change to the system folder was not made. Try again.';

const root: PortableRoot = {kind: 'portable', systemId: 'system-1', name: 'Synthetic'};
type Answer = (action: string) => Response | undefined;
/** Runs work against a launcher that renews the lease and answers every other request with answer. */
async function withLauncher<T>(answer: Answer, work: () => Promise<T>) {
  const original = globalThis.fetch,
    requests: string[] = [];
  globalThis.fetch = async input => {
    const url = input instanceof Request ? input.url : String(input),
      action = url.split('/').at(-1)?.split('?')[0] ?? '';
    requests.push(action);
    return answer(action) ?? Response.json({renewed: true, acquired: true});
  };
  try {
    const result = await work().then(
      value => ({value, error: undefined}),
      (error: unknown) => ({value: undefined, error})
    );
    return {...result, requests};
  } finally {
    globalThis.fetch = original;
  }
}
const isLease = (action: string) => action.startsWith('lease');
const refuse =
  (text: string, status = 409): Answer =>
  action =>
    isLease(action) ? undefined : new Response(text, {status});

const user = (id: string, last: string, filename: string, extra: Partial<UserRecord> = {}): UserRecord => ({
  id,
  systemId: 'system-1',
  organization: 'ORG',
  affiliatedOrganizations: [],
  last,
  first: 'Test',
  middle: '',
  email: `${id}@example.test`,
  disabled: false,
  roles: ['General'],
  privilegedUsernames: [],
  privilegedTypes: [],
  artifacts: [
    {
      kind: 'SAAR',
      filename,
      path: `Organizations/ORG/ORG SAAR/${filename}`,
      sha256: 'a'.repeat(64)
    }
  ],
  ...extra
});
const renamed = user('u1', 'Newname', 'Oldname_Test_(ORG)_GEN_SAAR_05JAN2026.pdf.zip'),
  returned = user('u2', 'Back', 'Back_Test_(ORG)_GEN_SAAR_DISABLED_05JAN2026.pdf.zip'),
  disabled = user('u3', 'Gone', 'Gone_Test_(ORG)_GEN_SAAR_05JAN2026.pdf.zip', {disabled: true}),
  deletedFile = {
    kind: 'SAAR',
    filename: 'Deleted_Test_(ORG)_GEN_SAAR_05JAN2026.pdf.zip',
    path: 'Organizations/ORG/ORG SAAR/Deleted_Test_(ORG)_GEN_SAAR_05JAN2026.pdf.zip'
  },
  deleted = user('u4', 'Deleted', deletedFile.filename);
const queued = (work: PendingEvidenceMoveWork, person: UserRecord) =>
  newPendingEvidenceMove(
    work,
    person,
    'Operator',
    work === 'archive-file'
      ? {file: {kind: 'SAAR', filename: 'Released.pdf.zip', path: 'Organizations/ORG/ORG SAAR/Released.pdf.zip'}}
      : work === 'archive-deleted-user'
        ? {
            user: {
              id: deleted.id,
              organization: 'ORG',
              last: 'Deleted',
              first: 'Test',
              disabled: false,
              artifacts: [deletedFile]
            }
          }
        : {},
    '2026-12-30T10:00:00.000Z'
  );
const kinds: [PendingEvidenceMoveWork, UserRecord][] = [
  ['relabel-user', renamed],
  ['restore-saar', returned],
  ['archive-user', disabled],
  ['archive-file', renamed],
  ['archive-deleted-user', deleted]
];
const storage: QueuedMoveStorage = {
  ...evidence,
  withStorageMutationTimeout,
  editedUserEvidenceReconciliation,
  locateEvidenceForCheck: async () => ({evidence: [], rejected: [], scanned: 0, skippedZips: 0, skippedArchives: 0})
};
/** The step a Commit runs before it publishes, over the real operations. */
const drain = (work: PendingEvidenceMoveWork, person: UserRecord, saved: string[], fullRescan = false) => {
  const system: SystemRecord = {
    id: 'system-1',
    name: 'Synthetic',
    type: 'Test',
    organization: 'ORG',
    archived: false,
    pendingEvidenceMoves: [queued(work, person)]
  };
  return drainQueuedEvidenceMoves({
    systemId: 'system-1',
    systems: [system],
    users: [renamed, returned, disabled],
    operations: () => queuedMoveOperations(root, storage, 'Operator'),
    save: async () => {
      saved.push('records');
    },
    audit: async () => {
      saved.push('audit');
    },
    fullRescan
  });
};

test('a refusal because of the start-up checks uses up no queued request of any kind and saves nothing', async () => {
  for (const [work, person] of kinds)
    for (const text of [running, notFinished, finding, unreadable])
      for (const fullRescan of [false, true]) {
        const saved: string[] = [],
          run = await withLauncher(refuse(text), () => drain(work, person, saved, fullRescan));
        assert.ok(
          run.requests.some(action => !isLease(action)),
          `${work}: a request was sent`
        );
        assert.ok(run.error instanceof StartChecksRefusedError, `${work}: ${text}`);
        assert.ok(run.error.message.startsWith(text));
        assert.deepEqual(saved, [], `${work}: the queue in the records is not touched, so nothing is published`);
      }
});

test('a file that a batch refuses because of the start-up checks stops the Commit too', async () => {
  for (const [text, unfinished] of [
    [running, true],
    [finding, false]
  ] as const) {
    const saved: string[] = [],
      run = await withLauncher(
        action => (action === 'evidence-batch' ? Response.json([{ok: false, error: text}]) : undefined),
        () => drain('archive-user', disabled, saved)
      );
    assert.ok(run.error instanceof StartChecksRefusedError);
    assert.equal(run.error instanceof StartChecksUnfinishedError, unfinished);
    assert.equal(run.error.message, text);
    assert.deepEqual(saved, []);
  }
});

test('a lost lease stops the queued renames as well, and a problem of one file still does not', async () => {
  const saved: string[] = [],
    lost = await withLauncher(refuse('This request needs the exclusive Full Access lease.', 403), () =>
      drain('relabel-user', renamed, saved)
    );
  assert.ok(lost.error instanceof SessionLeaseLostError);
  assert.deepEqual(saved, []);
  const locked = await withLauncher(refuse('The file is in use.', 400), () => drain('relabel-user', renamed, saved));
  assert.equal(locked.error, undefined);
  assert.equal(locked.value?.warnings.length, 1);
  assert.deepEqual(saved, ['records', 'audit']);
});

test('Apply keeps a refused file of a matched user in its review instead of stopping', async () => {
  const run = await withLauncher(refuse(running), () =>
    evidence.relabelUserArtifacts(root, renamed, renamed, new Set())
  );
  assert.equal(run.error, undefined);
  assert.deepEqual(
    run.value?.issues.map(issue => issue.reason),
    [running]
  );
});

test('a Full Rescan does not go on without its Archive recovery step when the launcher refused it', async () => {
  const recover = (answer: Answer) =>
    withLauncher(answer, () => evidence.restoreActiveArchivedEvidence(root, [renamed]));
  for (const text of [running, notFinished, finding])
    assert.ok((await recover(refuse(text))).error instanceof StartChecksRefusedError, text);
  const failed = await recover(refuse('The Archive folder did not answer.', 400));
  assert.equal(failed.error, undefined);
  assert.equal(failed.value?.result.errors.length, 1, 'another failure is listed and the Full Rescan goes on');
});

const report = (state: string, failure: object | null = null) => ({
  state,
  stage: failure ? 'records' : '',
  backup: '',
  filename: '',
  auditEntries: 0,
  backupRecoveryWarning: '',
  failure
});

test('a Full Rescan asks for the state of the checks first and starts only after they have passed', async () => {
  const ask = (startChecks: object | null) =>
      withLauncher(
        () => Response.json({renewed: true, fullAccess: null, startChecks}),
        () => requireChecksForFullRescan(root, 'synthetic-session')
      ),
    verify =
      ' A normal Sync can run now. Select Verify Storage to run the complete check; Full Rescan can start after it passes.';
  const passed = await ask(report('passed'));
  assert.equal(passed.error, undefined);
  assert.deepEqual(passed.requests, ['lease-renew']);
  // A pass of an earlier Full Access session is not taken for this one: the lease is renewed every time.
  for (const [state, words] of [
    [
      report('running'),
      'Full Rescan starts after the start-up checks finish. A normal Sync can run now. Start Full Rescan again when the health line shows that the checks are finished.'
    ],
    [
      report('failed', {stage: 'records', message: 'Synthetic records failure', atUtc: '2026-12-30T10:05:00Z'}),
      `Full Rescan cannot start because a check found a problem in the system folder: Synthetic records failure.${verify}`
    ],
    ...[report('unread'), report('none'), null].map(
      state =>
        [
          state,
          `Full Rescan cannot start because the start-up checks have not been confirmed as passed.${verify}`
        ] as const
    )
  ] as const) {
    const {error, requests} = await ask(state);
    assert.ok(error instanceof StartChecksUnfinishedError, 'told without an error report');
    assert.equal(error.message, words);
    assert.deepEqual(
      requests,
      state ? ['lease-renew'] : ['lease-renew', 'lease-renew'],
      'nothing else is asked of the launcher'
    );
  }
  // After sleep the lease is taken again, and only the renewal after that names the checks.
  let renewals = 0;
  const woken = await withLauncher(
    action =>
      action === 'lease-renew'
        ? Response.json(
            ++renewals === 1
              ? {renewed: false, fullAccess: null, startChecks: null}
              : {renewed: true, fullAccess: null, startChecks: report('passed')}
          )
        : undefined,
    () => requireChecksForFullRescan(root, 'synthetic-session')
  );
  assert.equal(woken.error, undefined);
  assert.deepEqual(woken.requests, ['lease-renew', 'lease-acquire', 'lease-renew']);
});

test('a Commit whose queued file moves are refused waits for running checks and hands them over again', async () => {
  const run = (states: object[], refusal: Error, refusals = 1) => {
    let steps = 0,
      waits = 0;
    return withLauncher(
      () => Response.json({renewed: true, fullAccess: null, startChecks: states.shift()}),
      () =>
        afterStartChecks(
          root,
          'synthetic-session',
          () => (++steps <= refusals ? Promise.reject(refusal) : Promise.resolve('queued')),
          () => waits++,
          undefined,
          1
        )
    ).then(result => ({...result, steps, waits}));
  };
  const refusal = new StartChecksUnfinishedError(running),
    waited = await run([report('running'), report('running'), report('passed')], refusal);
  assert.deepEqual([waited.value, waited.steps, waited.waits], ['queued', 2, 2]);
  const unread = await run([report('running'), report('unread')], refusal);
  assert.equal(unread.error, refusal, 'checks that did not finish keep the refusal');
  assert.equal(unread.steps, 1);
  const again = await run([report('passed')], refusal, 2);
  assert.equal(again.error, refusal, 'refused twice: no endless loop');
  const other = await run([], new Error('offline'));
  assert.deepEqual([other.steps, other.requests], [1, []], 'any other failure is not tried again');
});

test('the page asks before it clears the saved review, the held moves or the queue, and only for a Full Rescan', () => {
  const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8'),
    sync = page.slice(page.indexOf('async function syncMapped('), page.indexOf('async function sync(')),
    asked = sync.indexOf('if(forceFull)await requireChecksForFullRescan(h,sessionId);');
  assert.ok(asked > 0);
  for (const change of [
    'rememberSyncReview(systemId,null)',
    'commitSyncRuns(',
    'pendingSyncBySystem.current.delete(',
    'setPendingSync(null)',
    'persistSyncJob(',
    'recordQueuedMoves(',
    "portableRequest(h,'sync-cache-clear'"
  ])
    assert.ok(sync.indexOf(change) > asked, change);
  // A refused Sync is not told as failed and writes nothing to the health line.
  const refused = sync.slice(sync.indexOf('else if(error instanceof StartChecksRefusedError){'));
  assert.ok(refused.startsWith('else if('));
  const branch = refused.slice(0, refused.indexOf('}else{'));
  assert.match(
    branch,
    /failProcessing\(ended\.refusedPhase,\(await showOperationalError\(ended\.refused,error,systemId\)\)\.message\)/
  );
  assert.doesNotMatch(branch, /updateHealth/);
});

test('Commit Session says that it has not started when the checks refused its queued file moves', () => {
  const kept = {
    phase: 'Commit not started',
    context: 'Commit Session has not started. Your changes and the queued file moves are kept in the local copy.'
  };
  assert.deepEqual(commitFailureWords(new StartChecksUnfinishedError(running)), kept);
  assert.deepEqual(commitFailureWords(new StartChecksRefusedError(finding)), kept);
  assert.deepEqual(commitFailureWords(new Error('offline')), {
    phase: 'Commit Failed',
    context: 'Commit Session failed.'
  });
});
