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
const program = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8');
const session = readSource(new URL('../app/storage-session.ts', import.meta.url), 'utf8');
const reportModal = readSource(new URL('../app/components/ComplianceReportModal.tsx', import.meta.url), 'utf8');
const emailOptions = readSource(new URL('../app/components/OrganizationEmailOptions.tsx', import.meta.url), 'utf8');
const sharingModal = readSource(new URL('../app/components/ShareWithOrganizationsModal.tsx', import.meta.url), 'utf8');

const section = (source: string, start: string, end: string) => {
  const from = source.indexOf(start),
    to = source.indexOf(end, from + 1);
  assert.ok(from >= 0 && to > from, `${start} … ${end}`);
  return source.slice(from, to);
};

test('a report is kept in the local copy only, and only Full Access can store one', () => {
  assert.doesNotMatch(storage, /public string StoreReport/, 'StoreReport moved out of PortableStorage.cs');
  const store = section(commitFiles, 'public string StoreReport(', 'private static string ValidReportName');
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
    report.indexOf(
      'if (!direct && HoldsFullAccess(systemId)) return StoreLocalErrorReport(systemId, dailyName, bytes);'
    ) < report.indexOf('sharedRoot = Root(systemId);'),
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
  assert.match(errors, /if \(pass == 1 \|\| !SharedErrorReportContains\(sharedDirectory, dailyName, bytes\)\)/);
  assert.match(
    errors,
    /lock \(errorReportGate\) \{ if \(!File\.Exists\(queued\)\) break;File\.Move\(queued, publishing\); \}/
  );
});

