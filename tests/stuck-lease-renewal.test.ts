import assert from 'node:assert/strict';
import {test} from 'node:test';
import {leaseRenewedRecently, recentLeaseRenewalMs} from '../app/application/lease-renewal.ts';
import {
  slowLauncherRequestMs,
  slowLauncherRequestNote,
  slowLauncherRequestRepeatMs
} from '../app/application/slow-launcher-requests.ts';
import {leaseRenewAttemptTimeoutMs, portableStorageRequest} from '../app/infrastructure/portable-storage-request.ts';
import {PortableRequestTimeoutError} from '../app/portable-request-utils.ts';
import {readSource} from './support/read-source.ts';

// A user disable failed after five minutes because one lease renewal before the save never got an answer. A renewal
// is answered from the launcher's memory, so a stuck one is now retried quickly, a save right after a background
// renewal skips it, and quick launcher steps that turn slow are recorded so the next occurrence shows where it waited.

const headers = (initial?: HeadersInit) => new Headers(initial);
// A fetch that never answers until the request is stopped, like the stuck renewal.
const stuck = (signal?: AbortSignal | null) =>
  new Promise<Response>((_resolve, reject) =>
    signal?.addEventListener('abort', () => reject(new DOMException('The operation was aborted.', 'AbortError')))
  );

test('a stuck lease renewal is retried on a fresh request instead of waiting five minutes', async () => {
  const original = globalThis.fetch,
    calls: string[] = [];
  globalThis.fetch = async (input, init) => {
    calls.push(String(input));
    return calls.length === 1 ? stuck(init?.signal) : new Response('{"renewed":true}', {status: 200});
  };
  try {
    const started = Date.now(),
      response = await portableStorageRequest({
        systemId: 'storage-1',
        action: 'lease-renew?session=s1',
        init: {method: 'POST'},
        networkWriteTimeoutMs: 600_000,
        launcherHeaders: headers,
        onStart: () => undefined,
        onFinish: () => undefined,
        leaseRenewTimeoutMs: 50
      });
    assert.deepEqual(await response.json(), {renewed: true});
    assert.equal(calls.length, 2);
    assert.ok(
      calls.every(url => url.endsWith('/lease-renew?session=s1')),
      'no operation-status reconciliation'
    );
    assert.ok(Date.now() - started < 5000);
  } finally {
    globalThis.fetch = original;
  }
});

test('a lease renewal that never answers fails as a timeout after its retries, not after five minutes', async () => {
  const original = globalThis.fetch;
  let calls = 0;
  globalThis.fetch = async (_input, init) => {
    calls++;
    return stuck(init?.signal);
  };
  try {
    await assert.rejects(
      portableStorageRequest({
        systemId: 'storage-1',
        action: 'lease-renew?session=s1',
        init: {method: 'POST'},
        networkWriteTimeoutMs: 600_000,
        launcherHeaders: headers,
        onStart: () => undefined,
        onFinish: () => undefined,
        leaseRenewTimeoutMs: 20
      }),
      (error: unknown) =>
        error instanceof PortableRequestTimeoutError && /lease renew within 1 seconds/.test(error.message)
    );
    assert.equal(calls, 5);
  } finally {
    globalThis.fetch = original;
  }
  assert.equal(leaseRenewAttemptTimeoutMs, 15_000);
});

