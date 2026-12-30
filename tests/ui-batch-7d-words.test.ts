import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {test} from 'node:test';
import {readSource} from './support/read-source.ts';
import {checkNotes} from '../app/application/storage-verification.ts';
import {syncModeDescription} from '../app/sync-mode-utils.ts';

// UI batch 7d, the remaining words: plain names on screen, the same facts as before, and audit text left alone.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8'),
  page = read('../app/page.tsx'),
  guide = read('../app/user-guide/page.tsx'),
  syncReview = read('../app/components/SyncReview.tsx');

test('the status line names the records, backup and audit log, not checksums', () => {
  const card = read('../app/components/StorageHealthCard.tsx');
  assert.match(card, /:'Records and backups\.'\);/);
  assert.equal(
    (
      (page + read('../app/application/storage-verification.ts')).match(/audit-log entries checked at start-up\./g) ??
      []
    ).length,
    2,
    'both start-up paths use the same words'
  );
  // Reconnect runs mid-session from Try to Reconnect, so it does not say start-up.
  assert.match(
    page,
    /'Checking the records, backup and audit log…'\}\);const verification=await verifyMappedStorageHealth\(root,systemId,true,true\);[\s\S]{0,400}audit-log entries checked on reconnect\./
  );
  assert.equal(
    (page.match(/'Checking the records, backup and audit log…'/g) ?? []).length,
    3,
    'start-up, reconnect and Verify Storage'
  );
  assert.doesNotMatch(page, /startup integrity verification/);
  assert.equal((page.match(/Full Access was not opened because the start-up check failed\./g) ?? []).length, 2);
  assert.match(page, /Full Access was not reopened because the reconnect check failed\./);
  assert.match(page, /audit-log entries checked\.\$\{checkNotes\(result\)\}/);
  assert.equal(page.split('${checkNotes(').length - 1, 3, 'start-up by mapping, reconnect and Verify Storage');
  assert.equal(
    checkNotes({checksumInitialized: true, backupRecoveryWarning: 'Synthetic backup warning.'}),
    ' First check recorded for these older records. Synthetic backup warning.'
  );
  assert.equal(checkNotes({}), '');
  assert.match(page, /'Saving records and backup…'/);
  assert.match(page, /'Records and backup are saved\.'/);
  assert.match(page, /'The records or backup could not be saved\.'/);
  assert.doesNotMatch(page, /Verified records SHA-256|Startup check verified|integrity checksum/);
  // The audit entries keep the full hash.
  assert.match(page, /`VERIFY STORAGE: live database SHA-256 \$\{result\.manifestSha256\}/);
});

test('the Sync dialog describes each Sync type in plain words', () => {
  assert.match(syncModeDescription('legacy'), /^For older collections: accepts looser filenames/);
  assert.match(syncModeDescription('daily'), /gives recognizable files their standard names/);
  assert.match(
    read('../app/components/TrackerViewParts.tsx'),
    /Full Rescan — Check Every Active File Again, Including Network Folders/
  );
  assert.match(guide, /<b>Full Rescan:<\/b> Checks every active file again, including network folders\./);
});

test('Sync review headings match the cleanup choices, and collisions say same or different content', () => {
  for (const heading of [
    'File Collisions',
    'Rework Corrections',
    'Duplicate or Superseded Files',
    'ZIP Loose PDFs',
    'Files Added Outside R.A.P.T.O.R.',
    'Unmatched Supporting Documents'
  ])
    assert.ok(syncReview.includes(`<h3>${heading}</h3>`), heading);
  // The content line and the Exact Match badge come from the same classification.
  assert.match(
    syncReview,
    /\{candidate\.classification!=='Hash Unavailable'\?<><br\/>\{exact\?'Same content as the organized copy':'Different content'\}<\/>:\(candidate\.hashError&&/
  );
  assert.doesNotMatch(syncReview, /candidate\.incomingSha256===candidate\.existingSha256/);
  assert.match(syncReview, /Could not compare: \{candidate\.hashError\}/);
  assert.doesNotMatch(syncReview, /SHA-256 \{/);
  // The collision audit entry still records both hashes.
  assert.match(page, /incoming PDF SHA-256 \$\{candidate\.incomingSha256\?\?'unavailable'\}/);
});

test('the user record and Add User say documents; the stored notice action is unchanged', () => {
  const addUser = read('../app/components/AddUser.tsx'),
    userModal = read('../app/components/UserModal.tsx');
  assert.match(addUser, /Override Missing Supporting Documents/);
  assert.match(addUser, /'Add user with missing evidence override'/, 'the audit action is unchanged');
  assert.match(userModal, /Override \{reactivating\?'Re-enable Document':'Updated SAAR'\} Requirement/);
  assert.match(userModal, /<summary>Drafted Email History \(\{notificationHistory\.length\}\)<\/summary>/);
  assert.match(userModal, /This list clears when the user record or its documents are updated\./);
  assert.match(read('../app/workflow-utils.ts'), /'Paperwork Notification Draft Prepared'/);
});

test('folder notices name the system and say what is kept there', () => {
  assert.match(read('../app/components/OperatorDashboardHeader.tsx'), /'Folder Not Mapped'/);
  for (const ending of [
    'before running Reconciliation. Its documents are kept in that folder.',
    'before restoring a backup. Backups are kept in that folder.',
    'before opening its audit log. The audit log is kept in that folder.'
  ])
    assert.ok(page.includes(ending), ending);
  assert.doesNotMatch(page, /Details: |Audit: no mapped/);
});

test('names the operator sees: Approved Filename Patterns, Check Filed SAARs, the Windows launcher', () => {
  const renamer = read('../app/components/RenamerReview.tsx'),
    saar = read('../app/components/SaarRequests.tsx');
  assert.match(renamer, /<summary>Approved Filename Patterns \(\{active\.length\}\)<\/summary>/);
  assert.match(renamer, /`RECOGNITION ALIAS REVOKED: /, 'audit text is unchanged');
  assert.match(saar, />Check Filed SAARs<\/button>/);
  assert.match(saar, /'No new filed SAARs match an open request\.'/);
  assert.match(guide, /<b>Check Filed SAARs<\/b>/);
  assert.match(page, /works only when R\.A\.P\.T\.O\.R\. is opened from its Windows launcher/);
  // The email body goes to organizations, who may know the app by its old name.
  assert.match(read('../app/application/organization-share-email.ts'), /R\.A\.P\.T\.O\.R\. portable application/);
});

