import assert from 'node:assert/strict';
import test from 'node:test';
import {startCommit, type CommitStage} from '../app/application/background-commit-start.ts';
import {failLogOffCommit, finishLogOffCommit, logOffCommitRequest} from '../app/application/log-off-commit.ts';
import {BackgroundCommitFailedError} from '../app/application/background-commit.ts';
import {
  BackgroundCommitRefusedError,
  CommitInProgressError,
  PortableStorageBusyError,
  SessionLeaseLostError
} from '../app/portable-request-utils.ts';

// Background Commit: what commit-start's answer does to the Commit, and Log Off's audit order around it. Only a
// refusal the launcher marked (BackgroundCommitRefusedError) commits in the foreground; every other failure is thrown,
// since a job may already hold the Commit. Synthetic ids and bodies only.
const body = JSON.stringify({database: {systems: []}, csv: 'Email\nsynthetic@example.test'});

function fakeLauncher(commitStart: () => Promise<Response>) {
  const calls: Array<[CommitStage, string]> = [];
  const request = async (stage: CommitStage, sent: string) => {
    calls.push([stage, sent]);
    if (stage === 'workspace-publish') return Response.json({saved: '2026-12-20T10:00:00Z'});
    return commitStart();
  };
  return {calls, request};
}

const refused = () => Promise.reject(new BackgroundCommitRefusedError('Offline Files keeps a copy of this folder.'));
const accepted = () => Promise.resolve(Response.json({accepted: true, handedOff: true, jobId: 'job-1'}, {status: 202}));

test('a marked refusal commits in the foreground once, with the same body, and never counts as handed off', async () => {
  const launcher = fakeLauncher(refused),
    events: string[] = [],
    offered = new Set(['system-a', 'system-b']),
    handedOff = new Set<string>();
  const outcome = await startCommit({
    systemId: 'system-a',
    body,
    background: {
      keepSession: false,
      beforeHandOff: async () => void events.push('beforeHandOff'),
      onHandedOff: () => void events.push('onHandedOff'),
      onRefused: async reason => void events.push(`onRefused:${reason}`)
    },
    request: launcher.request,
    offered,
    handedOff,
    foreground: async publish => {
      events.push('foreground');
      return publish();
    }
  });
  assert.equal(outcome.mode, 'foreground');
  assert.deepEqual(launcher.calls, [
    ['commit-start', body],
    ['workspace-publish', body]
  ]);
  assert.equal(launcher.calls.filter(([stage]) => stage === 'workspace-publish').length, 1);
  assert.deepEqual(events, ['beforeHandOff', 'onRefused:Offline Files keeps a copy of this folder.', 'foreground']);
  assert.deepEqual([...handedOff], []);
  assert.deepEqual([...offered], ['system-b']);
});

test('any other commit-start failure is thrown: no foreground publish, nothing forgotten, no refusal hook', async () => {
  for (const failure of [
    new CommitInProgressError('Commit in progress: publishing.'),
    new SessionLeaseLostError('The exclusive Full Access lease is missing or is owned by another session.'),
    new PortableStorageBusyError('This information system is busy.'),
    new Error('The Full Access session ended while this operation was waiting to begin.'),
    new Error('Storage operation commit start failed. IOException: The background Commit job could not be saved.')
  ]) {
    const launcher = fakeLauncher(() => Promise.reject(failure)),
      events: string[] = [],
      offered = new Set(['system-a']),
      handedOff = new Set<string>();
    await assert.rejects(
      startCommit({
        systemId: 'system-a',
        body,
        background: {
          keepSession: true,
          onHandedOff: () => void events.push('onHandedOff'),
          onRefused: async () => void events.push('onRefused')
        },
        request: launcher.request,
        offered,
        handedOff
      }),
      error => error === failure
    );
    assert.deepEqual(launcher.calls, [['commit-start?keep=1', body]], failure.message);
    assert.deepEqual(events, [], failure.message);
    assert.deepEqual([...offered], ['system-a'], failure.message);
    assert.deepEqual([...handedOff], [], failure.message);
  }
});

test('an accepted commit-start hands off; without a background request only workspace-publish runs', async () => {
  const launcher = fakeLauncher(accepted),
    events: string[] = [],
    handedOff = new Set<string>();
  const outcome = await startCommit({
    systemId: 'system-a',
    body,
    background: {keepSession: true, onHandedOff: () => void events.push(`onHandedOff:${[...handedOff].join()}`)},
    request: launcher.request,
    offered: new Set(['system-a']),
    handedOff
  });
  assert.deepEqual(outcome, {mode: 'background', jobId: 'job-1', keepSession: true});
  assert.deepEqual(launcher.calls, [['commit-start?keep=1', body]]);
  assert.deepEqual(events, ['onHandedOff:system-a']);

  const foreground = fakeLauncher(accepted);
  const plain = await startCommit({
    systemId: 'system-a',
    body,
    request: foreground.request,
    offered: new Set(),
    handedOff: new Set()
  });
  assert.equal(plain.mode, 'foreground');
  assert.deepEqual(foreground.calls, [['workspace-publish', body]]);
});