test('Commit writes the backup snapshot and CSV itself; nothing is queued for the 30-second timer', () => {
  const shared = section(storage, 'private string SaveSharedSystemState', 'public string LocalWorkspaceInfo');
  assert.match(
    shared,
    /SaveManifest\(systemId, json\.Serialize\(database\), false, out savedDatabase, beside, late != null\)/
  );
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

test('a background Commit writes the heads, the backup and the CSV after its COMMIT line, from its own request', () => {
  const late = readSource(new URL('../portable-launcher/PortableCommitLate.cs', import.meta.url), 'utf8');
  const note = readSource(new URL('../portable-launcher/PortableCommitLateNote.cs', import.meta.url), 'utf8');
  const write = section(late, 'private void WriteLateCopies', 'private void WriteLateCsv');
  const heads = write.indexOf('FinishLateHeads(job, stage)'),
    backup = write.indexOf('CreateSnapshot('),
    csv = write.indexOf('WriteLateCsv(systemId');
  assert.ok(heads > 0 && heads < backup && backup < csv);
  // Each asks for the fence first, and none publishes or reads the records of the local copy.
  for (const copy of ['heads', 'backup', 'csv']) assert.ok(write.includes(`next("${copy}")`), copy);
  assert.doesNotMatch(late + note, /PublishWorkspace\(|ReadLocalWorkspaceDatabase|SaveManifest\(/);
  assert.match(late, /json\.DeserializeObject\(Encoding\.UTF8\.GetString\(job\.Envelope\)\)/);
  // The line about the copies is never taken for the COMMIT line.
  assert.match(late, /CommitCopiesPrefix = "COMMIT COPIES: "/);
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
  // Audit lines of earlier file moves are a reason on their own, so the page calls the Commit that writes them.
  assert.equal(decodeWorkspaceStatusResponse({...base, moveAuditPending: true}).moveAuditPending, true);
  assert.throws(
    () => decodeWorkspaceStatusResponse({...base, noChanges: true, moveAuditPending: true}),
    /contradictory/
  );
});

test('a report or error-report file that can never be copied stops waiting', () => {
  const publish = section(commitFiles, 'private void PublishLocalReport', 'private static string RejectLocalReport');
  assert.match(publish, /string moved = RejectLocalReport\(source, sidecar\);/);
  assert.match(publish, /has no SHA-256 file \(its save was interrupted\)/);
  assert.ok(
    publish.indexOf('AtomicWrite(destination + ".sha256"') < publish.indexOf('AtomicWrite(destination, bytes);'),
    'the SHA-256 file is written before the PDF, so System/Reports never holds a PDF without its hash'
  );
  const reject = section(
    commitFiles,
    'private static string RejectLocalReport',
    'private int PublishLocalErrorReports'
  );
  assert.match(reject, /Path\.Combine\(Path\.GetDirectoryName\(source\), "Rejected"\)/);
  // Rejected is a subfolder, and the count and the copy look only at the top of System/Reports.
  const count = section(
    commitFiles,
    'private static int PendingCommitFileCount',
    'private static string[] QueuedErrorReportNames'
  );
  assert.match(count, /EnumerateFiles\(reports, "\*\.pdf", SearchOption\.TopDirectoryOnly\)/);
  const errors = section(
    commitFiles,
    'private int PublishLocalErrorReports',
    'private static bool SharedErrorReportContains'
  );
  assert.match(errors, /SharedErrorReportTarget\(sharedDirectory, dailyName, bytes\.LongLength\)/);
  assert.match(commitFiles, /Path\.GetFileNameWithoutExtension\(dailyName\) \+ "-" \+ part/);
});

test('a fallback error entry is kept where Commit never copies it', () => {
  const report = section(
    storage,
    'public string StoreErrorReport(string systemId, string filename, string text, bool direct)',
    'private static void AppendErrorReportBytes'
  );
  assert.match(report, /fallback = LocalErrorFallbackDirectory\(LocalWorkspaceRoot\(systemId\)\)/);
  assert.doesNotMatch(report, /SupportDirectory\(workspace, ErrorReportsDirectoryName\)/);
  assert.match(commitFiles, /Path\.Combine\(LocalErrorReportsDirectory\(workspaceRoot\), "Fallback"\)/);
  assert.match(commitFiles, /EnumerateFiles\(directory, "error-report-\*", SearchOption\.TopDirectoryOnly\)/);
});

test('a copy for a system held only briefly is written to its system folder after a fresh fence check', () => {
  const localOnly = section(
    policy,
    'internal static bool StorageActionWritesOnlyLocalCopy',
    'internal static bool StorageActionUsesOperationReceipt'
  );
  assert.doesNotMatch(localOnly, /"report-direct"/, 'report-direct reads the fence like every system-folder write');
  const readOnly = section(
    policy,
    'internal static bool ReadOnlyStorageActionAllowed',
    'internal static long RequestBodyLimit'
  );
  assert.doesNotMatch(readOnly, /report-direct/, 'Read-Only gains nothing');
  assert.match(policy, /action == "report" \|\| action == "report-direct"/);
  assert.match(program, /action == "report-direct" && parts\[0\] == "POST"\) response = storage\.StoreReportDirect\(/);
  assert.match(program, /OptionalQueryValue\(target, "direct"\) == "1"/);
  const direct = section(commitFiles, 'public string StoreReportDirect', 'private byte[] LocalReportForAttachment');
  assert.match(direct, /SupportDirectory\(Root\(systemId\), ReportsDirectoryName\)/);
  assert.match(reportModal, /storeComplianceReport\(root,filename,bytes,temporaryLease\)/);
  assert.match(evidenceStorage, /const action=direct\?'report-direct':'report'/);
  assert.match(session, /systemId!==trackerWindow\(\)\.__activeSystemId\?'&direct=1':''/);
});

test('report hints say the PDF waits in the local copy until Commit', () => {
  for (const [name, source] of [
    ['OrganizationEmailOptions', emailOptions],
    ['ComplianceReportModal', reportModal],
    ['ShareWithOrganizationsModal', sharingModal]
  ] as const) {
    const text = source.replace(/\s+/g, ' ');
    assert.doesNotMatch(text, /stored (?:and audited )?in the Reports folder/, name);
    assert.match(text, /at the next Commit/, name);
  }
  assert.match(
    emailOptions.replace(/\s+/g, ' '),
    /The PDF is audited and kept in the local copy, copied to the system&apos;s Reports folder at the next Commit/
  );
});