test('other launcher writes keep their single attempt', () => {
  const source = readSource(new URL('../app/infrastructure/portable-storage-request.ts', import.meta.url), 'utf8');
  assert.match(source, /leaseRenewal=method==='POST'&&stage==='lease-renew',/);
  assert.match(source, /retrySafe=leaseRenewal\|\|!!quickStep\|\|\(method==='GET'&&/);
  assert.match(
    source,
    /const timeoutMs=leaseRenewal\?leaseRenewTimeoutMs:quickStep\?\(quickStepTimeoutMs\?\?quickStep\.timeoutMs\):stage==='scan'/
  );
  assert.match(source, /!stage\.startsWith\('lease-'\)&&!init\?\.signal\?\.aborted/);
});

test('a save skips renewing a lease the launcher renewed within the last 90 seconds', () => {
  const now = 1_000_000;
  assert.equal(recentLeaseRenewalMs, 90_000);
  assert.equal(leaseRenewedRecently(now - 60_000, now), true);
  assert.equal(leaseRenewedRecently(now - 90_000, now), false);
  assert.equal(leaseRenewedRecently(undefined, now), false);
  assert.equal(leaseRenewedRecently(now + 5_000, now), false, 'a clock that moved backwards renews');
  const source = readSource(new URL('../app/storage-session.ts', import.meta.url), 'utf8');
  assert.match(
    source,
    /if\(isPortableRoot\(root\)&&leaseRenewedRecently\(leaseRenewedAt\.get\(leaseRenewalKey\(root,sessionId\)\),Date\.now\(\)\)\)return;const result=await renewOrReacquireLease\(root,sessionId\);/,
    'only the Windows launcher, which checks the lease before every save, may skip it'
  );
  assert.match(
    source,
    /if\(isPortableRoot\(root\)\)\{if\(result\.acquired\)leaseRenewedAt\.set\(leaseRenewalKey\(root,sessionId\),Date\.now\(\)\);else leaseRenewedAt\.delete\(leaseRenewalKey\(root,sessionId\)\)\}/
  );
  assert.match(
    source,
    /if\(error instanceof SessionLeaseLostError\)for\(const key of leaseRenewedAt\.keys\(\)\)if\(key\.startsWith\(`\$\{root\.systemId\}\\u0000`\)\)leaseRenewedAt\.delete\(key\);throw error/,
    'a lease the launcher refused is renewed again before the next save'
  );
});

test('a quick launcher step that takes ten seconds or more is described for the error report', () => {
  assert.equal(slowLauncherRequestMs, 10_000);
  assert.equal(slowLauncherRequestRepeatMs, 600_000);
  assert.equal(slowLauncherRequestNote('lease-renew', 9_999, [], 'completed'), undefined);
  assert.equal(
    slowLauncherRequestNote('workspace-publish', 600_000, [], 'completed'),
    undefined,
    'long work is left out'
  );
  assert.equal(slowLauncherRequestNote('error-report', 60_000, [], 'completed'), undefined, 'never records itself');
  assert.equal(
    slowLauncherRequestNote('lease-renew', 17_250, ['state commit', 'audit batch'], 'completed'),
    'The lease renew step finished after 17.3 seconds; it normally takes under a second. Launcher steps already in progress from this window when it started: state commit, audit batch. This entry is a diagnostic record, not a failure.'
  );
  assert.match(
    slowLauncherRequestNote('state-commit', 12_000, [], 'failed') ?? '',
    /^The state commit step failed after 12\.0 seconds; .* No other launcher steps were in progress from this window when it started\./
  );
});

test('every launcher request records a slow quick step once per period, but not a timeout', () => {
  const source = readSource(new URL('../app/storage-session.ts', import.meta.url), 'utf8');
  assert.match(
    source,
    /if\(!note\|\|now-\(slowStepReportedAt\.get\(key\)\?\?-Infinity\)<slowLauncherRequestRepeatMs\)return;slowStepReportedAt\.set\(key,now\);void writeErrorReport\('Slow launcher request \(diagnostic\)\.',note,systemId\)\.catch\(\(\)=>undefined\)/
  );
  assert.match(
    source,
    /alreadyRunning=Array\.from\(activePortableStorageRequests\.values\(\)\),waiting=.*?try\{const response=await portableStorageRequest\(/
  );
  assert.match(
    source,
    /recordSlowLauncherRequest\(root\.systemId,stage,Date\.now\(\)-started,alreadyRunning,'completed'\);return response/
  );
  assert.match(
    source,
    /if\(!\(error instanceof PortableRequestTimeoutError\)\)recordSlowLauncherRequest\(root\.systemId,stage,Date\.now\(\)-started,alreadyRunning,'failed'\)/
  );
});
