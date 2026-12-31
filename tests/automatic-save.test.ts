import assert from 'node:assert/strict';
import {test} from 'node:test';
import {afterAutomaticSave, automaticSaveFailure, automaticSaveRetryLimit} from '../app/application/automatic-save.ts';
import {errorDetail} from '../app/error-utils.ts';
import {portableStorageRequest} from '../app/infrastructure/portable-storage-request.ts';
import {
  LeftCommitJobError,
  portableErrorMessage,
  PortableStorageBusyError,
  SessionLeaseLostError
} from '../app/portable-request-utils.ts';
import {readSource} from './support/read-source.ts';

const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
const launcher = readSource(new URL('../portable-launcher/PortableCommitJobLeftFile.cs', import.meta.url), 'utf8');
/** The launcher's own text, so that the page is tested with what it really receives. */
const text = (name: string) => {
  const found = new RegExp(`const string ${name} = "([^"]+)";`).exec(launcher)?.[1];
  assert.ok(found, name);
  return found;
};
const refusal = text('LeftCommitJobMessage'),
  start = text('LeftCommitStartMessage'),
  note = text('LeftCommitJobStopNote');

async function answered(status: number, body: string) {
  const original = globalThis.fetch;
  globalThis.fetch = () => Promise.resolve(new Response(body, {status}));
  try {
    await portableStorageRequest({
      systemId: 'storage-1',
      action: 'state-commit',
      init: {method: 'POST'},
      networkWriteTimeoutMs: 1000,
      launcherHeaders: initial => new Headers(initial),
      onStart: () => undefined,
      onFinish: () => undefined
    });
  } catch (error) {
    return error;
  } finally {
    globalThis.fetch = original;
  }
  return assert.fail('The request was not refused.');
}

test('a save refused for a left background Commit file waits and does not end the session', async () => {
  for (const body of [refusal, refusal + note]) {
    const error = await answered(409, body);
    assert.ok(error instanceof LeftCommitJobError);
    assert.ok(errorDetail(error).startsWith(body), 'the text comes first, without an error name');
    for (let attempt = 0; attempt < automaticSaveRetryLimit; attempt++) {
      const failure = automaticSaveFailure(error, attempt, false);
      assert.ok(failure.kind === 'wait');
      assert.equal(failure.nextAttempt, attempt + 1);
      assert.ok(failure.session.includes(body));
      assert.equal(afterAutomaticSave(failure.session), '');
    }
    const last = automaticSaveFailure(error, automaticSaveRetryLimit, false);
    assert.ok(last.kind === 'stopped');
    assert.ok(last.session?.includes(body));
    assert.equal(afterAutomaticSave(last.session ?? 'none'), '');
  }
});

test('other automatic save failures are handled as before', async () => {
  const busy = await answered(503, 'Busy.');
  assert.ok(busy instanceof PortableStorageBusyError && !(busy instanceof LeftCommitJobError));
  const waiting = automaticSaveFailure(busy, 3, true);
  assert.ok(waiting.kind === 'wait' && waiting.nextAttempt === 3, 'a running Commit uses up no attempt');
  const stopped = automaticSaveFailure(busy, automaticSaveRetryLimit, false);
  assert.ok(stopped.kind === 'stopped' && stopped.session === undefined);
  for (const error of [await answered(409, 'Another conflict.'), new SessionLeaseLostError(), new Error('Failed.')])
    assert.equal(automaticSaveFailure(error, 0, false).kind, 'blocked');
  assert.equal(afterAutomaticSave('Full Access is active.'), 'Full Access is active.');
});

test('the page blocks the session only when the automatic save cannot be tried again', () => {
  const save = page.slice(page.indexOf('const failure=automaticSaveFailure('), page.indexOf('Automatic save failed.'));
  assert.match(save, /if\(failure\.kind==='wait'\)\{[^}]*\}\);timer=window\.setTimeout\([^]*?return\}/);
  assert.match(save, /if\(failure\.kind==='stopped'\)\{[^]*?return\}/);
  assert.doesNotMatch(save, /setSessionState/);
});

test('the longest launcher text about a left background Commit file is shown whole', () => {
  for (const message of [refusal, start]) {
    const whole = portableErrorMessage(message + note, crypto.randomUUID());
    assert.equal(errorDetail(new Error(whole)), whole, `${whole.length} characters`);
  }
});
