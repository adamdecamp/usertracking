import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {readPageSource} from './page-source.ts';

// With no system folder mapped (a new workstation, or after the folder became unavailable) Log Off used to be disabled,
// leaving the operator no way to end the session except closing the window.
const header = readSource(new URL('../app/components/OperatorDashboardHeader.tsx', import.meta.url), 'utf8'),
  page = readPageSource();

test('Log Off is available while no folder is mapped', () => {
  assert.match(
    header,
    /disabled=\{props\.syncRunning\|\|!\(active\|\|props\.sessionState==='unmapped'\)\} onClick=\{props\.onLogOff\}>Log Off</
  );
  assert.match(page, /if\(sessionState!=='active'&&sessionState!=='unmapped'\)return;/);
});

test('with no folder mapped, Log Off publishes and releases nothing', () => {
  const start = page.indexOf('async function logOff('),
    logOff = page.slice(start, page.indexOf('async function ', start + 10));
  assert.ok(start >= 0);
  assert.match(logOff, /if\(root&&systemId\)\{/, 'publication and lease release need a mapped folder');
});
