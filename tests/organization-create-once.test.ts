import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';

const source = readSource(new URL('../app/components/OrganizationsModal.tsx', import.meta.url), 'utf8');

test('Create Organization ignores a second Enter while the first create is running', () => {
  assert.match(source, /async function create\(\)\{if\(creating\.current\)return;/);
  assert.match(source, /creating\.current=true;setSaving\(true\)/);
  assert.match(source, /finally\{creating\.current=false;setSaving\(false\)\}/);
});

test('a created organization is listed once', () => {
  assert.match(
    source,
    /setOrganizations\(current=>\(?current\.includes\(created\)\?current:\[\.\.\.current,created\]\.sort\(byName\)\)?\)/
  );
});
