import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';

const panel = readSource(new URL('../app/components/OutlookNeedsAttention.tsx', import.meta.url), 'utf8');

test('fixing the last Needs Attention item still shows its result', () => {
  // The panel used to return nothing once the list was empty, hiding "Copied … Start Daily Sync to review it."
  assert.match(
    panel,
    /if\(!list\|\|!list\.held\.length\)return error\?<p className="restore-warning" role="alert">\{error\}<\/p>:status\?<p className="hint" role="status">\{status\}<\/p>:null;/
  );
});
