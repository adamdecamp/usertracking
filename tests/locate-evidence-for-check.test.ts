import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';

// Reconciliation and the deleted-user archive list evidence through locateEvidenceForCheck. A browser-mapped folder
// has no local database, so that listing walks the folder instead of refusing without a Full Rescan; the portable
// app keeps reading its local workspace.

const storage = readFileSync('app/evidence-storage.ts', 'utf8'),
  page = readFileSync('app/page.tsx', 'utf8');

test('an operator-started check walks only a browser-mapped folder', () => {
  assert.match(
    storage,
    /export function locateEvidenceForCheck\([\s\S]*?return refreshEvidenceLocations\(root, onProgress, undefined, undefined, !isPortableRoot\(root\)\);/
  );
});

test('Reconciliation and the deleted-user archive use the operator-started listing', () => {
  assert.match(page, /async function openReconciliation[\s\S]*?await locateEvidenceForCheck\(root,/);
  assert.match(
    page,
    /archiveAllUserEvidence\(root, user as unknown as UserRecord, systemUsers, locateEvidenceForCheck\)/
  );
  assert.doesNotMatch(page, /archiveAllUserEvidence\([^)]*target =>\s*refreshEvidenceLocations\(target\)/);
});
