import {readdirSync} from 'node:fs';
import test from 'node:test';
import assert from 'node:assert/strict';

import {auditContinuationPrefix, auditEntryParts} from '../app/application/audit-entry.ts';
import {actionsThatWait, waitsForCommit} from '../app/application/audit-timing.ts';
import {onAuditLinesKept, waitingEntryLimit, writeLauncherAudits} from '../app/application/launcher-audit.ts';
import {planWaitingAuditCheck, waitingAuditCheckDelaysMs} from '../app/components/useWaitingAuditCheck.ts';
import {defined} from './support/defined.ts';
import {readSource} from './support/read-source.ts';

// Which audit lines wait for Commit, and how the page gives them to the launcher. What the launcher does with them is in
// PortableWaitingAuditTests.cs. Synthetic lines only.
const read = (path: string) => readSource(new URL(`../${path}`, import.meta.url), 'utf8');
const atUtc = '2026-12-30T14:05:09.123Z';
type Body = string[] | {atCommit: string[]; atUtc: string};
class Busy extends Error {}

function launcher(answer: (body: Body, call: number) => void = () => undefined) {
  const bodies: Body[] = [];
  let idle = 0;
  const write = (actions: string[], mayWait = true) =>
    writeLauncherAudits({
      actions,
      mayWait,
      atUtc,
      post: async body => {
        bodies.push(body);
        answer(body, bodies.length);
      },
      waitForIdle: async () => {
        idle++;
      },
      isBusy: error => error instanceof Busy
    });
  return {bodies, write, idle: () => idle};
}

/** Every line that is written at once, with what makes it so. A new audit line has to be put here or in audit-timing.ts. */
const atOnce: Record<string, string> = {
  'ACCESS MODE SWITCH': 'a session',
  'ARCHIVE COMPRESSION': 'file work',
  'ARCHIVE PREFLIGHT': 'file work',
  'CLEAR REWORK MARKER': 'file work',
  'COLLISION REVIEW': 'file work',
  'COMMIT LOCAL WORKSPACE': 'a Commit',
  'CROSS-COMPUTER WORKSPACE RECONCILIATION': 'a session',
  'DOCUMENTS WITHOUT A SAVED HASH': 'a check',
  ERROR: 'an error',
  'EXPORT FILTERED USER DIRECTORY CSV': 'an export',
  'EXPORT INDEPENDENT AUDIT RECEIPT': 'an export',
  'EXPORT ORGANIZATION COMPLIANCE CSV': 'an export',
  'EXPORT ORGANIZATION STATUS SNAPSHOT': 'an export',
  'FLATTENED SAAR ARCHIVE': 'file work',
  'FLATTENED SAAR COMPRESSION': 'file work',
  'FULL ACCESS APPLICATION SHUTDOWN': 'a session',
  'FULL ACCESS OPERATOR LOG OFF': 'a session',
  'FULL ACCESS SESSION IDLE': 'a session',
  'FULL ACCESS SESSION START': 'a session',
  'GENERATE COMPLIANCE SNAPSHOT': 'a report',
  'GENERATE RECONCILIATION REPORT': 'a report',
  'MAP SYSTEM FOLDER': 'a session',
  'NON-DESTRUCTIVE RESTORE DRILL': 'a check',
  'NORMALIZE EVIDENCE FILENAME': 'file work',
  'NORMALIZE NEW-USER SAAR': 'file work',
  'PREPARE INDIVIDUAL OUTLOOK DRAFT': 'an Outlook draft',
  'PREPARE ORGANIZATION COMPLIANCE EMAIL': 'an Outlook draft',
  'PREPARE ORGANIZATION NOTICE': 'an Outlook draft',
  'PREPARE OUTLOOK DRAFT BATCH': 'an Outlook draft',
  'READ-ONLY SESSION END': 'a session',
  'READ-ONLY SESSION START': 'a session',
  'RECOVERY CENTER': 'a restore',
  'RESOLVE EVIDENCE COLLISION': 'file work',
  'RESTORE ACTIVE ASSOCIATED EVIDENCE': 'file work',
  'RESTORE BACKUP': 'a restore',
  'SAAR DRAFT PREPARED': 'an Outlook draft',
  'SET UP SYSTEM': 'a session',
  'SYNC DOCUMENT RENAMER': 'file work',
  'SYSTEM FOLDER CHANGE': 'a session',
  'UNACCEPTED FILE FORMAT': 'file work',
  'UNARCHIVE EVIDENCE': 'file work',
  'VERIFY STORAGE': 'a check'
};

