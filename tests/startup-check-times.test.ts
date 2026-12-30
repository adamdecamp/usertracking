import assert from 'node:assert/strict';
import {test} from 'node:test';
import {auditEntryParts} from '../app/application/audit-entry.ts';
import {
  organizationListFailed,
  organizationListRecovery,
  readOnlyRecoveryFor
} from '../app/application/read-only-recovery.ts';
import {startupCheckTimer, startupCheckTimes} from '../app/application/storage-verification.ts';
import {
  decodeLeaseAcquireResponse,
  decodeStorageVerificationResponse
} from '../app/infrastructure/portable-contracts.ts';
import {RuntimeDecodeError} from '../app/infrastructure/runtime-decoders.ts';
import {lastLogonFromAudit} from '../app/last-logon-utils.ts';
import {readSource} from './support/read-source.ts';

// Start-up, step 1: the storage check says how long each of its stages took, and the page says how long taking Full
// Access and the whole check took. The operator reads both without opening a log: at the end of the session-start
// audit line and of the storage status line. The organization list, which only the Sync scope uses, is read after the
// Previous Application Logon notice instead of before Full Access is taken.

const hash = 'a'.repeat(64),
  stages = {records: 40_200, audit: 95_040, backup: 30_449, localCopy: 3_000},
  answer = {
    saved: '2026-12-29T00:00:00Z',
    backup: '2026-12-29T00:00:00Z',
    filename: 'user-tracker-2026-12-29T00-00-00-0000000Z.json.gz',
    auditEntries: 12,
    auditHeadHash: hash,
    manifestSha256: hash
  },
  complete = {deferred: false, manifestSha256: hash, auditEntries: 12},
  page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8'),
  startup = page.slice(
    page.indexOf('// This effect intentionally runs once after hydration'),
    page.indexOf('// Persist only the actively leased system')
  );

test('the times are worded with what the audit check did', () => {
  assert.equal(
    startupCheckTimes(2_100, 171_000, {auditVerification: 'full-chain', stageMilliseconds: stages}),
    'taking Full Access 2.1 s; system folder check 171.0 s (records 40.2 s; audit log 95.0 s, complete history; backup 30.4 s; local copy 3.0 s)'
  );
  assert.equal(
    startupCheckTimes(900, 4_250, {
      auditVerification: 'verified-checkpoint',
      stageMilliseconds: {records: 2_000, audit: 849, backup: 1_000, localCopy: 0}
    }),
    'taking Full Access 0.9 s; system folder check 4.3 s (records 2.0 s; audit log 0.8 s, file sizes and times; backup 1.0 s; local copy 0.0 s)'
  );
});

test('a part that was not measured is left out, never guessed', () => {
  // A fast start reads the entries added since the last check and checks no backup.
  assert.equal(
    startupCheckTimes(900, 4_250, {
      deferred: true,
      auditVerification: 'new-lines',
      stageMilliseconds: {records: 2_000, audit: 849, backup: 0, localCopy: 0}
    }),
    'taking Full Access 0.9 s; system folder check 4.3 s (records 2.0 s; audit log 0.8 s, added entries; local copy 0.0 s)'
  );
  assert.equal(startupCheckTimes(2_100, 171_000, {}), 'taking Full Access 2.1 s; system folder check 171.0 s');
  assert.equal(
    startupCheckTimes(undefined, undefined, {stageMilliseconds: stages}),
    'system folder check: records 40.2 s; audit log 95.0 s; backup 30.4 s; local copy 3.0 s',
    'without the kind of audit check, none is named'
  );
  assert.equal(startupCheckTimes(undefined, 1_000, {}), 'system folder check 1.0 s');
  assert.equal(startupCheckTimes(undefined, undefined, {}), '');
  assert.equal(startupCheckTimes(-5, 0, {}), 'taking Full Access 0.0 s; system folder check 0.0 s');
});

