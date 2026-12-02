import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');

test('the User Guide names the Sync scopes the way the Sync Scope menu does', () => {
  const guide = read('../app/user-guide/page.tsx'),
    menu = read('../app/components/TrackerViewParts.tsx');
  for (const option of ['One Organization', 'Entire Information System']) {
    assert.match(menu, new RegExp(`>${option}</option>`), `the Sync Scope menu offers ${option}`);
    assert.match(guide, new RegExp(`<b>Sync Scope — ${option}:</b>`), `the guide explains ${option}`);
  }
  assert.ok(
    !guide.includes('Targeted Sync') && !guide.includes('Full System Sync'),
    'the guide must not use scope names the app does not show'
  );
});
