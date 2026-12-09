import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';

const source = readSource(new URL('../app/components/MessageAutomation.tsx', import.meta.url), 'utf8');

test('notifications count users that no draft can reach', () => {
  assert.match(source, /withoutEmail=notices\.filter\(notice=>!validEmail\(notice\.user\.email\.trim\(\)\)\)\.length/);
  assert.match(source, /\$\{withoutEmail\} without a valid Official Email, not in any draft/);
});

test('each listed user without a valid Official Email is marked Not in a Draft', () => {
  assert.match(source, /\{n\.user\.email\|\|'No Official Email'\}/);
  assert.match(
    source,
    /noticePolicyFor\(policies,n\.user\.organization\)\?<span>Organization Notice<\/span>:\(!validEmail\(n\.user\.email\.trim\(\)\)&&<span>Not in a Draft<\/span>\)/
  );
});

test('a user excluded by an exception shows the same email and organization details as the other rows', () => {
  assert.match(
    source,
    /<small>\{user\.email\|\|'No Official Email'\} · \{user\.organization\} · Exception through \{calendarDateLabel\(item\.expiresOn\)\}<\/small>/
  );
});