test('Title Case, plain eyebrows and amber in the guide', () => {
  const legacy = read('../app/components/LegacyWorkspaceRecoveryPanel.tsx');
  assert.match(legacy, /'Back Up and Reset'/);
  assert.match(legacy, /confirmation!=='BACK UP AND RESET'/, 'the typed confirmation is unchanged');
  assert.match(legacy, /<p className="eyebrow">Start-Up<\/p>/);
  assert.match(read('../app/components/SessionPanels.tsx'), /<p className="eyebrow">Start-Up<\/p>/);
  assert.match(read('../app/components/OperationalPanels.tsx'), /<p className="eyebrow">Status<\/p>/);
  assert.match(read('../app/components/SaarRequests.tsx'), />Follow Up<\/small>/);
  assert.doesNotMatch(guide, /\bgold\b/);
  assert.match(guide, /<h3>Automatic Renaming<\/h3>/);
  assert.doesNotMatch(guide, /checksum-protected|metadata-only fast path|Storage-integrity/);
});

test('review follow-ups: guide spacing, backup warning, documents in the user record and Sync review', () => {
  // JSX drops a line break between text and an element, so the space must be explicit.
  assert.match(guide, /and Acceptable Use are named <code>User_Agreement<\/code>/);
  assert.match(
    read('../app/system-storage.ts'),
    /'The backup set contained no usable snapshot\. A new checked backup was made from the checked records after the audit log passed its check\.'/
  );
  assert.ok(read('../README.md').includes('red and amber status colors never change'));
  const userModal = read('../app/components/UserModal.tsx');
  for (const words of [
    '`Documents selected: ${',
    "associated document${user.artifacts.length===1?'':'s'} will move to Archive at the next Commit",
    "'No documents move'",
    "'No document override selected'",
    "'Unable to store the updated documents.'"
  ])
    assert.ok(userModal.includes(words), words);
  assert.doesNotMatch(userModal, /Evidence files selected|evidence file\$|No evidence|updated evidence/);
  for (const words of [
    'Not a Document, Ignored',
    "??'Document'}",
    '<strong>Unmatched Documents</strong>',
    '<h3>New Users Found in Documents</h3>'
  ])
    assert.ok(syncReview.includes(words), words);
  const syncUi = read('../app/components/TrackerViewParts.tsx');
  assert.match(syncUi, /put new documents directly in their organization folder/);
  assert.match(syncUi, /and document updates already applied to the local copy/);
});

test('batch 7d: the launcher sends the same backup-rebuilt sentence as the browser', () => {
  const cs = readFileSync(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8');
  assert.match(
    cs,
    /"The backup set contained no usable snapshot\. A new checked backup was made from the checked records after the audit log passed its check\."/
  );
});

test('batch 7d: the pending count and Sync intro say documents', () => {
  assert.match(read('../app/components/SessionChangeIndicator.tsx'), /pendingEvidenceCount\?\?0\} document\$\{/);
  assert.match(read('../app/components/TrackerViewParts.tsx'), /an unmanaged collection of documents/);
});
