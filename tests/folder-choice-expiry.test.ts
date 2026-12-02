import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {readPageSource} from './page-source.ts';

// A chosen folder is held by the launcher for 10 minutes. If a confirmation dialog stays open longer, the final confirm
// is refused and nothing is mapped, so the open session must stay as it was.
const page = readPageSource(),
  start = page.indexOf('async function mapFolder('),
  mapping = page.slice(start, page.indexOf('async function scan(', start));

test('an expired or reused folder choice is refused by the launcher and maps nothing', () => {
  const program = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');
  assert.match(program, /DateTime\.UtcNow - pending\.CreatedUtc <= TimeSpan\.FromMinutes\(10\)/);
  assert.match(program, /That folder choice expired or was already used\. Choose the folder again\./);
});

test('the app treats the folder as accepted only after the launcher confirms it', () => {
  const confirm = mapping.slice(
    mapping.indexOf('const confirmFolder=async()=>{'),
    mapping.indexOf('};', mapping.indexOf('const confirmFolder=async()=>{'))
  );
  assert.ok(
    confirm.indexOf('portableRequest(h,`select-confirm') < confirm.indexOf('accepted=true'),
    'a refused confirm leaves accepted false'
  );
});

test('a switch recorded before an unconfirmed folder is followed by a not-completed entry', () => {
  assert.match(
    mapping,
    /unconfirmedChange=\[replaced\.id,`SYSTEM FOLDER CHANGE NOT COMPLETED: \$\{stored\.name\} was not opened; this computer still opens \$\{replaced\.name\}`\]/
  );
  assert.match(
    mapping,
    /if\(!accepted\)\{\/\*[^*]*\*\/if\(unconfirmedChange\)warnAuditFailure\(await appendAudit\(unconfirmedChange\[1\],unconfirmedChange\[0\]\)\);return\}/
  );
});
