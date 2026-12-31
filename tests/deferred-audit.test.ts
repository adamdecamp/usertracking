import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';

// An action taken before the system's folder is mapped, such as setting the system up, used to be dropped from the audit
// log while being reported as written. It is now held and written to the system's log once the folder is mapped.
const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
const session = read('../app/storage-session.ts'),
  storage = read('../app/system-storage.ts');

test('an audit action for a system without a mapped folder is held, not dropped', () => {
  assert.match(session, /export const pendingAudits:\{systemId:string;action:string;atUtc:string\}\[\]=\[\];/);
  assert.match(
    session,
    /if\(!h&&systemId&&cleanActions\.length\)\{pendingAudits\.push\(\.\.\.cleanActions\.map\(action=>\(\{systemId,action,atUtc\}\)\)\);/
  );
  assert.match(
    session,
    /const atUtc=new Date\(\)\.toISOString\(\),[^]*?return queueAuditWrite\(/,
    'the time is taken first'
  );
  assert.match(
    session,
    /if\(pendingAudits\.length>500\)pendingAudits\.splice\(0,pendingAudits\.length-500\)/,
    'the hold is bounded'
  );
});

test('held actions are written to that system’s log, with when they were taken, once its folder is mapped', () => {
  assert.match(
    storage,
    /export async function flushPendingAudits\(systemId:string\)\{if\(!rootFor\(systemId\)\)return;const mine=pendingAudits\.filter\(item=>item\.systemId===systemId\);/
  );
  assert.match(storage, /`\$\{item\.action\} \(taken \$\{item\.atUtc\}, before the system folder was mapped\)`/);
  assert.match(storage, /\)\)pendingAudits\.unshift\(\.\.\.mine\)\}/, 'a failed write keeps them for the next mapping');
  assert.match(
    storage,
    /export async function flushPendingErrorReports\(systemId:string\)\{void flushPendingAudits\(systemId\);/,
    'every place that maps or restores a folder already calls this'
  );
});
