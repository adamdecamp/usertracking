import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';
import {daysUntilDueFor, directoryStatusFor, evidenceDateFor, statusFor} from '../app/user-status-utils.ts';
import {sha256Digest} from '../app/pdf-check-handler.ts';
import {fileTokenList} from '../app/filename-utils.ts';
import type {UserRecord} from '../app/domain/tracker-models.ts';

// Synthetic data only.
const user = (overrides: Partial<UserRecord> = {}): UserRecord => ({
  id: 'u1',
  systemId: 's1',
  organization: 'GOV',
  affiliatedOrganizations: [],
  last: 'Shaw',
  first: 'Vivian',
  middle: '',
  email: 'vivian.shaw@example.test',
  disabled: false,
  roles: ['General'],
  privilegedTypes: [],
  privilegedUsernames: [],
  artifacts: [{kind: 'User Agreement', filename: 'Shaw_Vivian_(GOV)_User_Agreement_01JAN2026.pdf'}],
  changes: [],
  ...overrides
});

test('cached evidence dates follow every input that decides them', () => {
  const asOf = new Date('2026-12-10T12:00:00Z'),
    first = user(),
    date = evidenceDateFor(first, 'User Agreement', asOf);
  assert.equal(date?.toISOString().slice(0, 10), '2026-01-01');
  assert.equal(evidenceDateFor(first, 'User Agreement', asOf)?.getTime(), date?.getTime(), 'the same answer twice');
  evidenceDateFor(first, 'User Agreement', asOf)!.setFullYear(1999);
  assert.equal(evidenceDateFor(first, 'User Agreement', asOf)?.getTime(), date?.getTime(), 'callers get a copy');
  assert.equal(statusFor(first, 'DoD Cyber Cert', asOf), 'Missing');

  const updated = {
    ...first,
    artifacts: [
      ...first.artifacts,
      {kind: 'User Agreement', filename: 'Shaw_Vivian_(GOV)_User_Agreement_01DEC2026.pdf'}
    ]
  };
  assert.equal(evidenceDateFor(updated, 'User Agreement', asOf)?.toISOString().slice(0, 10), '2026-12-01');

  // A future-dated file counts once its day arrives, so the cache is per day.
  const future = user({
    artifacts: [{kind: 'User Agreement', filename: 'Shaw_Vivian_(GOV)_User_Agreement_20DEC2026.pdf'}]
  });
  assert.equal(evidenceDateFor(future, 'User Agreement', asOf), undefined);
  assert.equal(
    evidenceDateFor(future, 'User Agreement', new Date('2026-12-20T12:00:00Z'))?.toISOString().slice(0, 10),
    '2026-12-20'
  );

  // Disabling a user changes which SAARs count.
  const saar = user({
      artifacts: [{kind: 'SAAR', filename: 'Shaw_Vivian_(GOV)_DISABLED_GEN_SAAR_01MAR2026.pdf'}]
    }),
    disabledSaar = evidenceDateFor(saar, 'SAAR', asOf);
  assert.notEqual(
    evidenceDateFor({...saar, disabled: true}, 'SAAR', asOf)?.getTime(),
    disabledSaar?.getTime() ?? 'none',
    'a disabled user is judged again'
  );
});

test('status, due days and directory status agree with the cached date', () => {
  const asOf = new Date('2026-12-10T12:00:00Z'),
    soon = user({
      artifacts: [{kind: 'User Agreement', filename: 'Shaw_Vivian_(GOV)_User_Agreement_20DEC2025.pdf'}]
    });
  assert.equal(statusFor(soon, 'User Agreement', asOf), 'Current');
  assert.equal(typeof daysUntilDueFor(soon, 'User Agreement', asOf), 'number');
  assert.equal(directoryStatusFor(soon, 'User Agreement', asOf), 'Due Within 30 Days');
});

test('the PDF digest is unchanged by skipping the copy', async () => {
  const bytes = new TextEncoder().encode('%PDF-1.7 synthetic'),
    shared = new Uint8Array(new SharedArrayBuffer(bytes.length));
  shared.set(bytes);
  const expected = 'sha256 of the same bytes';
  assert.equal(await sha256Digest(bytes), await sha256Digest(shared), expected);
  assert.equal(await sha256Digest(bytes.subarray(1)), await sha256Digest(shared.subarray(1)), 'views keep their range');
});

