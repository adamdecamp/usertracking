import assert from 'node:assert/strict';
import {test} from 'node:test';
import {portableStorageRequest} from '../app/infrastructure/portable-storage-request.ts';
import {
  BackgroundCommitRefusedError,
  CommitInProgressError,
  commitStartRefusedPrefix,
  PortableRequestUnconfirmedError,
  SessionLeaseLostError,
  startChecksRefusal,
  StartChecksUnfinishedError
} from '../app/portable-request-utils.ts';
import {elementAt} from './support/defined.ts';

const headers = (initial?: HeadersInit) => new Headers(initial);

test('reconciles a completed mutating operation after its browser response is lost', async () => {
  const original = globalThis.fetch,
    calls: string[] = [],
    completed: string[] = [];
  globalThis.fetch = async input => {
    const url = String(input);
    calls.push(url);
    if (!url.includes('operation-status')) throw new TypeError('connection lost');
    return new Response(
      JSON.stringify({
        completed: true,
        action: 'workspace-publish',
        completedAtUtc: '2026-10-22T12:00:00.000Z',
        responseAvailable: true,
        response: '{"saved":"2026-10-22T12:00:00.000Z"}'
      }),
      {status: 200}
    );
  };
  try {
    const response = await portableStorageRequest({
      systemId: 'storage-1',
      action: 'workspace-publish',
      init: {method: 'POST'},
      networkWriteTimeoutMs: 1000,
      launcherHeaders: headers,
      onStart: id => completed.push(`start:${id}`),
      onFinish: id => completed.push(`finish:${id}`)
    });
    assert.equal(response.headers.has('X-RAPTOR-Reconciled-Operation'), true);
    assert.deepEqual(await response.json(), {saved: '2026-10-22T12:00:00.000Z'});
    assert.equal(calls.length, 2);
    assert.equal(completed.length, 2);
    assert.equal(elementAt(completed, 0).slice(6), elementAt(completed, 1).slice(7));
  } finally {
    globalThis.fetch = original;
  }
});

test('waits for a known-running Session Commit after its browser response is lost', async () => {
  const original = globalThis.fetch,
    calls: string[] = [];
  let statusReads = 0;
  globalThis.fetch = async input => {
    const url = String(input);
    calls.push(url);
    if (!url.includes('operation-status')) throw new TypeError('connection lost');
    statusReads++;
    return new Response(
      JSON.stringify(
        statusReads === 1
          ? {
              completed: false,
              running: true,
              failed: false,
              action: 'workspace-publish',
              startedAtUtc: new Date().toISOString(),
              message: 'Publishing evidence.'
            }
          : {
              completed: true,
              action: 'workspace-publish',
              completedAtUtc: new Date().toISOString(),
              responseAvailable: true,
              response: '{"saved":"complete"}'
            }
      ),
      {status: 200}
    );
  };
  try {
    const response = await portableStorageRequest({
      systemId: 'storage-1',
      action: 'workspace-publish',
      init: {method: 'POST'},
      networkWriteTimeoutMs: 1000,
      launcherHeaders: headers,
      onStart: () => undefined,
      onFinish: () => undefined,
      reconciliationPollDelayMs: 1
    });
    assert.deepEqual(await response.json(), {saved: 'complete'});
    assert.equal(statusReads, 2);
    assert.equal(calls.length, 3);
  } finally {
    globalThis.fetch = original;
  }
});

test('reports a background Session Commit failure instead of the lost browser response', async () => {
  const original = globalThis.fetch;
  globalThis.fetch = async input =>
    String(input).includes('operation-status')
      ? new Response(
          JSON.stringify({
            completed: false,
            running: false,
            failed: true,
            action: 'workspace-publish',
            startedAtUtc: new Date().toISOString(),
            message: 'Shared publication verification failed.'
          }),
          {status: 200}
        )
      : Promise.reject(new TypeError('connection lost'));
  try {
    await assert.rejects(
      () =>
        portableStorageRequest({
          systemId: 'storage-1',
          action: 'workspace-publish',
          init: {method: 'POST'},
          networkWriteTimeoutMs: 1000,
          launcherHeaders: headers,
          onStart: () => undefined,
          onFinish: () => undefined,
          reconciliationPollDelayMs: 1
        }),
      /Shared publication verification failed/
    );
  } finally {
    globalThis.fetch = original;
  }
});

