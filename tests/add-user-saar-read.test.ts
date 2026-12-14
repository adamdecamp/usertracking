import assert from 'node:assert/strict';
import test from 'node:test';
import {readSource} from './support/read-source.ts';

// Reading a SAAR takes a moment, and the operator may keep typing in Add User meanwhile. The SAAR's values are filled
// in on top of the form as it stands when the read and its check finish, so typed text is kept wherever the SAAR has
// no value of its own. (Add User cannot be rendered in these node tests, so the wiring is checked in its source.)
const addUser = readSource(new URL('../app/components/AddUser.tsx', import.meta.url), 'utf8');

test('Add User fills a SAAR in on top of the form as it stands, not as it was when the read began', () => {
  assert.match(addUser, /latestUser=useRef\(u\)/);
  assert.match(addUser, /useEffect\(\(\)=>\{latestUser\.current=u\},\[u\]\)/);
  assert.match(addUser, /withSaar=\(current:UserRecord\):UserRecord=>\{/);
  for (const field of ['last', 'first', 'middle'])
    assert.match(
      addUser,
      new RegExp(`${field}:prefill\\.${field}\\|\\|current\\.${field}`),
      `${field} keeps typed text`
    );
  assert.match(addUser, /organization=prefill\.organization\|\|current\.organization/);
  assert.match(addUser, /email=prefill\.email\|\|current\.email/);
  assert.match(addUser, /validateManualEvidenceSelection\(withSaar\(latestUser\.current\),kind,file\)/);
  assert.match(
    addUser,
    /setU\(current=>\{const next=withSaar\(current\);return\{\.\.\.next,extractionProvenance:mergeExtractionProvenance\(next\.extractionProvenance,saarExtractionProvenance\(read,file\.name,next\.organization\)\)\}\}\)/,
    'applied to the form as it stands after the check'
  );
  assert.doesNotMatch(
    addUser,
    /prefill\.(?:last|first|organization|email)\|\|u\./,
    'never the form from before the read'
  );
});
