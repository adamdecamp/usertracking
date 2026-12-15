import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';

const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');

test('a save with nothing new does not suggest that saved changes were published', () => {
  // A later no-op save replaced "Changes are saved locally" while changes still awaited Commit Session.
  assert.ok(!page.includes("'Local working database is unchanged.'"));
  assert.match(
    page,
    /result\.unchanged\?'No new changes to save\. Changes already saved on this computer reach the system folder at Commit Session or Log Off\.'/
  );
});
