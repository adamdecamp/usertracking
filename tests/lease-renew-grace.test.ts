import assert from 'node:assert/strict';
import {test} from 'node:test';
import {
  leaseRenewFailureSuperseded,
  leaseRenewGraceExpired,
  leaseRenewGraceMs,
  leaseRenewGraceRemainingMs,
  leaseRenewalFailureBlocks
} from '../app/application/lease-renewal.ts';
import {leaseRenewAttemptTimeoutMs} from '../app/infrastructure/portable-storage-request.ts';
import {
  PortableRequestTimeoutError,
  PortableStorageBusyError,
  SessionLeaseLostError
} from '../app/portable-request-utils.ts';
import {readSource} from './support/read-source.ts';

// In the field, one lease renewal waited behind a long storage operation on a slow network share and timed out. The
// page then ended Full Access although the launcher still held the lease. A renewal that timed out or found the
// launcher busy is now retried on the next tick until a grace period after the last lease the launcher accepted runs
// out. That point is the start of the accepted request, because the launcher renewed the lease no earlier than that.

const lastSuccess = 1_000_000;
const timeout = new PortableRequestTimeoutError(
  'The local Windows launcher did not finish lease renew within 15 seconds. Nothing was saved, so it is safe to try again.'
);

test('a slow renewal within the grace period keeps the session', () => {
  assert.equal(leaseRenewalFailureBlocks(timeout, lastSuccess, lastSuccess + 70_000), false);
  assert.equal(
    leaseRenewalFailureBlocks(new PortableStorageBusyError('busy'), lastSuccess, lastSuccess + 120_000),
    false
  );
});

test('a slow renewal beyond the grace period blocks the session', () => {
  assert.equal(leaseRenewalFailureBlocks(timeout, lastSuccess, lastSuccess + 160_000), true);
  assert.equal(leaseRenewalFailureBlocks(timeout, lastSuccess, lastSuccess + leaseRenewGraceMs), true);
  assert.equal(
    leaseRenewalFailureBlocks(new PortableStorageBusyError('busy'), lastSuccess, lastSuccess + 160_000),
    true
  );
});

test('a lost lease or any other failure blocks at once', () => {
  assert.equal(
    leaseRenewalFailureBlocks(new SessionLeaseLostError('Full Access is held by Doe_Jane.'), lastSuccess, lastSuccess),
    true
  );
  assert.equal(leaseRenewalFailureBlocks(new Error('Lease renewal failed.'), lastSuccess, lastSuccess + 1_000), true);
  assert.equal(leaseRenewalFailureBlocks('unexpected', lastSuccess, lastSuccess + 1_000), true);
});

test('a clock that moved backwards does not extend the grace period', () => {
  assert.equal(leaseRenewalFailureBlocks(timeout, lastSuccess, lastSuccess - 1), true);
  assert.equal(leaseRenewGraceRemainingMs(lastSuccess, lastSuccess - 1), 0);
});

test('a page without a lease the launcher accepted gets no grace period', () => {
  assert.equal(leaseRenewalFailureBlocks(timeout, undefined, lastSuccess), true);
  assert.equal(leaseRenewGraceExpired(undefined, lastSuccess), true);
  assert.equal(leaseRenewGraceRemainingMs(undefined, lastSuccess), 0);
});

test('the grace deadline is measured from the last accepted lease, not from when a failure arrives', () => {
  assert.equal(leaseRenewGraceRemainingMs(lastSuccess, lastSuccess + 146_250), leaseRenewGraceMs - 146_250);
  assert.equal(leaseRenewGraceRemainingMs(lastSuccess, lastSuccess + leaseRenewGraceMs), 0);
  assert.equal(leaseRenewGraceExpired(lastSuccess, lastSuccess + leaseRenewGraceMs - 1), false);
  assert.equal(leaseRenewGraceExpired(lastSuccess, lastSuccess + leaseRenewGraceMs), true);
});