test('retains exclusive-lease failures as session ownership errors', async () => {
  const original = globalThis.fetch;
  globalThis.fetch = async () =>
    new Response('The exclusive Full Access lease is missing or is owned by another session.', {status: 403});
  try {
    await assert.rejects(
      () =>
        portableStorageRequest({
          systemId: 'storage-1',
          action: 'manifest',
          init: {method: 'POST'},
          networkWriteTimeoutMs: 1000,
          launcherHeaders: headers,
          onStart: () => undefined,
          onFinish: () => undefined
        }),
      SessionLeaseLostError
    );
  } finally {
    globalThis.fetch = original;
  }
});

// A lost connection on an error report the launcher was still writing, or whose status could not be read, may yet be
// in the daily file, so it is reported as unconfirmed. Other requests keep their plain error. Synthetic data only.
async function lostErrorReport(statusReply: () => Promise<Response>, action = 'error-report') {
  const original = globalThis.fetch;
  globalThis.fetch = async input =>
    String(input).includes('operation-status') ? statusReply() : Promise.reject(new TypeError('connection lost'));
  try {
    return await portableStorageRequest({
      systemId: 'storage-1',
      action,
      init: {method: 'POST', body: 'synthetic entry'},
      networkWriteTimeoutMs: 1000,
      launcherHeaders: headers,
      onStart: () => undefined,
      onFinish: () => undefined,
      reconciliationPollDelayMs: 1
    });
  } finally {
    globalThis.fetch = original;
  }
}

test('a lost connection while the launcher reports the change running is unconfirmed', async () => {
  await assert.rejects(
    () =>
      lostErrorReport(async () =>
        Response.json({
          completed: false,
          running: true,
          failed: false,
          action: 'error-report',
          startedAtUtc: new Date().toISOString()
        })
      ),
    (error: unknown) =>
      error instanceof PortableRequestUnconfirmedError &&
      /stopped responding during error report/.test(error.message) &&
      error.cause instanceof Error &&
      error.cause.message === error.message &&
      error.stack === error.cause.stack
  );
});

test('a lost connection whose status cannot be read is unconfirmed', async () => {
  await assert.rejects(
    () => lostErrorReport(async () => new Response('unavailable', {status: 500})),
    PortableRequestUnconfirmedError
  );
});

test('a lost connection the launcher does not know is a plain connection failure', async () => {
  await assert.rejects(
    () => lostErrorReport(async () => Response.json({completed: false, running: false, failed: false})),
    (error: unknown) =>
      error instanceof Error &&
      !(error instanceof PortableRequestUnconfirmedError) &&
      /stopped responding during error report/.test(error.message)
  );
});

test('other lost changes keep their plain connection error whatever the status reply', async () => {
  const plain = (stage: string) => (error: unknown) =>
    error instanceof Error &&
    error.name === 'Error' &&
    !(error instanceof PortableRequestUnconfirmedError) &&
    new RegExp(`stopped responding during ${stage}`).test(error.message);
  await assert.rejects(
    () =>
      lostErrorReport(
        async () =>
          Response.json({
            completed: false,
            running: true,
            failed: false,
            action: 'state-commit',
            startedAtUtc: new Date().toISOString()
          }),
        'state-commit'
      ),
    plain('state commit')
  );
  await assert.rejects(
    () => lostErrorReport(async () => new Response('unavailable', {status: 500}), 'state-commit'),
    plain('state commit')
  );
});

