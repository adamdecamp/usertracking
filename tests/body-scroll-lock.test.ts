import assert from 'node:assert/strict';
import test from 'node:test';
import {lockBodyScroll, unlockBodyScroll} from '../app/components/body-scroll-lock.ts';
import {readSource} from './support/read-source.ts';

const page = () => ({style: {overflow: ''}});

test('the scroll bar comes back when stacked windows close in either order', () => {
  for (const [first, second] of [
    ['a', 'b'],
    ['b', 'a']
  ] as const) {
    const body = page();
    lockBodyScroll(body, 'a');
    lockBodyScroll(body, 'b');
    unlockBodyScroll(body, first);
    assert.equal(body.style.overflow, 'hidden', 'still locked while one window is open');
    unlockBodyScroll(body, second);
    assert.equal(body.style.overflow, '', `restored after closing ${first} then ${second}`);
  }
});

test('a window that re-runs its setup under another window does not save "hidden"', () => {
  // The User Record re-runs its effect when Close is disabled during a save, while a confirmation sits on top.
  const body = page();
  lockBodyScroll(body, 'record');
  lockBodyScroll(body, 'confirm');
  unlockBodyScroll(body, 'record');
  lockBodyScroll(body, 'record');
  unlockBodyScroll(body, 'confirm');
  unlockBodyScroll(body, 'record');
  assert.equal(body.style.overflow, '');
});

test('the page keeps its own overflow value and an unknown or repeated close changes nothing', () => {
  const body = {style: {overflow: 'auto'}};
  unlockBodyScroll(body, 'never-opened');
  assert.equal(body.style.overflow, 'auto');
  lockBodyScroll(body, 'a');
  unlockBodyScroll(body, 'a');
  unlockBodyScroll(body, 'a');
  assert.equal(body.style.overflow, 'auto');
});

test('every window uses the shared lock instead of saving the overflow itself', () => {
  const modal = readSource(new URL('../app/components/AccessibleModal.tsx', import.meta.url), 'utf8');
  assert.match(modal, /lockBodyScroll\(document\.body,id\)/);
  assert.match(modal, /unlockBodyScroll\(document\.body,id\)/);
  assert.doesNotMatch(modal, /previousOverflow|document\.body\.style\.overflow/);
});
