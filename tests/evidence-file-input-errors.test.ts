import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';

// Choosing a file that cannot be evidence in a User Record (too large, not a readable PDF, or not nameable for this user)
// is an input problem: it is shown so another file can be chosen, not written to the error report and audit log.
const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
const storage = read('../app/evidence-storage.ts'),
  modal = read('../app/components/UserModal.tsx');

test('manual evidence selection reports a wrong file as InputError', () => {
  const start = storage.indexOf('export async function validateManualEvidenceSelection('),
    check = storage.slice(start, storage.indexOf('export async function storeEvidence(', start));
  assert.ok(start >= 0);
  assert.match(check, /if\(source\.size>evidenceFileLimit\)throw new InputError\(/);
  assert.match(check, /inspected=asInputError\(\(\)=>inspectEvidenceBytes\(source\.name,bytes\)\)/);
  assert.match(check, /if\(!canonicalName\)throw new InputError\(`Document Renamer could not produce/);
  assert.match(check, /could not be inspected within two minutes/, 'a read timeout stays an operational failure');
});

test('User Record shows a wrong file as a warning without an error report or audit entry', () => {
  for (const handler of ['upload validation failed for', 'Updated SAAR validation failed for'])
    assert.match(
      modal,
      new RegExp(
        // A file replaced by a newer pick while it was checked is dropped without a message.
        `\\}catch\\(error\\)\\{if\\(!current\\(\\)\\)return;if\\(error instanceof InputError\\)\\{notify\\(error\\.message,'warning','Check the Selected File'\\);return\\}await showOperationalError\\(\`[^\`]*${handler}`
      )
    );
});
