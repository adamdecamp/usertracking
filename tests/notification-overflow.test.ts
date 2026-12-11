import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';

// Error notices stay until dismissed and stack from the bottom of the screen, so without a height limit a few of
// them push the oldest notice's close button off the top of the window where it cannot be reached.
const css = readSource(new URL('../app/globals.css', import.meta.url), 'utf8'),
  center = readSource(new URL('../app/components/NotificationCenter.tsx', import.meta.url), 'utf8'),
  rule = (selector: string) => {
    const start = css.indexOf(`${selector}{`);
    assert.ok(start >= 0, `${selector} has a rule`);
    return css.slice(start, css.indexOf('}', start));
  };

test('the notification stack fits the window and scrolls, so every close button stays reachable', () => {
  const stack = rule('.notification-center');
  assert.match(stack, /max-height:calc\(100vh-44px\)/);
  assert.match(stack, /overflow-y:auto/);
});

test('a long title or unbroken path cannot push a notice close button past its edge', () => {
  assert.match(rule('.notification>div strong'), /min-width:0;overflow-wrap:anywhere/);
  assert.match(rule('.notification>div button'), /flex-shrink:0/);
  assert.match(rule('.notification p'), /overflow-wrap:anywhere/);
  assert.match(rule('.notification pre'), /overflow-wrap:anywhere/);
});

test('two or more notices offer Dismiss All, which clears every notice at once', () => {
  assert.match(center, /items\.length>1&&<button type="button" className="notification-dismiss-all"/);
  assert.match(center, /onClick=\{\(\)=>\{setItems\(\[\]\);setHeld\(\[\]\)\}\}/);
  assert.match(rule('.notification-dismiss-all'), /pointer-events:auto;position:sticky;top:0/);
});

// A pop-up window scrolls when its content is taller than the screen. Its close button must stay pinned to the top
// instead of scrolling away, and the full-screen gates (session lock, access choice, last logon notice) must scroll
// so their buttons can be reached on a short window.
test('a pop-up window close button stays pinned while its content scrolls', () => {
  assert.match(rule('.modal>.close'), /position:sticky;top:-14px;right:auto;z-index:2;float:right/);
  assert.match(rule('.evidence-modal>.close'), /position:absolute;float:none;margin:0/);
});

test('the session lock, access choice and last logon notice scroll on a short window', () => {
  const gates = rule('.session-lock,.access-mode-gate,.last-logon-notice');
  assert.match(gates, /overflow-y:auto/);
  assert.match(gates, /align-items:safe center/);
  // The shared rule must come after each gate's own place-items, or that shorthand would reset the safe centering.
  const shared = css.indexOf('.session-lock,.access-mode-gate,.last-logon-notice{');
  for (const gate of ['.session-lock{', '.access-mode-gate{', '.last-logon-notice{'])
    assert.ok(css.indexOf(gate) < shared, `${gate} comes before the shared scroll rule`);
});
