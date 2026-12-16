import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {InputError} from '../app/input-error.ts';
import {readPageSource} from './page-source.ts';

// A typing mistake in Edit User Information (such as an invalid email) used to be reported as an operational failure:
// it was written to the shared daily error report and as an ERROR entry in the audit log.
const page = readPageSource(),
  modal = readSource(new URL('../app/components/UserModal.tsx', import.meta.url), 'utf8');

test('InputError is an Error with its own name', () => {
  const error = new InputError('Enter a valid Official Email address.');
  assert.ok(error instanceof Error);
  assert.equal(error.name, 'InputError');
  assert.equal(error.message, 'Enter a valid Official Email address.');
});

test('user information checks throw InputError', () => {
  for (const check of [
    "throw new InputError('First and Last Name are required and limited to 100 characters.')",
    "throw new InputError('Middle Initial is limited to 20 characters.')",
    "throw new InputError('Select or enter a valid Organization. It is also used as the organization folder name.')",
    'if(!emailResult.allowed)throw new InputError(emailResult.reason)',
    "throw new InputError('Re-enable a disabled user"
  ])
    assert.ok(page.includes(check), check);
});

test('Edit User Information shows an input problem as a warning, without an error report or audit entry', () => {
  assert.match(
    modal,
    /\}catch\(error\)\{if\(error instanceof InputError\)\{notify\(error\.message,'warning','Check the User Information'\);return\}await showOperationalError\(`User information update failed/
  );
});
