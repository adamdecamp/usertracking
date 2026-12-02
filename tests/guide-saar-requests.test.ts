import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');

test('the User Guide walks through SAAR Requests with the names the app uses', () => {
  const guide = read('../app/user-guide/page.tsx'),
    list = read('../app/components/SaarRequests.tsx'),
    send = read('../app/components/SaarAccountCreationDrafts.tsx');
  assert.match(guide, /<h3>SAAR Requests<\/h3>/);
  for (const label of [
    'Start from Received SAAR',
    'Add Returned SAARs',
    'Check Ingested SAARs',
    'File Completed SAAR',
    'Close Out'
  ]) {
    assert.ok(guide.includes(`<b>${label}</b>`), `the guide names ${label}`);
    assert.ok(list.includes(label), `${label} is still a button in SAAR Requests`);
  }
  assert.ok(
    guide.includes('<b>Send for Account Creation</b>') && send.includes('<h4>Send for Account Creation</h4>'),
    'the guide and the panel use the same name'
  );
  assert.match(guide, /R\.A\.P\.T\.O\.R\. never signs/);
});