test('a failure recorded before a newer accepted lease never blocks', () => {
  // A later renewal, a renewal before a save, or a reconnect that the launcher accepted supersedes the failure.
  assert.equal(leaseRenewFailureSuperseded(lastSuccess, lastSuccess + 61_000), true);
  assert.equal(leaseRenewFailureSuperseded(undefined, lastSuccess), true);
  // Until then the failure still counts down from the confirmed lease it was measured from.
  assert.equal(leaseRenewFailureSuperseded(lastSuccess, lastSuccess), false);
  assert.equal(leaseRenewFailureSuperseded(lastSuccess, undefined), false);
  assert.equal(leaseRenewFailureSuperseded(lastSuccess, lastSuccess - 1), false);
});

test('the page stops claiming Full Access before the launcher can drop the lease', () => {
  const launcher = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8'),
    session = readSource(new URL('../app/storage-session.ts', import.meta.url), 'utf8'),
    requests = readSource(new URL('../app/infrastructure/portable-storage-request.ts', import.meta.url), 'utf8'),
    utilities = readSource(new URL('../app/portable-request-utils.ts', import.meta.url), 'utf8');
  const launcherExpiryMs = 3 * 60_000;
  assert.ok(launcher.includes('storage.ExpireLeases(TimeSpan.FromMinutes(3));'));
  // The next renewal starts within one tick of the last accepted lease and gives up after its retry budget: five
  // attempts of the per-attempt timeout with 750 ms doubling backoff between them.
  assert.ok(session.includes('export const leaseRenewMs=60*1000,'));
  assert.ok(utilities.includes('const attempts=retrySafe?5:1,'));
  assert.ok(requests.includes('requestInit,retrySafe,750,timeoutMs)'));
  assert.ok(utilities.includes('seconds?Math.min(10_000,seconds*1000):Math.min(8000,delayMs*Math.pow(2,attempt-1))'));
  const leaseRenewMs = 60_000,
    retryBudgetMs = 5 * leaseRenewAttemptTimeoutMs + 750 * (1 + 2 + 4 + 8);
  assert.equal(retryBudgetMs, 86_250);
  assert.ok(
    leaseRenewMs + retryBudgetMs < leaseRenewGraceMs,
    'a renewal that fails by the end of its retry budget still falls inside the grace period, so the timer decides'
  );
  assert.ok(leaseRenewGraceMs < launcherExpiryMs, 'the timer ends Full Access before the launcher can drop the lease');
  // A launcher that answers busy with Retry-After stretches the backoff to at most 10 seconds; that failure arrives
  // after the grace period, blocks at once, and still arrives before the launcher expiry.
  assert.ok(leaseRenewMs + 5 * leaseRenewAttemptTimeoutMs + 4 * 10_000 < launcherExpiryMs);
  // The grace period starts when the accepted request started, which is no later than the launcher renewed it.
  assert.ok(session.includes('const leaseConfirmedAt=new Map<string,number>();'));
  const acquire = session.slice(
    session.indexOf('export async function acquireLease'),
    session.indexOf('export function leaseHolderMessage')
  );
  assert.ok(acquire.indexOf('const started=Date.now(),') < acquire.indexOf('lease-acquire?session='));
  assert.ok(
    acquire.includes('if(result.acquired)leaseConfirmedAt.set(`${root.systemId}\\u0000${sessionId}`,started);')
  );
  const renew = session.slice(
    session.indexOf('export async function renewLease'),
    session.indexOf('const leaseRenewalKey')
  );
  assert.ok(renew.indexOf('const started=Date.now(),') < renew.indexOf('lease-renew?session='));
  assert.ok(renew.includes('if(result.renewed)leaseConfirmedAt.set(`${root.systemId}\\u0000${sessionId}`,started);'));
});

