import assert from 'node:assert/strict';
import test from 'node:test';
import {readPageSource} from './page-source.ts';

// The 15-minute inactivity timeout counted only clicks and key presses, so an operator reading a long directory or
// report with the mouse wheel was disconnected as idle.
const page = readPageSource();

test('scrolling with the mouse wheel counts as activity for the inactivity timeout', () => {
  assert.match(
    page,
    /document\.addEventListener\('pointerdown',activity\);document\.addEventListener\('keydown',activity\);document\.addEventListener\('wheel',activity,\{passive:true\}\);/
  );
  assert.match(
    page,
    /document\.removeEventListener\('pointerdown',activity\);document\.removeEventListener\('keydown',activity\);document\.removeEventListener\('wheel',activity\)/,
    'and the listener is removed with the others'
  );
});
