import assert from 'node:assert/strict';
import {test} from 'node:test';
import {
  portableStorageRequest,
  quickStepTimeouts,
  timedOutChangeConfirmationMs
} from '../app/infrastructure/portable-storage-request.ts';
import {PortableRequestTimeoutError} from '../app/portable-request-utils.ts';
import {defined} from './support/defined.ts';

// A save that times out may still be applied by the launcher later. The page keeps asking for two minutes, returns
// the saved result when it arrives, and otherwise says plainly whether anything was saved.

const headers = (initial?: HeadersInit) => new Headers(initial);
const stuck = (signal?: AbortSignal | null) =>
  new Promise<Response>((_resolve, reject) =>
    signal?.addEventListener('abort', () => reject(new DOMException('The operation was aborted.', 'AbortError')))
  );
const notYet = () => new Response(JSON.stringify({completed: false}), {status: 200});
const done = (action: string) =>
  new Response(
    JSON.stringify({
      completed: true,
      action,
      completedAtUtc: '2026-12-14T18:00:00.000Z',
      responseAvailable: true,
      response: '{"saved":"2026-12-14T18:00:00.000Z"}'
    }),
    {status: 200}
  );
const request = (action: string, method: string) =>
  portableStorageRequest({
    systemId: 'storage-1',
    action,
    init: {method},
    networkWriteTimeoutMs: 30,
    launcherHeaders: headers,
    onStart: () => undefined,
    onFinish: () => undefined,
    reconciliationPollDelayMs: 5,
    confirmationWaitMs: 300,
    quickStepTimeoutMs: 30
  });

test('a timed-out save that the launcher finishes later is returned as saved', async () => {
  const original = globalThis.fetch;
  let statusReads = 0;
  globalThis.fetch = async (input, init) => {
    if (!String(input).includes('operation-status')) return stuck(init?.signal);
    statusReads++;
    return statusReads < 3 ? notYet() : done('state-commit');
  };
  try {
    const response = await request('state-commit', 'POST');
    assert.equal(response.headers.has('X-RAPTOR-Reconciled-Operation'), true);
    assert.deepEqual(await response.json(), {saved: '2026-12-14T18:00:00.000Z'});
    assert.equal(statusReads, 3, 'a timeout keeps asking past the first answer');
  } finally {
    globalThis.fetch = original;
  }
});

test('a timed-out save the launcher never confirms says it may still be applied', async () => {
  const original = globalThis.fetch;
  globalThis.fetch = async (input, init) =>
    String(input).includes('operation-status') ? notYet() : stuck(init?.signal);
  try {
    await assert.rejects(request('state-commit', 'POST'), (error: unknown) => {
      assert.ok(error instanceof PortableRequestTimeoutError);
      assert.match(
        error.message,
        /^The local Windows launcher did not finish state commit within 1 seconds\. The launcher had not confirmed the change after \d+ more seconds either, so it may still be applied\. Reopen the record to see whether it took before trying again\.$/
      );
      return true;
    });
  } finally {
    globalThis.fetch = original;
  }
  assert.equal(timedOutChangeConfirmationMs, 120_000);
});

test('a timed-out read or lease step says nothing was saved', async () => {
  const original = globalThis.fetch;
  globalThis.fetch = async (_input, init) => stuck(init?.signal);
  try {
    const steps: [action: string, method: string][] = [
      ['lease-acquire?session=s1', 'POST'],
      ['sync-job', 'GET']
    ];
    for (const [action, method] of steps)
      await assert.rejects(request(action, method), (error: unknown) => {
        assert.ok(error instanceof PortableRequestTimeoutError);
        assert.match(error.message, /within \d+ seconds\. Nothing was saved, so it is safe to try again\.$/);
        assert.doesNotMatch(error.message, /operation ID/);
        return true;
      });
  } finally {
    globalThis.fetch = original;
  }
});

test('quick launcher steps get short limits and are retried on a fresh request', async () => {
  assert.deepEqual(quickStepTimeouts, {
    'lease-acquire': {method: 'POST', timeoutMs: 60_000},
    organizations: {method: 'GET', timeoutMs: 60_000},
    'last-logon': {method: 'GET', timeoutMs: 60_000},
    'last-results': {method: 'GET', timeoutMs: 45_000},
    'sync-job': {method: 'GET', timeoutMs: 20_000},
    operators: {method: 'GET', timeoutMs: 20_000},
    'workspace-progress': {method: 'GET', timeoutMs: 20_000},
    'commit-status': {method: 'GET', timeoutMs: 20_000},
    'pending-publication': {method: 'GET', timeoutMs: 60_000}
  });
  const original = globalThis.fetch;
  let calls = 0;
  globalThis.fetch = async (_input, init) => {
    calls++;
    return calls === 1 ? stuck(init?.signal) : new Response('{"job":null}', {status: 200});
  };
  try {
    const response = await request('sync-job', 'GET');
    assert.deepEqual(await response.json(), {job: null});
    assert.equal(calls, 2);
  } finally {
    globalThis.fetch = original;
  }
});

test('writes and long work keep their own limits', () => {
  for (const stage of ['lease-release', 'workspace-status', 'state-commit', 'evidence', 'workspace-publish'])
    assert.equal(Object.hasOwn(quickStepTimeouts, stage), false, stage);
  assert.equal(
    defined(quickStepTimeouts.organizations, 'the organizations limit').method,
    'GET',
    'creating an organization is not a quick step'
  );
});
