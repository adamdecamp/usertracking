import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';

// Add User's checks on what the operator entered or selected (required documents, file type and size, the SAAR and its
// Official Email) are input problems, shown as a warning rather than written to the error report and audit log.
const addUser = readSource(new URL('../app/components/AddUser.tsx', import.meta.url), 'utf8');

test('Add User input checks throw InputError and are shown as a warning', () => {
  assert.match(addUser, /import \{InputError\} from '\.\.\/input-error';/);
  for (const check of [
    "throw new InputError(decision.missingKinds.includes('SAAR')?",
    'if(!saar)throw new InputError(',
    'if(disabledSaarFilename(saar.name))throw new InputError(',
    'if(!acceptsEvidenceExtension(file.name))throw new InputError(',
    'if(file.size>evidenceFileLimit)throw new InputError(',
    'if(total>250*1024*1024)throw new InputError(',
    'if(saarEmail.error&&!saarEmail.manualEntryAllowed)throw new InputError(',
    "throw new InputError('Official Email must match the value in the uploaded SAAR.')"
  ])
    assert.ok(addUser.includes(check), check);
  assert.match(
    addUser,
    /\}catch\(error\)\{if\(error instanceof InputError\)\{notify\(error\.message,'warning','Check the New User'\);return\}await showOperationalError\(`Add user failed for/
  );
});