test('the timer measures each wait from the call until its answer', async () => {
  let clock = 1_000;
  const timer = startupCheckTimer(() => clock),
    later = <T>(ms: number, value: T) =>
      new Promise<T>(resolve => {
        queueMicrotask(() => {
          clock += ms;
          resolve(value);
        });
      });
  assert.doesNotMatch(timer.sessionStart(complete), /TIMES/, 'nothing measured, nothing said');
  assert.equal(timer.statusNote({}), '');
  const lease = decodeLeaseAcquireResponse({acquired: true});
  assert.equal(await timer.fullAccess(later(2_100, lease)), lease, 'the answer is passed through');
  clock += 60_000; // time between the two waits belongs to neither
  const result = await timer.check(
    later(171_000, {auditVerification: 'full-chain' as const, stageMilliseconds: stages})
  );
  const times =
    'taking Full Access 2.1 s; system folder check 171.0 s (records 40.2 s; audit log 95.0 s, complete history; backup 30.4 s; local copy 3.0 s)';
  assert.equal(
    timer.sessionStart({...complete, ...result}),
    `${timer.sessionStart(complete).split(';').slice(0, 3).join(';')}; STARTUP CHECK TIMES: ${times}`
  );
  assert.equal(timer.statusNote(result), ` Start-up times: ${times}.`);
});

test('a wait that fails is not reported as a time', async () => {
  const timer = startupCheckTimer(() => 0),
    failure = new Error('The system folder did not answer.');
  await assert.rejects(timer.check(Promise.reject(failure)), error => error === failure);
  assert.equal(
    timer.sessionStart({...complete, stageMilliseconds: stages}).split('; STARTUP CHECK TIMES: ')[1],
    'system folder check: ' + 'records 40.2 s; audit log 95.0 s; backup 30.4 s; local copy 3.0 s'
  );
  assert.equal(startupCheckTimer(() => 0).statusNote({}), '');
});

test('the session-start line stays one audit entry and one logon', () => {
  const day = 24 * 60 * 60 * 1000,
    longest = startupCheckTimes(1_000 * day, 1_000 * day, {
      auditVerification: 'verified-checkpoint',
      stageMilliseconds: {records: day, audit: day, backup: day, localCopy: day}
    }),
    line = `FULL ACCESS SESSION START: startup health verified; manifest SHA-256 ${hash}; selected saved folder mapping restored; STARTUP CHECK TIMES: ${longest}`;
  assert.deepEqual(auditEntryParts(line), [line], 'a second entry would count as an action of the session');
  const entry = (sequence: number, action: string) => ({
      version: 1 as const,
      sequence,
      timestampUtc: `2026-12-29T00:00:0${sequence}.0000000Z`,
      actor: 'EXAMPLE\\operator',
      action,
      previousHash: hash,
      entryHash: hash
    }),
    record = lastLogonFromAudit([entry(1, 'EDIT SYSTEM: name'), entry(2, line)]);
  assert.equal(record.accessMode, 'Full Access');
  assert.equal(record.actionCount, 0, 'the times are part of the logon line, not an action after it');
  assert.match(startup, /await appendAudit\(times\.sessionStart\(verification\),target\)/);
});

test('the page times taking Full Access and the check, and shows them on the status line', () => {
  assert.match(startup, /times=startupCheckTimer\(\)/);
  assert.match(startup, /const startupLease=await times\.fullAccess\(acquireLeaseOrTakeOver\(root,sessionId\)\);/);
  assert.match(startup, /times\.check\(verifyMappedStorageHealth\(root,target,true,'quick'\)\)\);/);
  assert.match(startup, /\[target\]:openedHealth\(verification,times\.statusNote\(verification\)\)/);
});

