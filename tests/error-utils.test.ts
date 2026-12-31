import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {readSource} from './support/read-source.ts';
import {
  detailedErrorMessage,
  errorAuditAction,
  errorDetail,
  errorReportDetail,
  errorReportText,
  isMissingEvidenceError,
  withoutPathLengthFile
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

test('audit lines and error reports leave out the Document a list of added files cannot be checked for', () => {
  const name = 'Sample_Person_(GOV)_GEN_SAAR_25SEP2026.pdf.zip',
    sentence =
      "The file's entry in the list of files that R.A.P.T.O.R. added to the system folder cannot be checked right now, so the list was left as it is. ",
    detail = `File "${name}": ${sentence}Another program has the file open. Try again.`;
  for (const kept of [errorAuditAction('Commit Session', detail), errorReportText(detail)]) {
    assert.ok(!kept.includes(name), kept);
    assert.ok(kept.includes(`${sentence}Another program has the file open. Try again.`), kept);
  }
  // The launcher's text is that one, without the text of Windows, which holds the whole path.
  const launcher = readFileSync(new URL('../portable-launcher/PortableReceiptList.cs', import.meta.url), 'utf8'),
    start = launcher.indexOf('private static IOException ListedFileError('),
    text = launcher.slice(start, launcher.indexOf('\n    }\n', start));
  assert.ok(start > 0 && text.includes(sentence) && !text.includes('error.Message'));
});

test('every audit line leaves out the file a path length refusal names, wherever the line was built', () => {
  const name = 'Sample_Person_(GOV)_GEN_SAAR_25SEP2026.pdf.zip',
    reason = "The file's path in the system folder is 3 characters too long (the limit is 259).",
    failure = `Storage operation evidence archive failed. File "${name}": ${reason}`;
  assert.equal(
    withoutPathLengthFile(`SESSION COMMIT FILE MOVES: request kept; ${failure} | ${failure}`),
    `SESSION COMMIT FILE MOVES: request kept; Storage operation evidence archive failed. ${reason} | Storage operation evidence archive failed. ${reason}`
  );
  // The warning for a waiting Document whose file cannot be opened names two files (UnreadEvidenceWarning).
  const unread = "The file's local copy was not found, so it was not committed; its record was not changed.",
    launcher = readFileSync(new URL('../portable-launcher/PortableLongNames.cs', import.meta.url), 'utf8');
  assert.equal(
    withoutPathLengthFile(`1 publication warnings; File "${name}": ${unread} File "${name}": ${reason}`),
    `1 publication warnings; ${unread} ${reason}`
  );
  assert.ok(launcher.includes(`+ "\\": ${unread}`));
  // appendAuditsNow writes every audit line of the page, and holds those written before a folder is mapped.
  const session = readSource(new URL('../app/storage-session.ts', import.meta.url), 'utf8');
  assert.match(session, /actions\.flatMap\(action=>auditEntryParts\(withoutPathLengthFile\(action\)\)\)/);
  assert.equal(session.match(/'audit-batch'/g)?.length, 1);
});

test('the longest path length refusal is shown to its last word', () => {
  const warning = 'that starts a new local copy without your uncommitted changes.',
    error = new Error(
      `The background Commit stopped (failed). Your changes are kept in the local copy. File "${'N'.repeat(180)}": The file's folder in the system folder is 1000 characters too long to write the file there. A shorter file name does not help. Use a shorter organization name, or reach the system folder by a shorter path, such as a drive letter; ${warning}`
    );
  error.name = 'BackgroundCommitFailedError';
  assert.ok(errorDetail(error).endsWith(warning));
  assert.equal(errorDetail(new Error('x'.repeat(900))).length, 500);
});
