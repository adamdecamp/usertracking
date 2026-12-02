import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {normalizePrivilegedTypes} from '../app/privileged-type-utils.ts';

const identityReview = readSource(new URL('../app/components/SyncIdentityReview.tsx', import.meta.url), 'utf8');

test('Sync review keeps the typed Privileged Account Type text so a second type can be entered', () => {
  // Rebuilding the text from the parsed types on every keystroke dropped a typed comma.
  assert.deepEqual(normalizePrivilegedTypes('_dev,'.split(',')), ['DEV']);
  assert.match(identityReview, /const\[text,setText\]=useState\(\(\)=>privilegedTypeText\(types\)\)/);
  assert.match(identityReview, /value=\{text\}/);
  assert.match(
    identityReview,
    /onChange=\{event=>\{setText\(event\.target\.value\);onTypes\(normalizePrivilegedTypes\(event\.target\.value\.split\(','\)\)\)\}\}/
  );
  assert.match(identityReview, /onBlur=\{\(\)=>setText\(privilegedTypeText\(types\)\)\}/);
  assert.ok(
    !identityReview.includes('value={item.record.privilegedTypes.map('),
    'the input must not be rebuilt from the parsed types while typing'
  );
});
