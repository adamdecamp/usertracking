import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';

// The User Guide opens in its own tab; its Return link used to load a second copy of the app there, sharing the launcher session.
const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');

test('Return from the User Guide closes its tab instead of loading a second copy of the app', () => {
  const link = read('../app/components/GuideReturnLink.tsx'),
    guide = read('../app/user-guide/page.tsx');
  assert.match(link, /^'use client';/);
  assert.match(
    link,
    /if\(window\.history\.length>1\)return;event\.preventDefault\(\);window\.close\(\);/,
    'a tab opened for the guide is closed'
  );
  assert.match(
    link,
    /if\(!window\.closed\)setCloseHint\(true\)/,
    'and if the browser refuses, it says to close the tab'
  );
  assert.match(link, /Close this tab to return to \{appName\}\./);
  assert.ok(guide.includes('<GuideReturnLink appName="R.A.P.T.O.R."/>'));
  assert.doesNotMatch(guide, /<a href="\/">/);
});