test('the page blocks on a renewal failure only once the grace decision says so', () => {
  const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
  assert.ok(
    page.includes(
      "import {leaseRenewFailureSuperseded,leaseRenewGraceRemainingMs,leaseRenewalFailureBlocks} from './application/lease-renewal';"
    )
  );
  assert.ok(
    page.includes(
      'const[leaseRenewFailure,setLeaseRenewFailure]=useState<{error:unknown;confirmedAt:number|undefined}|null>(null);'
    )
  );
  // Only a lease the launcher accepted starts the grace period; a page state change does not.
  assert.ok(!page.includes('lastLeaseRenewSuccessAt'));
  const renewal = page.slice(
    page.indexOf('void renewOrReacquireLease(root,sessionId)'),
    page.indexOf('leaseRenewPending.current=false;')
  );
  assert.ok(
    renewal.includes(
      '}else{setLeaseRenewFailure(null);setFullAccessLost(fullAccessLostWarning(lastFullAccessWatch(root,sessionId)));startChecksReported(systemId,lastStartChecks(root,sessionId))}}).catch(async error=>{'
    )
  );
  const failure = renewal.slice(renewal.indexOf('.catch(async error=>{'));
  const grace = failure.indexOf(
    'const confirmedAt=leaseConfirmedAtMs(root,sessionId);if(!leaseRenewalFailureBlocks(error,confirmedAt,Date.now())){setLeaseRenewFailure({error,confirmedAt});return}'
  );
  assert.ok(grace > 0);
  assert.ok(grace < failure.indexOf('syncAbort.current?.abort();'));
  assert.ok(grace < failure.indexOf("setSessionState('blocked');"));
  // A launcher that answers renewed:false (and cannot reacquire) still ends Full Access at once.
  const refused = renewal.slice(0, renewal.indexOf('.catch(async error=>{'));
  assert.ok(refused.includes('if(!result.acquired){if(protectedOperationActive(systemId))return;'));
  assert.ok(refused.includes("setSessionState('blocked');"));
});

test('a timer ends Full Access when the grace period runs out, without waiting for the next renewal answer', () => {
  const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
  const start = page.indexOf(
      "useEffect(()=>{if(!leaseRenewFailure||sessionState!=='active'||accessMode!=='full')return;"
    ),
    deadline = page.slice(start, page.indexOf('},[leaseRenewFailure,accessMode,sessionId,sessionState]);', start));
  assert.ok(start > 0 && deadline.length > 0);
  // Sync or publication defers the check without dropping it, so the block still happens once they finish.
  assert.ok(
    deadline.includes(
      'if(syncInProgress.current||publicationBySystem.current.has(systemId)){timer=setTimeout(check,1000);return}'
    )
  );
  // A lease the launcher accepted since the failure drops it instead of moving the deadline.
  const superseded = deadline.indexOf(
    'if(leaseRenewFailureSuperseded(leaseRenewFailure.confirmedAt,leaseConfirmedAtMs(root,sessionId))){setLeaseRenewFailure(null);return}'
  );
  assert.ok(superseded > 0);
  assert.ok(superseded < deadline.indexOf("setSessionState('blocked')"));
  // Otherwise the timer re-arms until the deadline measured from the failure's confirmed lease has passed.
  assert.ok(
    deadline.includes(
      'const remaining=leaseRenewGraceRemainingMs(leaseRenewFailure.confirmedAt,Date.now());if(remaining>0){timer=setTimeout(check,remaining);return}'
    )
  );
  assert.ok(
    deadline.includes(
      "syncAbort.current?.abort();void reportOperationalError('Full Access could not be renewed.',leaseRenewFailure.error,systemId,"
    )
  );
  // The block drops the failure, so it cannot end the session that a reconnect starts.
  assert.ok(deadline.includes("setLeaseRenewFailure(null);setSessionState('blocked')"));
  assert.ok(
    deadline.includes('timer=setTimeout(check,leaseRenewGraceRemainingMs(leaseRenewFailure.confirmedAt,Date.now()));')
  );
  assert.ok(deadline.includes('return()=>clearTimeout(timer)'));
});

test('only lease renewal skips its operation receipt in the launcher; acquisition and release keep theirs', () => {
  const policy = readSource(new URL('../portable-launcher/LauncherPolicy.cs', import.meta.url), 'utf8');
  const receipts = policy.slice(
    policy.indexOf('internal static bool StorageActionUsesOperationReceipt'),
    policy.indexOf('internal static int StorageQueueWaitMilliseconds')
  );
  assert.ok(receipts.includes('&& !String.Equals(action, "lease-renew", StringComparison.Ordinal);'));
  assert.ok(!receipts.includes('"lease-acquire"'));
  assert.ok(!receipts.includes('"lease-release"'));
});
