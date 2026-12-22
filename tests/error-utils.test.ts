import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {
  detailedErrorMessage,
  errorAuditAction,
  errorDetail,
  errorReportDetail,
  errorReportText,
  isMissingEvidenceError
} from '../app/error-utils.ts';

test('formats bounded single-line error details for display and audit', () => {
  const detail = errorDetail(new TypeError('first line\nsecond line'));
  assert.equal(detail, 'TypeError: first line second line');
  assert.match(errorAuditAction('System Sync', detail), /^ERROR: System Sync; details TypeError:/);
  assert.ok(errorAuditAction('x'.repeat(500), 'y'.repeat(500)).length <= 477);
});

test('states whether the error was recorded in an audit log', () => {
  assert.match(detailedErrorMessage('Sync failed.', 'Disk unavailable.', 'recorded'), /Audit: Recorded/);
  assert.match(detailedErrorMessage('Sync failed.', 'Disk unavailable.', 'unavailable'), /No mapped system audit log/);
  assert.match(
    detailedErrorMessage('Sync paused.', 'Lease changed.', 'skipped'),
    /second audit entry was not required/i
  );
  assert.match(
    detailedErrorMessage('Sync failed.', 'Disk unavailable.', 'failed', 'Audit directory denied.'),
    /Audit failure details: Audit directory denied/
  );
});

test('distinguishes an already-missing evidence source from integrity and permission failures', () => {
  assert.equal(isMissingEvidenceError(new Error('The selected evidence file no longer exists.')), true);
  assert.equal(isMissingEvidenceError(new Error('FileNotFoundException: Could not find a part of the path.')), true);
  assert.equal(isMissingEvidenceError(new DOMException('Entry was not found.', 'NotFoundError')), true);
  assert.equal(isMissingEvidenceError(new Error('The archived copy failed its SHA-256 integrity check.')), false);
  assert.equal(isMissingEvidenceError(new Error('Access to the path is denied.')), false);
});

test('the file named by a path length refusal is shown on screen but never audited or reported', () => {
  const name = 'Sample_Person_(GOV)_GEN_SAAR_25SEP2026.pdf.zip',
    reason =
      "The file's path in this computer's local copy is 3 characters too long (the limit is 259). Use a shorter file name; the organization's name is part of the path too.",
    error = new Error(`Storage operation evidence pdf failed. File "${name}": ${reason}`),
    detail = errorDetail(error);
  assert.ok(detailedErrorMessage('Add user failed.', detail, 'recorded').includes(name));
  for (const kept of [
    errorAuditAction('Add user failed.', detail),
    errorReportDetail(error),
    errorReportText(error.stack ?? '')
  ]) {
    assert.ok(!kept.includes(name), kept);
    assert.ok(
      kept.includes("Storage operation evidence pdf failed. The file's path in this computer's local copy"),
      kept
    );
  }
  // Any other quoted text stays.
  assert.ok(errorReportText('File "a.txt": the drive is offline.').includes('File "a.txt"'));
  // The launcher's text is the one this expects.
  const launcher = readFileSync(new URL('../portable-launcher/PortablePathLength.cs', import.meta.url), 'utf8');
  assert.ok(launcher.includes('"File \\"" + file + "\\": " + tooLong.Message'));
  assert.equal(launcher.match(/\? "The file's folder in "|: "The file's path in "/g)?.length, 2);
});
