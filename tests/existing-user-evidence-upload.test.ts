import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';

import {formatDeleteUserCompletionAudit} from '../app/application/user-deletion-service.ts';
import {readPageSource} from './page-source.ts';

const page = readPageSource();
const picker = readSource(new URL('../app/components/EvidenceFilePicker.tsx', import.meta.url), 'utf8');
const launcher = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');
const storage = readSource(new URL('../portable-launcher/PortableWorkspaceStatus.cs', import.meta.url), 'utf8');
const evidenceExistence = readSource(new URL('../app/infrastructure/evidence-existence.ts', import.meta.url), 'utf8');
const userModal = page.slice(page.indexOf('function UserModal('), page.indexOf('function MessageAutomation('));
const deleteArchiveFlow = page.slice(
  page.indexOf('async function archiveAllUserEvidence('),
  page.indexOf('function archivedCollisionNameMatches(')
);

test('shared evidence picker supports drag and drop plus File Explorer', () => {
  assert.match(picker, /onDrop=\{drop\}/);
  assert.match(picker, /event\.dataTransfer\.files\?\.\[0\]/);
  assert.match(picker, /input\.current\?\.click\(\)/);
  assert.match(picker, /accept=\{evidenceAccept\}/);
  // Only a required upload is badged; "Optional" next to a Missing requirement read as "not needed".
  assert.match(picker, /\(file\|\|required\)&&<b>\{file\?'Ready':'Required'\}<\/b>/);
  assert.doesNotMatch(picker, /'Optional'/);
  // Read-only and archived records show no upload box at all.
  assert.match(picker, /if\(disabled\)return null;/);
});

test('existing-user evidence replacement uses the shared drag-and-drop picker', () => {
  // Each requirement row has a compact Choose File button; a file can also be dropped anywhere on the row.
  assert.match(userModal, /<EvidenceFilePicker compact kind=\{k\}/);
  assert.match(
    userModal,
    /selectEvidenceFile\(k,event\.dataTransfer\.files\?\.\[0\],file=>selectEvidenceUpload\(k,file\)\)/
  );
  assert.match(userModal, /file=\{uploads\[k\]\}/);
  assert.match(userModal, /canonicalName=\{uploadTargets\[k\]\}/);
  assert.match(userModal, /reactivating&&!uploads\[k\]&&!accessOverride\?' · Required to Re-enable User':''/);
  assert.match(userModal, /Will Remain Missing After the Role Change/);
  assert.match(userModal, /newest dated disabled SAAR will be restored from the permanent SAAR Archive/);
  assert.match(userModal, /onFile=\{file=>selectEvidenceUpload\(k,file\)\}/);
});

test('updated SAAR workflow supports drag and drop and clears its override', () => {
  assert.match(userModal, /<EvidenceFilePicker kind="Updated SAAR" file=\{saar\} canonicalName=\{saarTarget\}/);
  assert.match(userModal, /onFile=\{selectUpdatedSaar\}/);
  assert.match(userModal, /setAccessOverride\(false\)/);
  assert.doesNotMatch(userModal, /<label>Updated SAAR<input/);
});

test('manual evidence selection invokes the Document Renamer filename gate before storage', () => {
  assert.match(page, /async function validateManualEvidenceSelection/);
  assert.match(userModal, /validateManualEvidenceSelection\(draft,kind,file\)/);
  assert.match(userModal, /Document Renamer could not validate this upload/);
});

test('delete-user discovery never displays an unrelated scanned filename as an archive action', () => {
  assert.match(deleteArchiveFlow, /scanEvidence\(root,\(processed,total\)=>onProgress\?\.\(processed,total\)\)/);
  assert.doesNotMatch(deleteArchiveFlow, /scanEvidence\(root,onProgress\)/);
  assert.match(deleteArchiveFlow, /onProgress\?\.\(processed,matching\.length,item\.filename\)/);
});

test('delete-user archival tolerates evidence that was already moved or is missing', () => {
  assert.match(
    deleteArchiveFlow,
    /!insideArchiveTree\(item\.path\)/,
    'Scanned Archive and Superseded files must not be queued for another move.'
  );
  assert.match(
    deleteArchiveFlow,
    /insideArchiveTree\(located\.path\).*verifyArchivedEvidenceExists\(located\.path,loadPortableExistence,portableExistenceChecks\)/,
    'A recorded artifact in permanent Archive storage must be verified without being queued for another move.'
  );
  assert.match(
    deleteArchiveFlow,
    /missingErrors/,
    'Missing evidence should be recorded separately from true archive failures.'
  );
  assert.match(
    deleteArchiveFlow,
    /evidence-exists\?path=/,
    'Portable deletion should use the metadata-only path existence check rather than downloading evidence.'
  );
  assert.match(
    evidenceExistence,
    /The archived evidence file no longer exists/,
    'An absent archived file must be classified through the missing-evidence path.'
  );
  assert.match(
    launcher,
    /action == "evidence-exists" && parts\[0\] == "GET"/,
    'The launcher must expose the metadata-only existence endpoint.'
  );
  assert.match(
    storage,
    /public string EvidenceExists\(string systemId, string relative\)[\s\S]*?new FileInfo\(path\)[\s\S]*?\{ "exists", true \}/,
    'The existence endpoint must inspect metadata without reading the evidence contents.'
  );
  const deleteFlow = page.slice(
    page.indexOf('async function deleteUserRecord('),
    page.indexOf('async function openEvidenceLocation(')
  );
  const commit = readSource(new URL('../app/application/pending-evidence-commit.ts', import.meta.url), 'utf8');
  assert.match(
    commit,
    /if\(result\.blockingErrors\.length\)retained\.push\(move\)/,
    'Only non-missing archive failures keep a deleted user’s archive request for the next commit.'
  );
  assert.match(deleteFlow, /const move=deletedUserMove\(user,currentActor\(\)\)/);
  assert.match(
    readSource(new URL('../app/application/saar-in-progress-lifecycle.ts', import.meta.url), 'utf8'),
    /return newPendingEvidenceMove\('archive-deleted-user'/,
    'Deleting a user queues its file archive for Session Commit.'
  );
  assert.doesNotMatch(
    deleteFlow,
    /archiveAllUserEvidence\(/,
    'Deleting a user must not scan or move files before the record is removed.'
  );
  assert.match(deleteFlow, /users\.filter\(item=>item\.id!==user\.id\)/, 'The user record is removed right away.');
  assert.match(
    deleteFlow,
    /formatDeleteUserCompletionAudit/,
    'The completed deletion must write the structured audit summary.'
  );
  assert.match(
    formatDeleteUserCompletionAudit({
      last: 'User',
      first: 'Test',
      justification: 'Duplicate record',
      moved: [],
      missingErrors: [],
      queued: 2
    }),
    /2 associated evidence records and any other active files for this user queued for the organization Archive at the next Session Commit/
  );
  const audit = formatDeleteUserCompletionAudit({
    last: 'User',
    first: 'Test',
    justification: 'Duplicate record',
    moved: [],
    missingErrors: ['missing.pdf.zip: The archived evidence file no longer exists.']
  });
  assert.match(audit, /1 already-missing evidence reference was logged without blocking deletion/);
  assert.match(
    audit,
    /missing evidence missing\.pdf\.zip: The archived evidence file no longer exists\./,
    'The deletion audit must retain the missing filename and reason for later review.'
  );
});