// Background Commit: only a commit-start refusal the launcher marked (409 with commitStartRefusedPrefix, answered before
// any job existed) is a BackgroundCommitRefusedError, so the page may commit in the foreground. Every other answer
// keeps its own error: a running job (409 Commit in progress, also when a saved job is still pending), a lost lease, a
// busy queue, the Full Access session ending in the queue, and a plain 400 after which the job state is unknown.
test('only a marked commit-start refusal is a BackgroundCommitRefusedError; other answers keep their own errors', async () => {
  const original = globalThis.fetch;
  const ask = async (action: string, status: number, text: string) => {
    globalThis.fetch = async () => new Response(text, {status});
    return portableStorageRequest({
      systemId: 'storage-1',
      action,
      init: {method: 'POST'},
      networkWriteTimeoutMs: 1000,
      launcherHeaders: headers,
      onStart: () => undefined,
      onFinish: () => undefined
    }).then(
      () => assert.fail('the refusal was not thrown'),
      (error: unknown) => error
    );
  };
  const refusedOnly = (error: unknown) => error instanceof BackgroundCommitRefusedError;
  try {
    const offline = await ask(
      'commit-start',
      409,
      `${commitStartRefusedPrefix}Offline Files keeps a copy of this folder. R.A.P.T.O.R. commits in the foreground instead. Operation ID: op-1.`
    );
    assert.ok(offline instanceof BackgroundCommitRefusedError);
    // The reason without the mark, for the LOG OFF line.
    assert.equal(
      offline.message,
      'Offline Files keeps a copy of this folder. R.A.P.T.O.R. commits in the foreground instead. Operation ID: op-1.'
    );
    assert.ok(refusedOnly(await ask('commit-start?keep=1', 409, `${commitStartRefusedPrefix}not offered.`)));
    // The mark counts only on commit-start, and only with 409.
    assert.ok(!refusedOnly(await ask('commit-start', 400, `${commitStartRefusedPrefix}not offered.`)));
    assert.ok(!refusedOnly(await ask('workspace-publish', 409, `${commitStartRefusedPrefix}not offered.`)));
    const running = await ask('commit-start', 409, 'Commit in progress: publishing.');
    assert.ok(running instanceof CommitInProgressError && !refusedOnly(running));
    // A 400 whose text mentions a running job is not a refusal: the job state is unknown.
    const pending = await ask(
      'commit-start',
      400,
      'Storage operation commit start failed. InvalidOperationException: Commit in progress: R.A.P.T.O.R. is publishing.'
    );
    assert.ok(pending instanceof Error && !(pending instanceof CommitInProgressError) && !refusedOnly(pending));
    const lease = await ask('commit-start', 403, 'Another operator holds the exclusive Full Access lease.');
    assert.ok(lease instanceof SessionLeaseLostError && !refusedOnly(lease));
    const ended = await ask(
      'commit-start',
      403,
      'The Full Access session ended while this operation was waiting to begin.'
    );
    assert.ok(ended instanceof Error && !(ended instanceof SessionLeaseLostError) && !refusedOnly(ended));
    // Thrown after the job file or the lease hand-off existed: a plain error, never a refusal.
    const afterJob = await ask(
      'commit-start',
      400,
      'Storage operation commit start failed. IOException: The background Commit job could not be saved; the previous job file was kept.'
    );
    assert.ok(afterJob instanceof Error && !refusedOnly(afterJob));
    assert.ok(!refusedOnly(await ask('commit-start', 409, 'That folder choice expired or was already used.')));
    assert.ok(!refusedOnly(await ask('commit-start', 503, 'Busy.')));
    assert.ok(!refusedOnly(await ask('workspace-publish', 400, 'Refused.')));
  } finally {
    globalThis.fetch = original;
  }
});

test('a change refused while the start-up checks run reaches the operator in the launcher words, not as a failure', async () => {
  const original = globalThis.fetch,
    answer = async (text: string, status = 409): Promise<unknown> => {
      globalThis.fetch = async () => new Response(text, {status});
      try {
        await portableStorageRequest({
          systemId: 'storage-1',
          action: 'archive',
          init: {method: 'POST'},
          networkWriteTimeoutMs: 1000,
          launcherHeaders: headers,
          onStart: () => undefined,
          onFinish: () => undefined
        });
        return undefined;
      } catch (error) {
        return error;
      } finally {
        globalThis.fetch = original;
      }
    };
  for (const words of [
    'The start-up checks are still running. Try again when the health line shows they are finished.',
    'The start-up checks of the system folder have not finished, so this change to the system folder was not made. Select Verify to run the complete check, then try again.'
  ]) {
    for (const text of [words, `${words} Operation ID: 0123.`]) {
      const error = await answer(text);
      assert.ok(error instanceof StartChecksUnfinishedError);
      assert.equal(error.message, words, 'no operation number is added');
      assert.deepEqual(startChecksRefusal(error, 'Synthetic archive failed.'), {
        detail: words,
        audit: 'skipped',
        errorReport: '',
        message: `${words}\n\nSynthetic archive failed.`
      });
    }
  }
  // A remembered problem, another refusal, and the same words with another status stay failures with a report.
  for (const [text, status] of [
    ['A check of the system folder found a problem. This change to the system folder was not made.', 409],
    ['The start-up checks are still running.', 500]
  ] as const) {
    const error = await answer(text, status);
    assert.ok(error instanceof Error && !(error instanceof StartChecksUnfinishedError));
    assert.match(error.message, /Operation ID:/);
    assert.equal(startChecksRefusal(error, 'Synthetic archive failed.'), undefined);
  }
});
