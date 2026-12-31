import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';
import {waitingFilesText} from '../app/application/commit-waiting.ts';
import {accountCreationAttachments} from '../app/application/saar-batch-send.ts';
import {recordedSaarCopyNumber} from '../app/application/saar-routing.ts';
import {recoveryAction} from '../app/application/recovery-wording.ts';
import {decodeWorkspaceStatusResponse} from '../app/infrastructure/portable-contracts.ts';
import {createSaarRequest, type SaarRequest} from '../app/domain/saar-requests.ts';

// Local first, PR 7 (SAAR plan L-1 + L-2): SAAR copies are kept in the protected local copy and published at Session
// Commit. tests/PortableStorageTests.cs (RunSaarCopiesLocal) proves it end to end with ShareTouchProbe: storing,
// reading and attaching a copy and the status poll make no system-folder operation; a refused Commit writes no copy; a
// collision on a referenced name fails closed; a wrong local copy falls back to the system folder; a copy that differs
// from the pulled record is quarantined; a request that starts and ends in one session is never published; orphans are
// held and purged after the grace period; Read-Only reads only the system folder.
const local =
  readSource(new URL('../portable-launcher/PortableSaarCopiesLocal.cs', import.meta.url), 'utf8') +
  readSource(new URL('../portable-launcher/PortableSaarCopiesCommit.cs', import.meta.url), 'utf8');
const copies = readSource(new URL('../portable-launcher/PortableSaarCopies.cs', import.meta.url), 'utf8');
const storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8');
const policy = readSource(new URL('../portable-launcher/LauncherPolicy.cs', import.meta.url), 'utf8');
const commitFiles = readSource(new URL('../portable-launcher/PortableCommitFiles.cs', import.meta.url), 'utf8');

const section = (source: string, start: string, end: string) => {
  const from = source.indexOf(start),
    to = source.indexOf(end, from + 1);
  assert.ok(from >= 0 && to > from, `${start} … ${end}`);
  return source.slice(from, to);
};

const request = (copies: SaarRequest['copies']): SaarRequest => ({
  ...createSaarRequest(
    {
      person: {
        last: 'Example',
        first: 'Pat',
        middle: '',
        organization: 'GOV',
        email: 'pat.example@example.test',
        designation: 'CIV'
      },
      accountType: 'General',
      privilegedTypes: [],
      justification: 'Synthetic access.'
    },
    {id: 'req-1', now: '2026-12-01T15:00:00.000Z', actor: 'Synthetic Operator'}
  ),
  copies
});
const copy = (filename: string) => ({
  filename,
  sha256: 'a'.repeat(64),
  received: '2026-12-01T16:00:00.000Z',
  receivedBy: 'Synthetic Operator',
  signedStages: []
});

