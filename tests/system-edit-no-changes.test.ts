import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {readPageSource} from './page-source.ts';

const modal = readSource(new URL('../app/components/SystemsModal.tsx', import.meta.url), 'utf8');

test('saving an unchanged information system reports that, instead of saying it was updated', () => {
  const page = readPageSource();
  assert.match(page, /async function updateInformationSystem\(next:SystemRecord\):Promise<boolean>\{/);
  assert.match(page, /if\(systemEditIsUnchanged\(previous,updated\)\)return false;/);
  assert.match(page, /setSystems\(nextSystems\);return true\}/);
  assert.match(modal, /onEdit:\(system:SystemRecord\)=>Promise<boolean\|void>/);
  assert.match(modal, /const changed=await onEdit\(\{/);
  assert.match(
    modal,
    /setMessage\(changed===false\?`\$\{oneLine\(editName\)\} has no changes to save\.`:`\$\{oneLine\(editName\)\} was updated\.`\)/
  );
});
