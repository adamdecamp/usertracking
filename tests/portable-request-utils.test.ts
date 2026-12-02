import test from 'node:test';
import assert from 'node:assert/strict';
import {
  PortableRequestTimeoutError,
  PortableStorageBusyError,
  SessionLeaseLostError,
  portableActionLabel,
  portableArchiveAction,
  portableErrorMessage,
  portableFetch,
  startPortablePresenceHeartbeat
} from '../app/portable-request-utils.ts';

test('identifies a recoverable busy response without treating it as lost session ownership', () => {
  const error = new PortableStorageBusyError('Storage is busy.');
  assert.equal(error.name, 'PortableStorageBusyError');
  assert.equal(new SessionLeaseLostError().name, 'SessionLeaseLostError');
});

test('keeps launcher failure stages useful without exposing query values', () => {
  assert.equal(portableActionLabel('scan?rules=secret&full=1'), 'scan');
  assert.equal(portableActionLabel('normalize-date?path=Sensitive%20Name.pdf'), 'normalize date');
});

test('always supplies the optional archive filename request value', () => {
  const defaultName = new URLSearchParams(portableArchiveAction('GDMS/User Evidence/file.pdf.zip').split('?')[1]);
  assert.equal(defaultName.get('path'), 'GDMS/User Evidence/file.pdf.zip');
  assert.equal(defaultName.get('filename'), '');
  const collision = new URLSearchParams(portableArchiveAction('GDMS/source.pdf', 'target conflict.pdf').split('?')[1]);
  assert.equal(collision.get('filename'), 'target conflict.pdf');
  assert.equal(collision.get('rework'), '0');
  const reworkCollision = new URLSearchParams(
    portableArchiveAction('GDMS/GDMS Rework/source.pdf', undefined, true).split('?')[1]
  );
  assert.equal(reworkCollision.get('rework'), '1');
});

test('adds an operation ID exactly once to launcher errors', () => {
  assert.equal(portableErrorMessage('Storage failed.', 'abc-123'), 'Storage failed. Operation ID: abc-123.');
  assert.equal(
    portableErrorMessage('Storage failed. Operation ID: abc-123.', 'abc-123'),
    'Storage failed. Operation ID: abc-123.'
  );
});

test('retries a resumable or idempotent launcher request with bounded network backoff', async () => {
  let calls = 0;
  const response = await portableFetch(
    async () => {
      calls++;
      if (calls < 3) throw new TypeError('Failed to fetch');
      return new Response('ok', {status: 200});
    },
    '/api/storage/system/scan',
    'scan?rules=1',
    undefined,
    true,
    0
  );
  assert.equal(response.status, 200);
  assert.equal(calls, 3);
});

test('retries temporary busy and gateway responses for safe reads', async () => {
  let calls = 0;
  const response = await portableFetch(
    async () => {
      calls++;
      if (calls === 1) return new Response('Storage is busy.', {status: 503});
      if (calls === 2) return new Response('Gateway timeout.', {status: 504});
      return new Response('ok', {status: 200});
    },
    '/api/storage/system/manifest',
    'manifest',
    undefined,
    true,
    0
  );
  assert.equal(response.status, 200);
  assert.equal(calls, 3);
});

test('returns the final busy response after the bounded safe-read retry budget', async () => {
  let calls = 0;
  const response = await portableFetch(
    async () => {
      calls++;
      return new Response('Storage is busy.', {status: 503});
    },
    '/api/storage/system/locations',
    'locations',
    undefined,
    true,
    0
  );
  assert.equal(response.status, 503);
  assert.equal(calls, 5);
});

test('does not retry an unsafe launcher write', async () => {
  let calls = 0;
  await assert.rejects(
    () =>
      portableFetch(
        async () => {
          calls++;
          throw new TypeError('Failed to fetch');
        },
        '/api/storage/system/archive',
        'archive?path=private',
        undefined,
        false,
        0
      ),
    /during archive/
  );
  assert.equal(calls, 1);
});

test('preserves cancellation without converting it to a launcher failure', async () => {
  const controller = new AbortController();
  controller.abort();
  await assert.rejects(
    () =>
      portableFetch(
        async () => new Response('unused'),
        '/api/storage/system/scan',
        'scan',
        {signal: controller.signal},
        true,
        0
      ),
    error =>
      error instanceof Error && error.name === 'AbortError' && !/launcher stopped responding/i.test(error.message)
  );
});

test('times out an unresponsive launcher request and aborts its fetch signal', async () => {
  let fetchSignal: AbortSignal | null | undefined;
  await assert.rejects(
    () =>
      portableFetch(
        async (_url, init) => {
          fetchSignal = init?.signal;
          return new Promise<Response>(() => undefined);
        },
        '/api/storage/system/archive',
        'archive',
        undefined,
        false,
        0,
        10
      ),
    error => error instanceof PortableRequestTimeoutError && /within 1 seconds/.test(error.message)
  );
  assert.equal(fetchSignal?.aborted, true);
});

test('keeps a live browser session present without overlapping heartbeat requests', async () => {
  let calls = 0,
    releaseFirst: () => void = () => undefined;
  const first = new Promise<void>(resolve => {
    releaseFirst = resolve;
  });
  const stop = startPortablePresenceHeartbeat(async () => {
    calls++;
    if (calls === 1) await first;
  }, 5);
  await new Promise(resolve => setTimeout(resolve, 18));
  assert.equal(calls, 1);
  releaseFirst();
  await new Promise(resolve => setTimeout(resolve, 18));
  assert.ok(calls >= 2);
  stop();
  const stoppedAt = calls;
  await new Promise(resolve => setTimeout(resolve, 12));
  assert.equal(calls, stoppedAt);
});