test('Full Access reads the organization list after the notice; a failure still ends the start in Read-Only', () => {
  const load = 'await loadOrganizations();',
    readOnly = startup.indexOf("if(accessMode==='read-only'){"),
    lease = startup.indexOf('times.fullAccess('),
    refused = startup.indexOf('if(!startupLease.acquired){'),
    check = startup.indexOf('times.check('),
    notice = startup.indexOf('presentLastLogon(verification.lastLogon,target,restored.nextSystems);'),
    active = startup.indexOf("setSessionState('active');", notice);
  assert.ok(
    readOnly > 0 && lease > readOnly && refused > lease && check > refused && notice > check && active > notice
  );
  assert.equal(startup.split(load).length - 1, 3, 'once on each of the three ways a start can go');
  assert.equal(startup.split('organizationFolderNames(').length - 1, 1, 'and nowhere else');
  assert.match(
    startup,
    /const loadOrganizations=async\(\)=>\{try\{setSyncOrganizations\(await organizationFolderNames\(root\)\)\}catch\(error\)\{organizationsFailed=true;throw error\}\};/
  );
  // Read-Only: before its own try, so a failure reaches the outer handler, as it did.
  assert.ok(startup.startsWith(`${load}try{`, readOnly + "if(accessMode==='read-only'){".length));
  // Full Access refused: before the notice of that path, outside the check's try.
  assert.ok(startup.startsWith(load, refused + 'if(!startupLease.acquired){'.length));
  // Full Access given: after the notice is presented and the checked records are taken over, and before the session is
  // made active.
  assert.ok(
    startup.startsWith(
      'if(verification.manifest)await applyVerifiedSystemManifest(target,verification.manifest);' +
        `recordVerificationRecovery(target,verification);${load}`,
      notice + 'presentLastLogon(verification.lastLogon,target,restored.nextSystems);'.length
    )
  );
  assert.ok(startup.indexOf(load, notice) < active);
  // Nothing waits for the list between taking Full Access and the notice.
  assert.doesNotMatch(startup.slice(refused, notice).replace(load, ''), /loadOrganizations|organizationFolderNames/);
  // Inside the check's try a failed list gives Full Access back and ends in Read-Only with its own words. It does not
  // go to the outer handler, whose words say the system folder could not be checked: here the check has passed.
  assert.match(
    startup,
    /\}catch\(error\)\{if\(organizationsFailed\)\{await releaseLease\(root,sessionId\);return organizationListRecovery\(error,target,reportOperationalError,activateReadOnlyRecovery\)\}if\(await offerLegacyWorkspaceRecovery\(error,root,target,'Startup storage verification failed\.'\)\)return;/
  );
  assert.equal(startup.split('organizationsFailed').length - 1, 3, 'declared, set by the list alone, read once');
  assert.match(startup, /reportOperationalError\('Shared storage verification failed\.',error,localResult\.target/);
});

test('a failed organization list after a passed check is not called a failed check', async () => {
  const failure = new Error('The local working database could not be read.'),
    calls: unknown[][] = [];
  await organizationListRecovery(
    failure,
    'system-1',
    async (...report) => {
      calls.push(['report', ...report]);
      return {message: 'REPORTED', detail: 'DETAIL'};
    },
    async (...activate) => {
      calls.push(['activate', ...activate]);
    }
  );
  assert.deepEqual(calls, [
    ['report', organizationListFailed, failure, 'system-1', {audit: false}],
    [
      'activate',
      'system-1',
      organizationListFailed,
      failure,
      'Full Access was not opened. Read-Only Access remains available. REPORTED',
      'DETAIL'
    ]
  ]);
  assert.equal(
    organizationListFailed,
    'The system folder passed its start-up check, but the organization folder list could not be read.'
  );
  // Words in the failure never turn it into a records, audit or local-copy recovery, and no backup restore is offered.
  for (const detail of [
    'The local working database could not be read.',
    'The records catalog checksum is invalid.',
    'The audit hash chain is invalid.',
    'The shared folder is offline.'
  ]) {
    const recovery = readOnlyRecoveryFor('system-1', organizationListFailed, new Error(detail));
    assert.equal(recovery.title, 'Organization Folders Could Not Be Listed');
    assert.equal(recovery.context, organizationListFailed);
    assert.equal(recovery.detail, detail);
    assert.equal(recovery.backupRestoreAvailable, false);
    assert.equal(
      recovery.guidance,
      'Read-Only lookup remains available. Retry Full Access; the system folder is checked again before Full Access opens.'
    );
    assert.doesNotMatch(`${recovery.title} ${recovery.guidance}`, /could not be (?:checked|verified)|backup/i);
  }
  assert.equal(
    readOnlyRecoveryFor('system-1', 'Startup storage verification failed.', new Error('unexpected')).title,
    'Full Access Could Not Be Verified',
    'other failures are worded as before'
  );
});

test('the check answer carries the stage times and the kind of audit check', () => {
  const decoded = decodeStorageVerificationResponse({
    ...answer,
    auditVerification: 'full-chain',
    stageMilliseconds: stages
  });
  assert.equal(decoded.auditVerification, 'full-chain');
  assert.deepEqual(decoded.stageMilliseconds, stages);
  assert.equal(
    decodeStorageVerificationResponse({...answer, auditVerification: 'verified-checkpoint'}).auditVerification,
    'verified-checkpoint'
  );
  const day = 24 * 60 * 60 * 1000,
    longest = {records: day, audit: day, backup: day, localCopy: day};
  assert.deepEqual(
    decodeStorageVerificationResponse({...answer, stageMilliseconds: longest}).stageMilliseconds,
    longest,
    'one day, the most the launcher answers, is accepted'
  );
  const plain = decodeStorageVerificationResponse(answer);
  assert.equal(plain.auditVerification, undefined, 'a folder opened through the browser has neither');
  assert.equal(plain.stageMilliseconds, undefined);
  for (const bad of [
    {auditVerification: 'partial'},
    {auditVerification: 1},
    {stageMilliseconds: null},
    {stageMilliseconds: []},
    {stageMilliseconds: {records: 1, audit: 1, backup: 1}},
    {stageMilliseconds: {...stages, audit: -1}},
    {stageMilliseconds: {...stages, backup: 1.5}},
    {stageMilliseconds: {...stages, localCopy: '3000'}},
    {stageMilliseconds: {...stages, records: 24 * 60 * 60 * 1000 + 1}}
  ])
    assert.throws(
      () => decodeStorageVerificationResponse({...answer, ...bad}),
      RuntimeDecodeError,
      JSON.stringify(bad)
    );
});

test('the launcher times the four stages of the check and saves the checkpoint after a complete start-up check', () => {
  const storage = readSource(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8'),
    lastLogon = readSource(new URL('../portable-launcher/PortableLastLogon.cs', import.meta.url), 'utf8'),
    verify = storage.slice(
      storage.indexOf('public string VerifyLatest('),
      storage.indexOf('public void FinalizeMappedBackups()')
    );
  const order = [
    'var clock = new StageClock();',
    'ReadManifestFullyVerified(',
    'clock.End("records");',
    'VerifyAuditChainForStartup(',
    'clock.End("audit");',
    'VerifyManifestChecksum(manifestPath, false);',
    'clock.End("records");',
    'TryLatestVerifiedSnapshot(',
    'clock.End("backup");',
    'SaveLocalManifestCache(',
    'QuarantineMismatchedSaarCopies(systemId, workspaceRoot, manifestDatabase);',
    'clock.End("localCopy");',
    '{ "stageMilliseconds", clock.Stages },'
  ];
  let from = 0;
  for (const step of order) {
    const at = verify.indexOf(step, from);
    assert.ok(at >= from, `${step} comes in order`);
    from = at + step.length;
  }
  // Every check the start-up made before is still made: the catalog is read and compared a second time.
  assert.match(verify, /if \(File\.Exists\(manifestPath \+ "\.sha256"\)\) manifestSha256 = VerifyManifestChecksum\(/);
  assert.match(
    lastLogon,
    /else if \(locked == null && cached == null\) SaveStartupAuditCheckpoint\(directory, full\);/
  );
  // The launcher never answers a stage time the page refuses: both stop at one day.
  assert.match(lastLogon, /internal const long StageLimitMilliseconds = 24L \* 60 \* 60 \* 1000;/);
  assert.match(
    lastLogon,
    /Stages\[stage\] = Math\.Min\(StageLimitMilliseconds, \(long\)Stages\[stage\] \+ Math\.Max\(0L, milliseconds\)\);/
  );
  assert.match(
    readSource(new URL('../app/infrastructure/portable-contracts.ts', import.meta.url), 'utf8'),
    /numberValue\(stages\[key\],context,`\$\.stageMilliseconds\.\$\{key\}`,0,24\*60\*60\*1000\)/
  );
  assert.match(
    lastLogon,
    /full\.AnchorHash = ExpectedLocalAuditAnchorHash\(root\);\s*SaveAuditCheckpoint\(directory, full\);/,
    'the anchor this Windows user last verified is kept'
  );
});
