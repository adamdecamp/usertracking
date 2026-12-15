import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';

const modal = readSource(new URL('../app/components/OrganizationsModal.tsx', import.meta.url), 'utf8');

test('a duplicate organization name is reported with the existing folder name', () => {
  // Typing "gov" when GOV exists said "gov already exists"; the message names the folder the operator will find.
  assert.match(
    modal,
    /const existing=organizations\.find\(value=>value\.toUpperCase\(\)===requested\.toUpperCase\(\)\);if\(existing\)\{setMessage\(`\$\{existing\} already exists in the Organizations folder\.`,'error'\);return\}/
  );
});
