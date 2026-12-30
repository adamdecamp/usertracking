import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';

// The launcher's verify handler reads a required `audit` query value. Verify Storage (a manual check) sent none, so every
// manual verification failed with "A required request value is missing".
const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');

test('manual Verify Storage sends the audit value the launcher requires', () => {
  assert.match(
    read('../portable-launcher/Program.cs'),
    /action == "verify" && parts\[0\] == "GET"\) response = storage\.VerifyLatest\(systemId, QueryValue\(target, "logical"\), String\.Equals\(QueryValue\(target, "audit"\), "startup", StringComparison\.Ordinal\)\);/,
    'the launcher requires audit and treats only "startup" as a startup check'
  );
  assert.match(
    read('../app/system-storage.ts'),
    /verify\?logical=\$\{encodeURIComponent\(systemId\)\}&audit=\$\{startup==='quick'\?'quick':startup\?'startup':'manual'\}`\)/
  );
});
