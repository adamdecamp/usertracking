import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');

test('the User Guide walks through SAAR Requests with the names the app uses', () => {
  const guide = read('../app/user-guide/page.tsx'),
    list = read('../app/components/SaarRequests.tsx'),
    send = read('../app/components/SaarAccountCreationDrafts.tsx'),
    actions = read('../app/components/SaarRequestPanel.tsx');
  assert.match(guide, /<h3>SAAR Requests<\/h3>/);
  for (const label of [
    'Start SAAR Request',
    'Start from Signed SAARs',
    'Add Signed Copies',
    'Check Filed SAARs',
    'File on User Record',
    'Add User and File SAAR',
    'Close Out',
    'User Record',
    'New person (no user record yet)',
    'Account Creator Email',
    'Days at Stage',
    'Follow Up'
  ]) {
    assert.ok(guide.includes(`<b>${label}</b>`), `the guide names ${label}`);
    assert.ok(list.includes(label) || actions.includes(label), `${label} is still in SAAR Requests`);
  }
  assert.ok(
    guide.includes('<b>Add Signed Copy</b>') && actions.includes('Add Signed Copy…'),
    'the guide names the per-request button'
  );
  assert.ok(guide.includes('<b>Draft Email for Supervisor / Sponsor signature</b>'));
  assert.match(actions, /'Draft Follow-up':'Draft Email'\} for \$\{saarStageLabels\[stage\]\} signature`/);
  for (const heading of ['Ready for Account Creation', 'Account Creation Follow-ups'])
    assert.ok(
      guide.includes(`<b>${heading}</b>`) && send.includes(`<h3>${heading}</h3>`),
      `the guide and the panel both say ${heading}`
    );
  assert.ok(guide.includes('<b>Each file</b>') && list.includes('Each file ('));
  assert.match(guide, /R\.A\.P\.T\.O\.R\. never signs/);
  // The window's own intro is gone; the guide keeps what it explained.
  assert.match(guide, /the request waits for that organization to return the\s*completed SAAR/);
  assert.match(guide, /removed from <code>System\\SAAR In Progress<\/code> by the next Commit after it ends/);
});
