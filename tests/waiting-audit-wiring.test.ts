import assert from 'node:assert/strict';
import {test} from 'node:test';
import './support/storage-modules.ts';
import {defined} from './support/defined.ts';

// The real audit functions of app/storage-session.ts against a synthetic launcher: which lines are sent to wait for
// Commit, with which time, and that a Commit waits for the lines given before it.
const {appendAudit, appendAudits, auditLinesSettled, systemRoots, trackerWindow} =
  await import('../app/storage-session.ts');

type Sent = {system: string; body: unknown};
/** Runs work with system-1 open in Full Access; hold, when given, is waited for before a request is answered. */
async function withLauncher(work: (sent: Sent[]) => Promise<void>, hold?: (call: number) => Promise<void> | undefined) {
  const sent: Sent[] = [],
    original = globalThis.fetch,
    session = trackerWindow();
  for (const systemId of ['system-1', 'system-2'])
    systemRoots().set(systemId, {kind: 'portable', systemId, name: 'Synthetic'});
  session.__activeSystemId = 'system-1';
  session.__trackerAccessMode = 'full';
  globalThis.fetch = async (input, init) => {
    const url = input instanceof Request ? input.url : String(input);
    if (!url.includes('/audit-batch')) return Response.json({});
    const body: unknown = JSON.parse(String(init?.body));
    sent.push({system: url.includes('system-2') ? 'system-2' : 'system-1', body});
    await hold?.(sent.length);
    return Response.json({ok: true});
  };
  try {
    await work(sent);
  } finally {
    globalThis.fetch = original;
    systemRoots().clear();
    delete session.__activeSystemId;
    delete session.__trackerAccessMode;
  }
}
const waitingTime = (body: unknown) => {
  assert.ok(typeof body === 'object' && body !== null && 'atUtc' in body && typeof body.atUtc === 'string');
  return Date.parse(body.atUtc);
};

test('a line about local work is sent to wait, and one that is written at once is not', async () => {
  await withLauncher(async sent => {
    const before = Date.now();
    assert.equal(await appendAudit('EDIT SYSTEM: one'), true);
    assert.equal(await appendAudit('VERIFY STORAGE: two'), true);
    const waiting = defined(sent[0]).body,
      time = waitingTime(waiting);
    assert.ok(time >= before && time <= Date.now());
    assert.deepEqual(waiting, {atCommit: ['EDIT SYSTEM: one'], atUtc: new Date(time).toISOString()});
    assert.deepEqual(defined(sent[1]).body, ['VERIFY STORAGE: two']);
  });
});

test('no line waits in Read-Only, for another system, or when the work is in the system folder already', async () => {
  await withLauncher(async sent => {
    await appendAudits(['SESSION COMMIT FILE MOVES: one'], 'system-1', true);
    await appendAudit('EDIT SYSTEM: two', 'system-2');
    trackerWindow().__trackerAccessMode = 'read-only';
    await appendAudit('EDIT SYSTEM: three');
    assert.deepEqual(sent, [
      {system: 'system-1', body: ['SESSION COMMIT FILE MOVES: one']},
      {system: 'system-2', body: ['EDIT SYSTEM: two']},
      {system: 'system-1', body: ['EDIT SYSTEM: three']}
    ]);
  });
});

test('the time and the right to wait are those of the work, and a Commit waits for the lines before it', async () => {
  let answer: () => void = () => undefined;
  const slow = new Promise<void>(resolve => {
    answer = resolve;
  });
  await withLauncher(
    async sent => {
      const first = appendAudit('VERIFY STORAGE: slow'),
        given = Date.now(),
        second = appendAudit('EDIT SYSTEM: behind it'),
        givenBy = Date.now();
      let settled = false;
      const commit = auditLinesSettled('system-1').then(() => {
        settled = true;
        return sent.length;
      });
      // Read-Only opens while the line is still in the queue: it was work of Full Access.
      trackerWindow().__trackerAccessMode = 'read-only';
      await new Promise(resolve => setTimeout(resolve, 60));
      assert.equal(sent.length, 1);
      assert.equal(settled, false);
      answer();
      assert.deepEqual(await Promise.all([first, second]), [true, true]);
      assert.equal(await commit, 2, 'the Commit starts after the line was given to the launcher');
      const time = waitingTime(defined(sent[1]).body);
      assert.ok(time >= given && time <= givenBy, 'not the time the line left the queue');
    },
    call => (call === 1 ? slow : undefined)
  );
});
