import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {laterTimestamp} from '../app/session-utils.ts';

const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');

test('Verify Storage keeps the newer local save time instead of the older shared copy', () => {
  const localSave = '2026-11-30T22:20:06.000Z',
    sharedCopy = '2026-11-30T04:16:49.000Z';
  assert.equal(laterTimestamp(localSave, sharedCopy), localSave);
  assert.equal(laterTimestamp(sharedCopy, localSave), localSave);
  assert.equal(laterTimestamp(undefined, sharedCopy), sharedCopy);
  assert.equal(laterTimestamp(localSave, undefined), localSave);
  assert.equal(laterTimestamp('not a time', sharedCopy), sharedCopy);
  assert.match(
    page,
    /lastSaved:laterTimestamp\(storageHealth\[systemId\]\?\.lastSaved,result\.saved\),lastBackup:result\.backup,message:detail\}/
  );
});

test('the User Directory shows an exception end date in the same format as the User Record', () => {
  assert.match(page, /Exception through \{calendarDateLabel\(exception\.expiresOn\)\}/);
  assert.ok(!page.includes('Exception through {exception.expiresOn}'));
});
