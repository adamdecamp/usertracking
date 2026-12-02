import assert from 'node:assert/strict';
import test from 'node:test';
import {readPageSource} from './page-source.ts';

test('the Official Email filter treats an invalid address as missing, like notifications and next steps do', () => {
  const page = readPageSource();
  assert.ok(
    page.includes(
      "emailFilter==='All email statuses'||(emailFilter==='Official Email missing'?!validEmail(u.email.trim()):validEmail(u.email.trim()))"
    )
  );
  assert.ok(
    !page.includes("emailFilter==='Official Email missing'?!u.email.trim()"),
    'a non-empty but invalid address is no longer counted as present'
  );
});