test('a copy is stored in the local copy only, numbered without listing the system folder, and audited by the page', () => {
  const store = section(local, 'public string StoreSaarCopy(', 'private static void WriteLocalSaarFile');
  assert.match(store, /LocalSaarCopiesRoot\(LocalWorkspaceRoot\(systemId\)\)/);
  assert.doesNotMatch(store, /SupportDirectory\(|SystemFile\(|AtomicWrite|AppendAudit|SaarRequestDirectory/);
  assert.doesNotMatch(copies + local, /SAAR COPY STORED/, 'the page records SAAR COPY ADDED with the name and hash');
  const localOnly = section(
    policy,
    'internal static bool StorageActionWritesOnlyLocalCopy',
    'internal static bool StorageActionUsesOperationReceipt'
  );
  assert.match(localOnly, /String\.Equals\(action, "saar-copy", StringComparison\.Ordinal\)/);
  const readOnly = section(
    policy,
    'internal static bool ReadOnlyStorageActionAllowed',
    'internal static long RequestBodyLimit'
  );
  assert.doesNotMatch(readOnly, /"saar-copy"/, 'Read-Only gains nothing');
  assert.equal(recordedSaarCopyNumber(request([])), 0);
  assert.equal(recordedSaarCopyNumber(request([copy('01.pdf'), copy('03.pdf')])), 3);
});

test('a read and an Outlook attachment use the local copy only in Full Access and only when it matches the record', () => {
  const read = section(local, 'public byte[] ReadSaarFile(', 'private byte[] LocalSaarCopy(');
  assert.match(
    read,
    /HoldsFullAccess\(systemId\) \? LocalSaarCopy\(systemId, requestId, filename, expectedSha256\) : null/
  );
  assert.match(read, /ReadAllBytesWithRetry\(path, SaarFormLimit\)/, 'the system-folder read is counted by the probe');
  assert.match(copies, /ReadSaarFile\(systemId, requestId, filename, sha256\)/);
  assert.match(copies, /text\(item, "sha256"\)/);
  assert.match(copies, /text\(request, "saarSha256"\)/);
  const attachments = accountCreationAttachments([request([copy('01.pdf')])]);
  assert.equal(attachments[0]?.sha256, 'a'.repeat(64), 'batch drafts send the recorded SHA-256');
});

test('Commit publishes after the conflict check and before the records, and cleans up only after they are committed', () => {
  const publish = section(
    storage,
    'public string PublishWorkspace(',
    'private PublicationEvidence PreparePublicationDestination('
  );
  const conflict = publish.indexOf('PublicationBaseMoved(RecordsChangedInSession)'),
    plan = publish.indexOf('PlanSaarCopyPublication('),
    copy = publish.indexOf('PublishSaarCopiesAtCommit('),
    records = publish.indexOf('SaveSharedSystemState(systemId, bytes, commitFileWarnings, beside, late)'),
    committed = publish.indexOf('"manifest-committed"'),
    cleanup = publish.indexOf('RemoveEndedSaarCopiesAfterCommit(');
  assert.ok(
    conflict > 0 && conflict < plan && plan < copy && copy < records && records < committed && committed < cleanup
  );
  const planner = section(
    local,
    'private List<SaarCopyPublication> PlanSaarCopyPublication(',
    'private static bool PublishedMarkerMatches('
  );
  assert.match(
    planner,
    /SaarText\(request, "status"\) != "open"/,
    'requests that ended in the session are never published'
  );
  assert.doesNotMatch(planner, /Root\(systemId\)|SupportDirectory|FileHashWithRetry|ReadAllBytesWithRetry/);
  // A copy the last committed records do not name is planned even when its local copy is gone, and the published
  // marker is trusted only for a copy they name.
  assert.match(planner, /TryReadLocalWorkspaceBaseDatabase\(workspaceRoot, out baseDatabase, out ignored\)/);
  assert.match(planner, /if \(committed && \(missing \|\| PublishedMarkerMatches\(source, hash\)\)\)\s*continue;/);
  assert.match(planner, /Missing = missing \}/);
  assert.doesNotMatch(planner, /!File\.Exists\(source\)\)\s*continue;/);
  assert.match(
    local,
    /if \(item\.Missing\)[\s\S]*?FileHashWithRetry\(destination, SaarFormLimit\)[\s\S]*?throw new FileNotFoundException/
  );
  // The collision check fails closed when the starting records cannot be read, and reads them before marking them read.
  assert.match(
    local,
    /if \(baseDatabase == null\)\s*return "the starting records saved in the local copy could not be read/
  );
  assert.match(local, /ValidateDatabase\(current\);[\s\S]*?referencesRead = true;/);
  assert.match(local, /"saar-copy-publish"/);
  assert.match(
    commitFiles,
    /return count \+ PendingSaarCopyCount\(workspaceRoot\) \+ PendingUnarchiveCount\(workspaceRoot\);/,
    'the fast path and status count waiting copies'
  );
  assert.match(storage, /QuarantineMismatchedSaarCopies\(systemId, workspaceRoot, manifestDatabase\);/);
});

test('the session status names waiting SAAR copies and the Recovery Center names their failures', () => {
  const base = {
    noChanges: false,
    stateHash: 'b'.repeat(64),
    databaseChangePending: false,
    pendingEvidenceCount: 0,
    interruptedRecovery: false,
    evidenceWorkPending: false,
    saved: '',
    backup: ''
  };
  assert.equal(
    decodeWorkspaceStatusResponse({...base, pendingFileCount: 3, pendingSaarCopyCount: 2}).pendingSaarCopyCount,
    2
  );
  assert.throws(() => decodeWorkspaceStatusResponse({...base, pendingFileCount: 1, pendingSaarCopyCount: -1}));
  assert.equal(waitingFilesText(3, 2), '1 report and 2 SAAR copies');
  assert.equal(waitingFilesText(1, 1), '1 SAAR copy');
  assert.equal(waitingFilesText(2), '2 reports');
  assert.equal(recoveryAction('saar-copy-publish'), 'Publishing a SAAR copy at Commit');
  assert.equal(recoveryAction('saar-copy-quarantine'), 'Setting aside a local SAAR copy');
});
