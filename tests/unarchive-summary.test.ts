import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {unarchiveSummary} from '../app/application/evidence-move-batch.ts';

const modal = readSource(new URL('../app/components/EvidenceUnarchiveModal.tsx', import.meta.url), 'utf8');

test('unarchive asks for PDF edits only when a PDF was extracted', () => {
  assert.equal(
    unarchiveSummary(0, 2),
    'No ZIP file was extracted. 2 ZIP files remained unchanged for review; each shows why below.'
  );
  assert.equal(
    unarchiveSummary(0, 1),
    'No ZIP file was extracted. 1 ZIP file remained unchanged for review; each shows why below.'
  );
  assert.doesNotMatch(unarchiveSummary(0, 3), /Edit the loose PDFs/);
  assert.equal(unarchiveSummary(1, 0), '1 ZIP file extracted in place. Edit the loose PDFs, then run Sync.');
  assert.equal(
    unarchiveSummary(3, 2),
    '3 ZIP files extracted in place; 2 remained unchanged for review. Edit the loose PDFs, then run Sync.'
  );
});

test('the Unarchive Evidence window uses the shared summary', () => {
  assert.match(modal, /const detail=unarchiveSummary\(completed\.size,failures\.length,queued\.size\);/);
  assert.doesNotMatch(modal, /extracted in place; \$\{failures\.length\}/);
});
