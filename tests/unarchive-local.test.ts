import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';
import {unarchiveAudit, unarchiveSummary} from '../app/application/evidence-move-batch.ts';
import {decodeMoveReviewList, moveReviewDismissAudit} from '../app/application/move-review.ts';
import {decodeUnarchiveSelectionResponse} from '../app/infrastructure/launcher-response-decoders.ts';

const zip = 'Organizations/GOV/GOV Archive/2026-12-21/Sample_Person_(GOV)_DoD_Cyber_Cert_04JAN2026.pdf.zip',
  pdf = 'Organizations/GOV/GOV Archive/2026-12-21/Sample_Person_(GOV)_DoD_Cyber_Cert_04JAN2026.pdf',
  modal = readSource(new URL('../app/components/EvidenceUnarchiveModal.tsx', import.meta.url), 'utf8'),
  storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8');

test('the summary and audit line say a queued PDF waits in the local copy for Commit', () => {
  assert.equal(
    unarchiveSummary(2, 0, 2),
    '2 ZIP files extracted to the local copy. Commit copies each PDF in the local copy beside its ZIP in the system folder while the ZIP is in an Archive folder, else lists it in the Recovery Center; then edit the loose PDFs and run Sync.'
  );
  assert.equal(
    unarchiveSummary(3, 1, 1),
    '3 ZIP files extracted (1 to the local copy); 1 remained unchanged for review. Commit copies each PDF in the local copy beside its ZIP in the system folder while the ZIP is in an Archive folder, else lists it in the Recovery Center; then edit the loose PDFs and run Sync.'
  );
  assert.equal(unarchiveSummary(1, 0), '1 ZIP file extracted in place. Edit the loose PDFs, then run Sync.');
  assert.equal(
    unarchiveAudit(zip, {unarchived: pdf, queued: true}),
    `UNARCHIVE EVIDENCE: ${zip} extracted to ${pdf} in the local copy; copied to the system folder at Commit while the ZIP is in an Archive folder, else listed for review; source ZIP preserved after one-PDF validation and SHA-256 verification`
  );
  assert.equal(
    unarchiveAudit(zip, {unarchived: pdf}),
    `UNARCHIVE EVIDENCE: ${zip} extracted to ${pdf}; source ZIP preserved after one-PDF validation and SHA-256 verification`
  );
  assert.match(modal, /audits\.push\(unarchiveAudit\(item\.path,result\)\)/);
});

test('the picker marks a ZIP whose PDF already waits for Commit', () => {
  const item = {path: zip, filename: 'Sample.pdf.zip', folder: 'Organizations/GOV/GOV Archive/2026-12-21', size: 1};
  assert.deepEqual(decodeUnarchiveSelectionResponse({cancelled: false, items: [{...item, extracted: true}]}), {
    cancelled: false,
    items: [{...item, extracted: true}]
  });
  assert.equal(
    'extracted' in (decodeUnarchiveSelectionResponse({cancelled: false, items: [item]}).items?.[0] ?? {}),
    false
  );
  assert.match(modal, /PDF already waiting in the local copy for Commit/);
});

test('the Recovery Center lists an unarchived PDF Commit did not copy, and Dismiss removes it locally', () => {
  const [moved, gone, unreadable] = decodeMoveReviewList({
    items: [
      {
        key: 'unarchive:x.unarchive',
        kind: 'unarchive',
        path: pdf,
        intended: zip,
        action: 'unarchive',
        reason: `the ZIP ${zip} is no longer in an Archive folder`
      },
      {
        key: 'unarchive:y.unarchive',
        kind: 'unarchive',
        path: pdf,
        intended: zip,
        action: 'unarchive',
        reason: `the ZIP is not at ${zip} on the system folder`
      },
      {
        key: 'unarchive:z.unarchive',
        kind: 'unarchive',
        path: 'Sample.pdf',
        intended: 'an unknown ZIP',
        action: 'unarchive-unreadable',
        reason: 'the record of this unarchived PDF in the local copy cannot be read'
      }
    ]
  });
  assert.ok(moved && gone && unreadable);
  assert.equal(
    moveReviewDismissAudit(moved),
    `UNARCHIVE REVIEW DISMISS: ${pdf} removed from the local copy; Commit did not copy it to the system folder (the ZIP ${zip} is no longer in an Archive folder)`
  );
  // A ZIP not on the system folder holds nothing there, and of an unreadable record nothing is known but that.
  assert.equal(
    moveReviewDismissAudit(gone),
    `UNARCHIVE REVIEW DISMISS: ${pdf} removed from the local copy; Commit did not copy it to the system folder (the ZIP is not at ${zip} on the system folder)`
  );
  assert.equal(
    moveReviewDismissAudit(unreadable),
    'UNARCHIVE REVIEW DISMISS: Sample.pdf removed from the local copy (the record of this unarchived PDF in the local copy cannot be read)'
  );
  for (const item of [moved, gone, unreadable])
    assert.doesNotMatch(moveReviewDismissAudit(item), /still holds|never copied/);
});

test('Unarchive outside a Full Rescan run goes to the local copy, and Commit copies the PDFs after the records and before the moves retire', () => {
  assert.match(
    storage,
    /string local = fullRescanRun \? null : UnarchiveCommittedLocally\(systemId, relative\);if \(local != null\) return local;/
  );
  const publish = storage.indexOf('PublishCommitFiles('),
    unarchive = storage.indexOf(
      'PublishUnarchivedPdfs(sharedRoot, workspaceRoot, localEvidence, movePlan.Names, requireLease, commitFileWarnings);RetireShareMoves('
    ),
    records = storage.indexOf('SaveSharedSystemState(systemId, bytes, commitFileWarnings)');
  assert.ok(records > 0 && records < publish && publish < unarchive);
});