function logOffHarness() {
  const events: string[] = [];
  const audit = async (line: string) => void events.push(`audit:${line}`);
  const {handOff, request} = logOffCommitRequest(audit, () => events.push('handed-off message'));
  return {events, audit, handOff, request};
}

test('Log Off after a refusal: the attempt line, the refusal line, the foreground LOG OFF line, then the release', async () => {
  const {events, audit, handOff, request} = logOffHarness();
  const launcher = fakeLauncher(refused),
    handedOff = new Set<string>();
  const outcome = await startCommit({
    systemId: 'system-a',
    body,
    background: request,
    request: launcher.request,
    offered: new Set(['system-a']),
    handedOff
  });
  assert.equal(outcome.mode, 'foreground');
  await finishLogOffCommit(handOff, {performed: true, auditSuffix: '', result: {}}, audit, async () => {
    events.push('lease released');
  });
  assert.deepEqual(events, [
    'audit:FULL ACCESS OPERATOR LOG OFF: starting a background Commit of the local workspace on this computer, which releases the shared-folder lock when it finishes',
    'audit:FULL ACCESS OPERATOR LOG OFF: the background Commit did not start (Offline Files keeps a copy of this folder.); committing in the foreground',
    'audit:FULL ACCESS OPERATOR LOG OFF: local workspace published, final shared backup completed, and shared-folder lock released',
    'lease released'
  ]);
  assert.deepEqual(handOff, {attempted: true, started: false, refused: true, failed: false, unreachable: false});
  assert.deepEqual([...handedOff], []);
  assert.deepEqual(
    launcher.calls.map(([stage]) => stage),
    ['commit-start', 'workspace-publish']
  );
});

test('Log Off failures: "did not start" only without a refusal; a started job is neither released nor re-audited', async () => {
  // The foreground publish after a refusal failed: the refusal line already said what happened.
  const afterRefusal = logOffHarness();
  await startCommit({
    systemId: 'system-a',
    body,
    background: afterRefusal.request,
    request: async stage => {
      if (stage === 'workspace-publish') throw new SessionLeaseLostError();
      return refused();
    },
    offered: new Set(),
    handedOff: new Set()
  }).catch(error => failLogOffCommit(afterRefusal.handOff, error, afterRefusal.audit));
  assert.equal(afterRefusal.events.length, 2);
  assert.doesNotMatch(afterRefusal.events.join('\n'), /local changes stay in the local copy/);

  // commit-start failed without a refusal (job state unknown): the "did not start" line follows the attempt.
  const unknown = logOffHarness();
  await startCommit({
    systemId: 'system-a',
    body,
    background: unknown.request,
    request: async () => {
      throw new Error('Storage operation commit start failed.');
    },
    offered: new Set(),
    handedOff: new Set()
  }).catch(error => failLogOffCommit(unknown.handOff, error, unknown.audit));
  assert.equal(unknown.events.length, 2);
  assert.equal(
    unknown.events[1],
    'audit:FULL ACCESS OPERATOR LOG OFF: the background Commit did not start; local changes stay in the local copy'
  );

  // Started: the job writes COMMIT; Log Off adds a line only when it found no changes, and never releases the lease.
  for (const noChanges of [false, true]) {
    const started = logOffHarness();
    await startCommit({
      systemId: 'system-a',
      body,
      background: started.request,
      request: accepted,
      offered: new Set(),
      handedOff: new Set()
    });
    await finishLogOffCommit(
      started.handOff,
      {performed: true, auditSuffix: '', result: {noChanges}},
      started.audit,
      async () => {
        started.events.push('lease released');
      }
    );
    assert.deepEqual(started.events.slice(1), [
      'handed-off message',
      ...(noChanges
        ? [
            'audit:FULL ACCESS OPERATOR LOG OFF: background Commit found no changes to publish; shared-folder lock released'
          ]
        : [])
    ]);
  }
  const failed = logOffHarness();
  failed.handOff.attempted = true;
  failed.handOff.started = true;
  await failLogOffCommit(
    failed.handOff,
    new BackgroundCommitFailedError({outcome: 'stopped', error: ''} as never),
    failed.audit
  );
  assert.equal(failed.handOff.failed, true);
  assert.deepEqual(failed.events, []);
});
