import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';
import {decodeWorkspaceStatusResponse} from '../app/infrastructure/portable-contracts.ts';

// Local first, PR 6 (the Commit queue, step 1: files). tests/PortableStorageTests.cs proves the behaviour end to end
// with ShareTouchProbe: storing a report, attaching it to a draft and a Full Access error report make no system-folder
// operation; Commit copies them, resumes without a second copy, and writes the backup and CSV itself.
const storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8');
const commitFiles = readSource(new URL('../portable-launcher/PortableCommitFiles.cs', import.meta.url), 'utf8');
const attachment = readSource(new URL('../portable-launcher/OutlookReportAttachment.cs', import.meta.url), 'utf8');
const policy = readSource(new URL('../portable-launcher/LauncherPolicy.cs', import.meta.url), 'utf8');
const evidenceStorage = readSource(new URL('../app/evidence-storage.ts', import.meta.url), 'utf8');

const section = (source: string, start: string, end: string) => {
  const from = source.indexOf(start),
    to = source.indexOf(end, from + 1);
  assert.ok(from >= 0 && to > from, `${start} … ${end}`);
  return source.slice(from, to);
};

test('a report is kept in the local copy only, and only Full Access can store one', () => {
  assert.doesNotMatch(storage, /public string StoreReport/, 'StoreReport moved out of PortableStorage.cs');
  const store = section(commitFiles, 'public string StoreReport', 'private byte[] LocalReportForAttachment');
  assert.match(store, /LocalReportsDirectory\(LocalWorkspaceRoot\(systemId\)\)/);
  assert.doesNotMatch(store, /[^A-Za-z]Root\(systemId\)|SupportDirectory\(|SystemFile\(/);
  const localOnly = section(
    policy,
    'internal static bool StorageActionWritesOnlyLocalCopy',
    'internal static bool StorageActionUsesOperationReceipt'
  );
  assert.match(localOnly, /String\.Equals\(action, "report", StringComparison\.Ordinal\)/);
  const readOnly = section(
    policy,
    'internal static bool ReadOnlyStorageActionAllowed',
    'internal static long RequestBodyLimit'
  );
  assert.doesNotMatch(readOnly, /"report"/, 'Read-Only gains nothing');
  const portable = section(evidenceStorage, 'export async function storeComplianceReport', 'export function locate');
  assert.ok(
    portable.indexOf('await requireActiveLease(root);') > portable.indexOf('if (isPortableRoot(root))'),
    'a portable report save renews no lease over the network; the browser-folder path still renews'
  );
});

test('the Outlook draft attaches the waiting local copy before the system folder', () => {
  const stage = section(attachment, 'public string StageOutlookReportAttachment', 'string directory = Path.Combine(');
  assert.ok(stage.indexOf('LocalReportForAttachment(systemId, filename)') < stage.indexOf('Root(systemId)'));
  assert.match(stage, /The stored report changed after it was generated/);
});

test('Full Access error reports wait in the local copy; Read-Only still writes the system folder', () => {
  const report = section(storage, 'public string StoreErrorReport', 'private static void AppendErrorReportBytes');
  assert.ok(
    report.indexOf('if (HoldsFullAccess(systemId)) return StoreLocalErrorReport(systemId, dailyName, bytes);') <
      report.indexOf('sharedRoot = Root(systemId);'),
    'the Full Access branch comes before any system-folder path'
  );
  assert.match(
    commitFiles,
    /private bool HoldsFullAccess\(string systemId\) \{ lock \(mapGate\) return heldLeases\.ContainsKey/
  );
});

test('Commit copies waiting files after the records, never fails on them, and resumes without a second copy', () => {
  const publish = section(
    storage,
    'public string PublishWorkspace',
    'private PublicationEvidence PreparePublicationDestination'
  );
  assert.match(
    publish,
    /if \(!databaseChangePending && evidenceFastPath && PendingCommitFileCount\(initialWorkspaceRoot\) == 0\)/
  );
  assert.ok(
    publish.indexOf('FailAfter("publication-manifest-committed");') <
      publish.indexOf('PublishCommitFiles(sharedRoot, workspaceRoot, commitFileWarnings)'),
    'files are copied after the records are committed'
  );
  assert.match(publish, /completionErrors\.AddRange\(commitFileWarnings\);/);
  const errors = section(
    commitFiles,
    'private int PublishLocalErrorReports',
    'private static bool SharedErrorReportContains'
  );
  assert.match(errors, /if \(pass == 1 \|\| !SharedErrorReportContains\(shared, bytes\)\)/);
  assert.match(
    errors,
    /lock \(errorReportGate\) \{ if \(!File\.Exists\(queued\)\) break;File\.Move\(queued, publishing\); \}/
  );
});

test('Commit writes the backup snapshot and CSV itself; nothing is queued for the 30-second timer', () => {
  const shared = section(storage, 'private string SaveSharedSystemState', 'public string LocalWorkspaceInfo');
  assert.match(shared, /SaveManifest\(systemId, json\.Serialize\(database\), false, out savedDatabase\)/);
  assert.match(shared, /WriteCommitBackup\(/);
  assert.doesNotMatch(shared, /QueueBackup/);
  const save = section(
    storage,
    'private string SaveManifest(string systemId, string text, bool deferBackup',
    'public string SaveCsv'
  );
  assert.match(save, /if \(deferBackup\) QueueBackup\(systemId, database, null\);/);
  assert.match(save, /deferBackup \? LatestCreated\(SupportDirectory\(root, "backup"\)\) \?\? "" : ""/);
  const backup = commitFiles.slice(commitFiles.indexOf('private string WriteCommitBackup'));
  assert.match(backup, /CreateSnapshot\(directory, database, recordsChanged\)/);
  assert.match(backup, /catch \(Exception error\) \{ QueueBackup\(systemId, database, csvBytes\);warnings\.Add/);
  assert.match(storage, /latest = force \? null : SnapshotPaths\(directory\)\.FirstOrDefault\(\);/);
});

test('the status counts waiting files, and an older launcher without the count still decodes', () => {
  const base = {
    noChanges: false,
    stateHash: 'a'.repeat(64),
    databaseChangePending: false,
    pendingEvidenceCount: 0,
    interruptedRecovery: false,
    evidenceWorkPending: false,
    saved: '',
    backup: ''
  };
  assert.equal(decodeWorkspaceStatusResponse({...base, pendingFileCount: 2}).pendingFileCount, 2);
  assert.throws(() => decodeWorkspaceStatusResponse(base), /no reason for a pending change/);
  assert.throws(() => decodeWorkspaceStatusResponse({...base, noChanges: true, pendingFileCount: 1}), /contradictory/);
  assert.equal(decodeWorkspaceStatusResponse({...base, noChanges: true}).pendingFileCount, undefined);
});