test('each line has one time to be written, and every name is in the page', () => {
  const root = new URL('../app/', import.meta.url),
    source = readdirSync(root, {recursive: true, encoding: 'utf8'})
      .filter(path => /\.tsx?$/.test(path) && !path.endsWith('audit-timing.ts'))
      .map(path => read(`app/${path.replaceAll('\\', '/')}`))
      .join('\n');
  // A name that is written differently in the page would be sent to the wrong place.
  for (const name of actionsThatWait) {
    const written = name === 'ADD USER WITH MISSING EVIDENCE OVERRIDE' ? "' WITH MISSING EVIDENCE OVERRIDE'" : name;
    assert.ok(source.includes(written), name);
    assert.equal(waitsForCommit(`${name}: synthetic`), true);
    assert.equal(atOnce[name], undefined, name);
  }
  for (const name of Object.keys(atOnce)) {
    assert.ok(source.includes(name), name);
    assert.equal(waitsForCommit(`${name}: synthetic`), false, name);
  }
  // A line that starts with its name in one literal and is given straight to the audit log needs a decision.
  for (const [, name = ''] of source.matchAll(/appendAudits?\(\[?[`'"]([A-Z][A-Z0-9 -]+[A-Z0-9])(?=:)/g))
    assert.ok(actionsThatWait.has(name) || atOnce[name], `${name} is in neither list`);
  assert.equal(waitsForCommit('EDIT SYSTEM'), false, 'no colon, no name');
  assert.equal(waitsForCommit('EDIT SYSTEM FOLDER: another action'), false, 'the whole name counts');
  assert.equal(waitsForCommit('ERROR: EDIT SYSTEM: failed'), false);
});

test('lines about local work are kept with the time of the work, the others are written at once', async () => {
  const {bodies, write} = launcher();
  await write(['EDIT SYSTEM: one', 'VERIFY STORAGE: two', 'MODIFY USER: three']);
  assert.deepEqual(bodies, [{atCommit: ['EDIT SYSTEM: one', 'MODIFY USER: three'], atUtc}, ['VERIFY STORAGE: two']]);
  const readOnly = launcher();
  await readOnly.write(['EDIT SYSTEM: one', 'VERIFY STORAGE: two'], false);
  assert.deepEqual(readOnly.bodies, [['EDIT SYSTEM: one', 'VERIFY STORAGE: two']], 'nothing waits when nothing may');
});

test('a long line that waits is split to the size the launcher takes, without losing text', async () => {
  const reason = Array.from({length: 1100}, (_, index) => `word${index}`).join(' '),
    {bodies, write} = launcher();
  await write([`APPROVE COMPLIANCE EXCEPTION: Doe, Jane; reason: ${reason}`]);
  const body = defined(bodies[0]);
  assert.ok(!Array.isArray(body));
  assert.ok(body.atCommit.length > 20 && body.atCommit.every(line => line.length <= waitingEntryLimit));
  assert.equal(
    body.atCommit.map((line, index) => (index ? line.slice(auditContinuationPrefix.length) : line)).join(' '),
    `APPROVE COMPLIANCE EXCEPTION: Doe, Jane; reason: ${reason}`
  );
  // Nothing is shortened that would not have been at the size of a line written at once.
  const longest = 'word '.repeat(1800);
  assert.ok(!auditEntryParts(longest).some(line => line.endsWith('(entry shortened)')));
  assert.ok(!auditEntryParts(longest, waitingEntryLimit).some(line => line.endsWith('(entry shortened)')));
  const limit = readSource('portable-launcher/PortableWaitingAudit.cs', 'utf8');
  assert.match(limit, new RegExp(`\\b${waitingEntryLimit}\\b`));
});

test('an older launcher gets the lines to write at once', async () => {
  const {bodies, write} = launcher(body => {
    if (!Array.isArray(body))
      throw new Error(
        'Storage operation audit batch failed. InvalidDataException: The audit batch must be a JSON array.'
      );
  });
  await write(['EDIT SYSTEM: one']);
  assert.deepEqual(bodies.at(-1), ['EDIT SYSTEM: one']);
  assert.match(readSource('portable-launcher/PortableStorage.cs', 'utf8'), /The audit batch must be a JSON array\./);
});

test('a busy launcher is asked again; a refusal is reported after the other lines were tried', async () => {
  const busy = launcher((_, call) => {
    if (call === 1) throw new Busy('busy');
  });
  await busy.write(['EDIT SYSTEM: one']);
  assert.equal(busy.bodies.length, 2);
  assert.equal(busy.idle(), 1);
  const refused = launcher(body => {
    if (!Array.isArray(body)) throw new Error('The disk is full.');
  });
  await assert.rejects(refused.write(['EDIT SYSTEM: one', 'VERIFY STORAGE: two']), /The disk is full\./);
  assert.deepEqual(refused.bodies.at(-1), ['VERIFY STORAGE: two']);
});

test('the change indicator hears of kept lines only', async () => {
  let heard = 0;
  const stop = onAuditLinesKept(() => heard++),
    {write} = launcher();
  await write(['VERIFY STORAGE: two']);
  assert.equal(heard, 0);
  await write(['EDIT SYSTEM: one']);
  assert.equal(heard, 1);
  stop();
  await write(['EDIT SYSTEM: one']);
  assert.equal(heard, 1);
  // The launcher writes left lines within seconds of a start whose checks ended, so it looks more than once, not for ever.
  assert.ok(waitingAuditCheckDelaysMs.length >= 3 && defined(waitingAuditCheckDelaysMs[0]) <= 15_000);
  const page = read('app/page.tsx');
  assert.match(page, /useWaitingAuditCheck\(sessionChangeSummary\.message===auditLinesWaitText\)/);
  assert.match(page, /systemCommitState,waitingAuditCheck\]\);/);
  // A look does not replace the words by "checking": the hook would take that for another state and start again.
  assert.match(
    page,
    /setSessionChangeSummary\(current=>\(?current\.message===auditLinesWaitText\?current:\{state:'checking'\}\)?\);/
  );
  // The hook hears of kept lines, and plans the next look after every look.
  const hook = read('app/components/useWaitingAuditCheck.ts');
  assert.match(hook, /useEffect\(\(\)=>onAuditLinesKept\(\(\)=>setChecks\(count=>count\+1\)\),\[\]\);/);
  assert.match(
    hook,
    /useEffect\(\(\)=>planWaitingAuditCheck\(onlyAuditLines,looks,\(\)=>setChecks\(count=>count\+1\)\),\[onlyAuditLines,checks\]\);return checks/
  );
});

test('while only audit lines wait, the indicator looks again after each delay and then stops', context => {
  context.mock.timers.enable({apis: ['setTimeout']});
  const looks = {current: 0};
  let seen = 0;
  const plan = (only: boolean) => planWaitingAuditCheck(only, looks, () => seen++);
  assert.equal(plan(false), undefined, 'nothing to look for');
  for (const [index, delay] of waitingAuditCheckDelaysMs.entries()) {
    assert.ok(plan(true));
    context.mock.timers.tick(delay - 1);
    assert.equal(seen, index);
    context.mock.timers.tick(1);
    assert.equal(seen, index + 1);
  }
  assert.equal(plan(true), undefined, 'not for ever');
  plan(false);
  const cancel = defined(plan(true));
  cancel();
  context.mock.timers.tick(waitingAuditCheckDelaysMs[0] ?? 0);
  assert.equal(seen, waitingAuditCheckDelaysMs.length, 'a cancelled look does not come');
  assert.ok(plan(true), 'the delays start again after another state');
  context.mock.timers.tick(waitingAuditCheckDelaysMs[0] ?? 0);
  assert.equal(seen, waitingAuditCheckDelaysMs.length + 1);
});

test('the time and the right to wait are taken when the work is done, and a Commit waits for the lines before it', () => {
  const session = read('app/storage-session.ts'),
    page = read('app/page.tsx');
  assert.match(
    session,
    /mayWait=!atOnce&&systemId===__activeSystemId&&__trackerAccessMode!=='read-only';return queueAuditWrite\(systemId\?\?'unmapped',\(\)=>appendAuditsNow\(actions,systemId,mayWait,atUtc\)\)/
  );
  // The browser log has no place to wait: its lines are written at once as before.
  assert.match(
    session,
    /await appendBrowserAudit\(await browserSupportDirectory\(h,'Audit Logs'\),cleanActions,currentActor\(\)\)/
  );
  assert.match(
    page,
    /await auditLinesSettled\(systemId\);throwIfSyncCancelled\(signal\);updateHealth\(systemId,\{status:'saving',message:'Checking for uncommitted/
  );
});

test('a user that could not be saved leaves no line', () => {
  const add = read('app/components/AddUser.tsx'),
    page = read('app/page.tsx');
  assert.match(add, /await onAdd\(record\);warnAuditFailure\(await appendAudit\(`ADD USER/);
  assert.match(
    page,
    /onAdd=\{async u=>\{[^]{0,140}?await writeSystemManifest\(root,u\.systemId,systems,\[\.\.\.latestUsers\.current,u\]\);setUsers\(/
  );
  const save = page.slice(page.indexOf('async function saveUser('));
  assert.ok(save.indexOf('await writeSystemManifest(') < save.indexOf('await appendAudit('));
  assert.ok(save.indexOf('await writeSystemManifest(') > 0);
});