test('Sync reuses what its content check learned and the directory filters cheaply first', () => {
  const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8'),
    storage = readSource(new URL('../app/evidence-storage.ts', import.meta.url), 'utf8'),
    handler = readSource(new URL('../app/pdf-check-handler.ts', import.meta.url), 'utf8');
  assert.match(
    page,
    /item=>syncDigests\.current\.find\(item\)\?\.saarFields\?\.fillable,line=>run\.audits\.push\(line\)\)/
  );
  assert.match(
    storage,
    /const fillable=knownFillable\?\.\(item\);if\(fillable!==undefined\)return\{item,flattened:!fillable\};/
  );
  assert.match(handler, /pdfSha256=inspected\.pdfBytes===request\.bytes\?containerSha256:/);
  assert.match(page, /const directoryQuery=useDeferredValue\(query\)/);
  assert.ok(
    page.indexOf('userMatchesDirectoryQuery(u,directoryQuery)') < page.indexOf('matchesSaarFilter(u,saarFilter,asOf)'),
    'the search filter runs before the status filters'
  );
});

test('a record changed in place is judged again', () => {
  const asOf = new Date('2026-12-10T12:00:00Z'),
    record = user();
  assert.equal(evidenceDateFor(record, 'User Agreement', asOf)?.toISOString().slice(0, 10), '2026-01-01');
  record.artifacts.push({kind: 'User Agreement', filename: 'Shaw_Vivian_(GOV)_User_Agreement_02FEB2026.pdf'});
  assert.equal(evidenceDateFor(record, 'User Agreement', asOf)?.toISOString().slice(0, 10), '2026-02-02');
  record.artifacts[1] = {kind: 'User Agreement', filename: 'Shaw_Vivian_(GOV)_User_Agreement_03MAR2026.pdf'};
  assert.equal(evidenceDateFor(record, 'User Agreement', asOf)?.toISOString().slice(0, 10), '2026-03-03');
  record.disabled = true;
  record.artifacts.length = 0;
  assert.equal(evidenceDateFor(record, 'User Agreement', asOf), undefined);
});

