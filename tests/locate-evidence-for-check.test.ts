import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';

// Reconciliation and the deleted-user archive list evidence through locateEvidenceForCheck. A browser-mapped folder
// has no local database, so that listing walks the folder instead of refusing without a Full Rescan; the portable
// app keeps reading its local workspace.

const storage = readFileSync('app/evidence-storage.ts', 'utf8'),
  page = readFileSync('app/page.tsx', 'utf8'),
  preparation = readFileSync('app/application/commit-preparation.ts', 'utf8');

test('an operator-started check walks only a browser-mapped folder', () => {
  assert.match(
    storage,
    /export function locateEvidenceForCheck\([\s\S]*?return refreshEvidenceLocations\(root, onProgress, undefined, undefined, !isPortableRoot\(root\)\);/
  );
});

test('Reconciliation and the deleted-user archive use the operator-started listing', () => {
  assert.match(page, /async function openReconciliation[\s\S]*?await locateEvidenceForCheck\(root,/);
  // The queued deleted-user archive (commit-preparation.ts) is given the listing with the other storage operations.
  assert.match(
    preparation,
    /storage\.archiveAllUserEvidence\(\s*root,\s*user as UserRecord,\s*systemUsers,\s*storage\.locateEvidenceForCheck,\s*undefined,\s*answers\s*\)/
  );
  assert.match(page, /const queuedMoveStorage = \{[^}]*\blocateEvidenceForCheck,/);
  assert.doesNotMatch(
    page + preparation,
    /archiveAllUserEvidence\([^)]*target =>\s*refreshEvidenceLocations\(target\)/
  );
});
