import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';

import {fileInUseReason, isFileInUseError} from '../app/sync-utils.ts';

const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');

test('recognizes a Windows sharing violation in a launcher error', () => {
  assert.equal(
    isFileInUseError(
      'Normalization failed: The process cannot access the file because it is being used by another process.'
    ),
    true
  );
  assert.equal(isFileInUseError('IOException: sharing violation on Shaw_Vivian.pdf'), true);
  assert.equal(isFileInUseError('HRESULT 0x80070020'), true);
  assert.equal(isFileInUseError('Normalization failed: Access to the path is denied.'), false);
  assert.equal(isFileInUseError('A file with that name already exists.'), false);
});

test('the in-use reason tells the operator what to close and that nothing was renamed', () => {
  assert.match(fileInUseReason, /PDF viewer or Explorer preview pane/);
  assert.match(fileInUseReason, /run Sync again/);
  assert.match(fileInUseReason, /name was not changed/);
});

test('Sync keeps a locked file out of REWORK, archive and the other Clean Up steps', () => {
  const compact = page.replace(/\s+/g, '');
  assert.match(compact, /inUse=isFileInUseError\(failure\.reason\)/);
  assert.match(compact, /inUse\?\{\.\.\.failure,reason:fileInUseReason\}:failure/);
  assert.match(
    compact,
    /reworkCandidates=distinctByPath\(correctionSources\)\.filter\(candidate=>!inUsePaths\.has\(scanPathKey\(candidate\.path\)\)\)/
  );
  assert.match(
    compact,
    /archiveCandidates=distinctByPath\(duplicateCandidates\)\.filter\(candidate=>!inUsePaths\.has\(scanPathKey\(candidate\.path\)\)\)/
  );
  assert.match(compact, /excludedCleanupPaths=\[\.\.\.normalizationFailures\.flatMap\(/);
});