test('the filename cache drops its oldest entry at the limit instead of emptying', () => {
  const kept = 'Shaw_Vivian_(GOV)_User_Agreement_01JAN2026.pdf',
    tokens = fileTokenList(kept);
  for (let index = 0; index < 100_050; index++) fileTokenList(`Synthetic_${index}_Note.pdf`);
  assert.deepEqual(fileTokenList(kept), tokens, 'an evicted name is parsed again to the same result');
  assert.deepEqual(fileTokenList('Synthetic_100049_Note.pdf'), ['SYNTHETIC', '100049', 'NOTE', 'PDF']);
  const source = readSource(new URL('../app/filename-utils.ts', import.meta.url), 'utf8');
  assert.match(source, /cache\.delete\(cache\.keys\(\)\.next\(\)\.value/);
  assert.doesNotMatch(source, /cache\.clear\(\)/);
});

test('Save checks the state hash before it builds the database and CSV', () => {
  const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8'),
    stateCheck = page.indexOf('if(knownHash===currentHash)return'),
    payload = page.indexOf('const{stateHash,database,csv}=await systemCommitPayload(');
  assert.ok(stateCheck > 0 && payload > stateCheck, 'an unchanged save returns before the payload is built');
  assert.match(page, /const\{stateHash:currentHash\}=await systemCommitState\(/);
});

test('Sync Review and Contact Users look users up instead of searching for each row', () => {
  const review = readSource(new URL('../app/components/SyncReview.tsx', import.meta.url), 'utf8'),
    identity = readSource(new URL('../app/components/SyncIdentityReview.tsx', import.meta.url), 'utf8'),
    messages = readSource(new URL('../app/components/MessageAutomation.tsx', import.meta.url), 'utf8');
  assert.doesNotMatch(review, /pending\.users\.find\(/);
  assert.match(review, /matchedPage=paginateItems\(matchedCandidates,matchedListPage,matchedListPageSize\)/);
  assert.match(review, /<CleanupPagination\{\.\.\.matchedPage\} onPage=\{setMatchedListPage\}\/>/);
  assert.doesNotMatch(identity, /users\.(find|some)\(user=>user\.id===item\.matchToUserId\)/);
  assert.match(messages, /\},\[users,systems,sys,org,selectedKind,state,allDocuments,minute\]\)/);
  assert.match(messages, /allDocuments\?overdueOrMissingNotices\(/);
});

test('the launcher reuses verified work only while the bytes are unchanged', () => {
  const storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8'),
    helpers = readSource(new URL('../portable-launcher/PortableSpeedHelpers.cs', import.meta.url), 'utf8');
  assert.match(storage, /manifestCacheMemo\.TryGetValue\(path \+ "\|" \+ protectedHash/);
  assert.match(storage, /string protectedHash = Sha256Bytes\(protectedBytes\)/);
  assert.match(storage, /ReadProtectedLocalJsonBytes\(bytes, "workspace-database", ManifestLimit\)/);
  assert.match(storage, /Sha256Bytes\(WriteProtectedLocalJson\(path, "workspace-database", clear\)\)/);
  assert.match(
    storage,
    /SameFileLength\(indexPath, bytes\.LongLength\) && SameFileLength\(localPath, bytes\.LongLength\)\) continue;/
  );
  assert.match(helpers, /\[ThreadStatic\] private static SHA256 threadSha256;/);
});

test('directory rows are memoized and evaluated at a whole minute, and Sync batches its Incomplete audit lines', () => {
  const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8'),
    row = readSource(new URL('../app/components/DirectoryRow.tsx', import.meta.url), 'utf8'),
    storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8'),
    helpers = readSource(new URL('../portable-launcher/PortableSpeedHelpers.cs', import.meta.url), 'utf8');
  assert.match(row, /export const DirectoryRow=memo\(function DirectoryRow/);
  assert.match(row, /const asOf=new Date\(asOfMinute\*60_000\)/);
  assert.match(page, /directoryAsOfMinute=Math\.floor\(Date\.now\(\)\/60_000\)/);
  assert.match(page, /const openDirectoryUser=useCallback\(/);
  assert.doesNotMatch(page, /directoryAsOf=new Date\(\)/);
  assert.match(storage, /AppendPreservedIncompleteAudits\(systemId, root, preservedAudits, errors\);/);
  assert.doesNotMatch(storage, /hash = Sha256Bytes\(File\.ReadAllBytes\(source\)\)/);
  assert.match(helpers, /AppendAuditBatch\(systemId, batch\.Select\(item => item\.Item1\)\.ToArray\(\)\);/);
  assert.match(helpers, /item\.Item3\["auditRecorded"\] = true;/);
});

test('waitForIdle resolves once the browser is idle and resolves false when the check is abandoned', async () => {
  const {waitForIdle} = await import('../app/idle-wait.ts');
  assert.equal(await waitForIdle(new AbortController().signal), true);
  const stopped = new AbortController();
  stopped.abort();
  assert.equal(await waitForIdle(stopped.signal), false);
  const later = new AbortController(),
    pending = waitForIdle(later.signal);
  later.abort();
  assert.equal(await pending, false);
  const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
  assert.match(
    page,
    /if\(!\(await waitForIdle\(controller\.signal\)\)\)return;const\{stateHash\}=await systemCommitState\(systems,users,effectiveSelected\)/
  );
});

test('hot filename patterns are compiled once, and mapped Full Rescan reads metadata several files at a time', () => {
  const helpers = readSource(new URL('../portable-launcher/PortableSpeedHelpers.cs', import.meta.url), 'utf8'),
    storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8'),
    evidence = readSource(new URL('../app/evidence-storage.ts', import.meta.url), 'utf8');
  assert.match(helpers, /RegexOptions\.IgnoreCase \| RegexOptions\.CultureInvariant \| RegexOptions\.Compiled/);
  for (const name of ['IncompleteMarker', 'DisabledMarker', 'ConflictSuffix', 'LongMonthNames', 'EvidenceDateIso'])
    assert.match(helpers, new RegExp(`private static readonly Regex ${name} = new Regex\\(`));
  assert.match(storage, /return IncompleteMarker\.IsMatch\(filename \?\? ""\);/);
  assert.match(storage, /foreach \(Match match in pattern\.Matches\(value\)\)/);
  assert.doesNotMatch(storage, /Regex\.Matches\(value, pattern/);
  assert.match(evidence, /metadata=await mapWithConcurrency\(files,8,/);
  assert.match(evidence, /for\(const\[index,\{path,filename,ref\}\] of files\.entries\(\)\)/);
});
