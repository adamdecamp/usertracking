import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';

const modal = readSource(new URL('../app/components/UserModal.tsx', import.meta.url), 'utf8');

test('the exception form says why nothing is left to except, not that everything is current', () => {
  // Items with an active exception are left out of the list, so an empty list does not mean every item is current.
  assert.match(
    modal,
    /exceptionKinds=newRequired\.filter\(kind=>statusFor\(draft,kind\)!=='Current'&&!exceptionFor\(draft,kind\)\)/
  );
  assert.match(
    modal,
    /newRequired\.some\(kind=>statusFor\(draft,kind\)!=='Current'\)\?'Every required item that is not current already has an active exception\.':'All required artifacts are current; no exception is available to record\.'/
  );
});
