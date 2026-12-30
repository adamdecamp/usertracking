import assert from 'node:assert/strict';
import {test} from 'node:test';
import {startChecksFinding, startChecksRunning, type StartChecks} from '../app/application/start-checks.ts';
import {noHealthYet, shownHealth, storageHealthActions, type HealthState} from '../app/application/storage-health.ts';
import {
  openedHealth,
  quickOpenSlowText,
  quickOpenText,
  switchedToFullAccess,
  verificationSessionNotice,
  withQuickOpenText
} from '../app/application/storage-verification.ts';
import {decodeLeaseRenewResponse, decodeStorageVerificationResponse} from '../app/infrastructure/portable-contracts.ts';
import {StartChecksUnfinishedError} from '../app/portable-request-utils.ts';
import {readSource} from './support/read-source.ts';

// The page's half of the background start-up checks: the report on each lease renewal, and what it changes on the
// health line and in the notices. tests/PortableStartChecksRunTests.cs proves the launcher's answer.
const read = (path: string) => readSource(new URL(`../${path}`, import.meta.url), 'utf8');

const none: StartChecks = {
  state: 'none',
  stage: '',
  backup: '',
  filename: '',
  auditEntries: 0,
  backupRecoveryWarning: '',
  failure: null
};
const running: StartChecks = {...none, state: 'running', stage: 'records'};
const passed: StartChecks = {
  ...none,
  state: 'passed',
  backup: '2026-12-30T10:00:00.0000000Z',
  filename: 'snapshot-example.json.gz',
  auditEntries: 412
};
const unread: StartChecks = {...none, state: 'unread', stage: 'audit'};
const failed: StartChecks = {
  ...none,
  state: 'failed',
  stage: 'records',
  failure: {stage: 'records', message: 'Synthetic records failure.', atUtc: '2026-12-30T10:05:00.0000000Z'}
};
const findingText =
  'A check that finished after Full Access opened found a problem in the system folder: Synthetic records failure. ' +
  'Your saves still go to the local copy on this computer, and a normal Sync can still run. Commit Session, Full ' +
  'Rescan and any other action that changes records or documents in the system folder at once are refused, except a ' +
  'restore. Select Verify Storage to run the complete check again. If it fails, Log Off; your changes stay in the ' +
  'local copy. If the check also fails at the next Full Access start, R.A.P.T.O.R. opens Read-Only and shows the ' +
  'recovery choices.';
const findingAfterFullAccess =
    'The last check found a problem in the system folder: Synthetic records failure. The complete check runs again at ' +
    'the next Full Access start. If it fails, R.A.P.T.O.R. stays in Read-Only Access and shows the recovery choices.',
  unfinishedAfterFullAccess =
    'Full Access ended before the start-up checks were reported as finished. The system folder is checked again at the ' +
    'next Full Access start.';

test('the renewal decodes the launcher report in every state', () => {
  for (const startChecks of [none, running, {...running, stage: ''}, passed, unread, failed])
    assert.deepEqual(decodeLeaseRenewResponse({renewed: true, fullAccess: null, startChecks}), {
      renewed: true,
      startChecks
    });
});

test('a missing or malformed report never breaks a renewal and is no report', () => {
  for (const startChecks of [
    undefined,
    null,
    'passed',
    7,
    [],
    {},
    {...passed, state: 'done'},
    {...passed, state: undefined},
    {...running, stage: 'locks'},
    {...passed, auditEntries: -1},
    {...passed, auditEntries: '412'},
    {...passed, filename: null},
    {...passed, filename: 'x'.repeat(501)},
    {...passed, backup: 5},
    {...passed, backupRecoveryWarning: 'two\nlines'},
    {...passed, failure: failed.failure},
    {...failed, failure: null},
    {...failed, failure: 'broken'},
    {...failed, failure: {...failed.failure, stage: 'other'}},
    {...failed, failure: {...failed.failure, message: 4}},
    {...passed, failure: undefined}
  ])
    assert.deepEqual(
      decodeLeaseRenewResponse({renewed: true, fullAccess: null, startChecks}),
      {renewed: true},
      JSON.stringify(startChecks)
    );
  const fullAccess = {state: 'current', checkedAtUtc: '2026-12-30T10:00:00.000Z', lostAtUtc: null, reason: null};
  assert.deepEqual(decodeLeaseRenewResponse({renewed: true, fullAccess, startChecks: {state: 1}}), {
    renewed: true,
    fullAccess
  });
  assert.deepEqual(decodeLeaseRenewResponse({renewed: true, fullAccess, startChecks: failed}), {
    renewed: true,
    fullAccess,
    startChecks: failed
  });
});

test('each answered renewal keeps its report for its session, an absent one included', () => {
  const session = read('app/storage-session.ts');
  assert.match(
    session,
    /startChecksReports\.set\(`\$\{root\.systemId\}\\u0000\$\{sessionId\}`,result\.startChecks\);fullAccessWatches\.set\(/
  );
  assert.match(
    session,
    /export function lastStartChecks\(root:StorageRoot,sessionId:string\)\{return isPortableRoot\(root\)\?startChecksReports\.get\(`\$\{root\.systemId\}\\u0000\$\{sessionId\}`\):undefined;?\}/
  );
});

const hash = 'a'.repeat(64),
  system = 'system-1';
const answer = (extra: object = {}) =>
  decodeStorageVerificationResponse({
    saved: '2026-12-30T09:00:00Z',
    backup: '2026-12-30T08:00:00Z',
    filename: 'snapshot-example.json.gz',
    auditEntries: 412,
    auditHeadHash: hash,
    manifestSha256: hash,
    ...extra
  });
const quickAnswer = answer({deferred: true, recordsRead: false, backup: '', filename: ''});

/** The page's state and notices as useStorageHealth keeps them, with the changes applied at once. */
function session() {
  let state: HealthState = noHealthYet,
    fullAccess = true;
  const notices: string[] = [],
    actions = storageHealthActions(
      update => (state = update(state)),
      message => notices.push(message)
    );
  return {
    ...actions,
    notices,
    line: () => shownHealth(state, system, fullAccess),
    raw: () => state.health[system],
    leave: () => {
      fullAccess = false;
      actions.startChecksEnded();
    },
    /** What the page does when a check that opens Full Access has passed. */
    open: (result = quickAnswer) => {
      actions.startChecksOpened(system, result.deferred);
      actions.setStorageHealth(current => ({...current, [system]: openedHealth(result)}));
    }
  };
}
const saved = {status: 'healthy', message: 'Changes are saved on this computer.'} as const;
const runningText =
  "Full Access is open. The records file matches its checksum, and the audit-log entries added since this computer's " +
  'last check are in order. The checks of the records sections, the backup and the audit history are not finished ' +
  'yet. Commit and Full Rescan wait for these checks.';
const notFinishedRest =
  ' Commit will run the missing checks before it copies records or documents to the system folder. Full Rescan can ' +
  'start only after the checks pass. Select Verify Storage to run the complete check now.';

test('the check answer says whether checks were left open; anything but true is a complete answer', () => {
  assert.equal(quickAnswer.deferred, true);
  assert.equal(quickAnswer.recordsRead, false);
  assert.equal(answer({deferred: true, recordsRead: true, backup: '', filename: ''}).recordsRead, true);
  for (const extra of [
    {},
    {deferred: null, recordsRead: 1},
    {deferred: 'true', recordsRead: 'yes'},
    {deferred: false}
  ]) {
    const decoded = answer(extra);
    assert.equal(decoded.deferred, false, JSON.stringify(extra));
    assert.equal(decoded.recordsRead, false);
  }
  assert.equal(answer({auditVerification: 'new-lines'}).auditVerification, 'new-lines');
});

test('a fast start says at once what was checked and what is not finished, a complete start says what it says today', () => {
  const fast = session();
  fast.open();
  assert.deepEqual(fast.line(), {
    status: 'checking',
    lastSaved: '2026-12-30T09:00:00Z',
    lastBackup: '',
    message: runningText
  });
  const complete = session();
  complete.open(answer({checksumInitialized: true, backupRecoveryWarning: 'Synthetic backup warning.'}));
  assert.deepEqual(complete.line(), {
    status: 'healthy',
    lastSaved: '2026-12-30T09:00:00Z',
    lastBackup: '2026-12-30T08:00:00Z',
    message:
      'Records, backup snapshot-example.json.gz and 412 audit-log entries checked at start-up. First check recorded ' +
      'for these older records. Synthetic backup warning.'
  });
  assert.equal(
    openedHealth(answer(), ' Start-up times: x.').message?.endsWith('checked at start-up. Start-up times: x.'),
    true
  );
  assert.equal(openedHealth(quickAnswer, ' Start-up times: x.').message, '', 'the times are in the audit line');
});

test('the audit line of Switch to Full Access names only the checks that were made', () => {
  assert.equal(
    switchedToFullAccess(answer()),
    'ACCESS MODE SWITCH: Read-Only Access changed to Full Access after integrity verification and exclusive editor-lease acquisition'
  );
  assert.equal(
    switchedToFullAccess(quickAnswer),
    `ACCESS MODE SWITCH: Read-Only Access changed to Full Access; lock held; records checksum ${hash} and audit entries to 412 checked; records sections, backup and audit history checks running`
  );
});

test('a resumed local copy is still announced on a fast start, without claiming the complete check', () => {
  const resumed = answer({deferred: true, workspaceResumed: true, backup: '', filename: ''});
  assert.equal(
    verificationSessionNotice(resumed),
    'The protected local copy from the last Full Access session was resumed.'
  );
  assert.equal(
    verificationSessionNotice(answer({workspaceResumed: true})),
    'The protected local copy from the last Full Access session was resumed after verification.'
  );
});

test('the health line says what the quick check does, and after a while why it can take longer', async () => {
  const shown: string[] = [];
  let finish: (value: string) => void = () => undefined;
  const check = new Promise<string>(resolve => (finish = resolve)),
    opening = withQuickOpenText(message => shown.push(message), check, 5);
  assert.deepEqual(shown, [quickOpenText]);
  await new Promise(resolve => setTimeout(resolve, 40));
  assert.deepEqual(shown, [quickOpenText, quickOpenSlowText]);
  finish('answer');
  assert.equal(await opening, 'answer');
  // An answer, or a failure, in time stops the second text.
  const quick: string[] = [];
  await withQuickOpenText(message => quick.push(message), Promise.resolve(), 5);
  await assert.rejects(
    withQuickOpenText(message => quick.push(message), Promise.reject(new Error('offline')), 5),
    /offline/
  );
  await new Promise(resolve => setTimeout(resolve, 40));
  assert.deepEqual(quick, [quickOpenText, quickOpenText]);
});

test('the health line in each state after a fast start', () => {
  const line = (checks: StartChecks) => {
    const page = session();
    page.open();
    page.startChecksReported(system, checks);
    return {status: page.line()?.status, message: page.line()?.message};
  };
  assert.deepEqual(line(running), {status: 'checking', message: runningText});
  assert.deepEqual(line(passed), {
    status: 'healthy',
    message: 'Records, backup snapshot-example.json.gz and 412 audit-log entries checked.'
  });
  assert.equal(
    line({...passed, backupRecoveryWarning: 'Synthetic backup warning.'}).message,
    'Records, backup snapshot-example.json.gz and 412 audit-log entries checked. Synthetic backup warning.'
  );
  assert.deepEqual(line({...passed, filename: ''}), {status: 'healthy', message: 'The start-up checks are finished.'});
  for (const [stage, words] of [
    ['records', 'the records'],
    ['audit', 'the audit log'],
    ['backup', 'the backup']
  ] as const)
    assert.deepEqual(line({...unread, stage}), {
      status: 'error',
      message: `The start-up checks are not finished: ${words} could not be checked just now.${notFinishedRest}`
    });
  assert.deepEqual(line(none), {
    status: 'error',
    message: `The start-up checks are not finished.${notFinishedRest}`
  });
  assert.deepEqual(line(failed), {status: 'error', message: findingText});
});

test('after a complete check only a finding is shown', () => {
  const page = session();
  page.open(answer());
  const before = page.line();
  for (const checks of [none, running, passed, unread, undefined]) {
    page.startChecksReported(system, checks);
    assert.deepEqual(page.line(), before);
  }
  assert.deepEqual(page.notices, []);
  page.startChecksReported(system, failed);
  assert.equal(page.line()?.status, 'error');
  assert.ok(page.line()?.message?.startsWith(findingText));
  assert.deepEqual(page.notices, [findingText]);
});

test('no save tells the operator that all is healthy while checks run, were not finished, or found a problem', () => {
  for (const [checks, status, words] of [
    [running, 'checking', runningText],
    [
      unread,
      'error',
      'The start-up checks are not finished: the audit log could not be checked just now.' + notFinishedRest
    ],
    [failed, 'error', findingText]
  ] as const) {
    const page = session();
    page.open();
    page.startChecksReported(system, checks);
    page.updateHealth(system, {status: 'saving', message: 'Saving changes to the local copy…'});
    assert.equal(
      page.line()?.message,
      'Saving changes to the local copy…',
      'the save shows its own line while it runs'
    );
    page.updateHealth(system, {...saved, lastSaved: '2026-12-30T10:10:00Z'});
    assert.equal(page.line()?.status, status);
    assert.equal(page.line()?.message, `${words} ${saved.message}`);
    assert.equal(page.line()?.lastSaved, '2026-12-30T10:10:00Z');
  }
  // Also before the first renewal.
  const page = session();
  page.open();
  page.updateHealth(system, saved);
  assert.equal(page.line()?.status, 'checking');
});

test('a failed action keeps its words first while checks run', () => {
  const page = session();
  page.open();
  page.updateHealth(system, {status: 'error', message: 'Synthetic save failure.'});
  page.startChecksReported(system, running);
  assert.equal(page.line()?.status, 'error');
  assert.equal(page.line()?.message, `Synthetic save failure. ${runningText}`);
  page.startChecksReported(system, passed);
  assert.equal(page.line()?.message, 'Synthetic save failure.', 'the pass does not hide it');
  page.updateHealth(system, saved);
  page.startChecksReported(system, passed);
  assert.match(page.line()?.message ?? '', /^Records, backup snapshot-example/, 'and is told at a later renewal');
});

test('a pass is told once, and after a save in progress', () => {
  const page = session();
  page.open();
  page.updateHealth(system, {status: 'saving', message: 'Saving…'});
  page.startChecksReported(system, passed);
  assert.equal(page.line()?.message, 'Saving…');
  page.updateHealth(system, saved);
  assert.deepEqual([page.line()?.status, page.line()?.message], ['healthy', saved.message], 'nothing is open any more');
  page.startChecksReported(system, passed);
  assert.match(page.line()?.message ?? '', /^Records, backup snapshot-example/);
  assert.equal(page.line()?.lastBackup, passed.backup);
  page.updateHealth(system, saved);
  page.startChecksReported(system, passed);
  assert.equal(page.line()?.message, saved.message);
});

test('a finding shows its notice once and keeps standing; Verify Storage that passes ends both at once', () => {
  const page = session();
  page.open();
  page.startChecksReported(system, running);
  assert.deepEqual(page.notices, []);
  for (let renewal = 0; renewal < 3; renewal++) page.startChecksReported(system, failed);
  page.startChecksReported(system, undefined);
  assert.deepEqual(page.notices, [findingText]);
  assert.equal(page.line()?.message, findingText);
  // Verify Storage: its own line while it runs, then the finding again when it fails.
  page.updateHealth(system, {status: 'checking', message: 'Checking the records, backup and audit log…'});
  assert.equal(page.line()?.message, 'Checking the records, backup and audit log…');
  page.updateHealth(system, {status: 'error', message: 'Synthetic verification failure.'});
  assert.equal(page.line()?.message, `Synthetic verification failure. ${findingText}`);
  assert.deepEqual(page.notices, [findingText]);
  // It passes: recordVerificationRecovery, then its own line.
  page.startChecksOpened(system, answer().deferred);
  page.updateHealth(system, {status: 'healthy', message: 'Records, backup x and 412 audit-log entries checked.'});
  assert.deepEqual(page.notices, [findingText, '']);
  assert.deepEqual(
    [page.line()?.status, page.line()?.message],
    ['healthy', 'Records, backup x and 412 audit-log entries checked.']
  );
  // A renewal answered just before the pass may arrive after it; the next one puts it right.
  page.startChecksReported(system, failed);
  page.startChecksReported(system, passed);
  assert.equal(page.notices.at(-1), '');
  assert.deepEqual(
    [page.line()?.status, page.line()?.message],
    ['healthy', 'Records, backup x and 412 audit-log entries checked.']
  );
  // The same problem found again after a pass is a new finding.
  assert.ok(failed.failure);
  page.startChecksReported(system, {...failed, failure: {...failed.failure, atUtc: '2026-12-30T11:00:00.0000000Z'}});
  assert.equal(page.notices.at(-1), findingText);
});

test('a Commit that copied something ends what the page said about the checks', () => {
  const page = session();
  page.open();
  page.updateHealth(system, {status: 'healthy', message: 'Record changes were committed.'});
  page.startChecksOpened(system);
  assert.deepEqual([page.line()?.status, page.line()?.message], ['healthy', 'Record changes were committed.']);
});

test('after Full Access ended the line keeps a problem, and does not tell unfinished checks as passed', () => {
  const nothingWaits = 'No record or evidence changes are waiting in the local copy.';
  for (const [checks, words] of [
    [failed, findingAfterFullAccess],
    [running, unfinishedAfterFullAccess],
    [unread, unfinishedAfterFullAccess],
    [none, unfinishedAfterFullAccess]
  ] as const) {
    const page = session();
    page.open();
    page.startChecksReported(system, checks);
    // Switch to Read-Only with nothing to commit.
    page.updateHealth(system, {status: 'healthy', message: nothingWaits});
    page.leave();
    assert.deepEqual([page.line()?.status, page.line()?.message], ['error', `${words} ${nothingWaits}`]);
    page.updateHealth(system, {status: 'healthy', message: 'Read-Only Access is active.'});
    assert.equal(page.line()?.status, 'error');
    assert.doesNotMatch(page.line()?.message ?? '', /Verify Storage|Commit|Your saves|passed/);
    assert.equal(page.notices.at(-1), checks === failed ? '' : undefined, 'the notice about saves closes');
    // The next Full Access start that passes the complete check ends it.
    page.startChecksOpened(system, false);
    page.updateHealth(system, {status: 'healthy', message: 'Checked.'});
    assert.deepEqual([page.line()?.status, page.line()?.message], ['healthy', 'Checked.']);
  }
  const page = session();
  page.open();
  page.startChecksReported(system, passed);
  page.leave();
  assert.equal(page.line()?.status, 'healthy', 'checks that passed leave nothing standing');
});

test('a Commit that fails leaves the saving line, so a problem shows and Verify Storage can be selected', () => {
  const failure = new Error('A check of the system folder found a problem: Synthetic records failure.');
  for (const [checks, words] of [
    [failed, `${failure.message} ${findingText}`],
    [running, `${failure.message} ${runningText}`],
    [passed, failure.message]
  ] as const) {
    const page = session();
    page.open();
    page.startChecksReported(system, checks);
    page.updateHealth(system, {status: 'saving', message: 'Committing record changes to the system folder…'});
    page.publishFailed(system, failure);
    assert.deepEqual([page.line()?.status, page.line()?.message], ['error', words]);
  }
  // Refused because the checks have not finished: nothing failed, and the pass is told afterwards.
  const waiting = session();
  waiting.open();
  waiting.updateHealth(system, {status: 'saving', message: 'Checking…'});
  waiting.publishFailed(system, new StartChecksUnfinishedError('The start-up checks are still running.'));
  assert.deepEqual([waiting.line()?.status, waiting.line()?.message], ['checking', runningText]);
  waiting.startChecksReported(system, passed);
  assert.match(waiting.line()?.message ?? '', /^Records, backup snapshot-example/);
  // Without an open check there is nothing to wait for, so it is not shown as healthy.
  const complete = session();
  complete.open(answer());
  complete.updateHealth(system, {status: 'saving', message: 'Checking…'});
  complete.publishFailed(system, new StartChecksUnfinishedError('The start-up checks are still running.'));
  assert.equal(complete.line()?.status, 'error');
  // Stopped before it wrote its line: what is shown stays.
  const before = complete.raw();
  complete.publishFailed(system, failure);
  assert.deepEqual(complete.raw(), before);
  // Every publish, foreground and background, goes through the one place that calls it.
  const source = read('app/page.tsx');
  assert.match(
    source,
    /const result=await promise;[^}]*return result\}catch\(error\)\{publishFailed\(systemId,error\);throw error\}finally\{if\(publicationBySystem\.current/
  );
  assert.equal(source.split('publishFailed(').length - 1, 1);
});

test('the page: only the launch and Switch to Full Access ask for the quick check, and the notice comes first', () => {
  const page = read('app/page.tsx'),
    between = (from: string, to: string) => {
      const start = page.indexOf(from),
        end = page.indexOf(to, start);
      assert.ok(start >= 0 && end > start, from);
      return page.slice(start, end);
    },
    quick = /verifyMappedStorageHealth\(root,[a-zA-Z]+,true,'quick'\)/;
  const launch = between(
      '// This effect intentionally runs once after hydration',
      '// Persist only the actively leased system'
    ),
    change = between('async function switchAccessMode()', 'async function openOrganizationStatusFile(');
  assert.match(launch, quick);
  assert.match(change, quick);
  for (const [from, to] of [
    ['async function mapFolder(', 'async function scan('],
    ['async function reconnect()', 'async function restoreBackup('],
    ['async function restoreBackup(', 'async function verifyStorage()'],
    ['async function verifyStorage()', 'async function openAuditLog()'],
    ['async function completeLegacyWorkspaceRecovery(', 'function recordVerificationRecovery(']
  ] as const)
    assert.doesNotMatch(between(from, to), /'quick'/, from);
  // The notice is presented from the quick answer itself, before the records are taken over.
  assert.match(
    launch,
    /'quick'\)\)\);[^;]*presentLastLogon\(verification\.lastLogon,target,restored\.nextSystems\);if\(verification\.manifest\)await applyVerifiedSystemManifest/
  );
  // The page never waits for the background run: its report is read after a renewal and nowhere else.
  assert.equal(page.split('lastStartChecks(').length - 1, 1);
  assert.match(page, /startChecksReported\(systemId,lastStartChecks\(root,sessionId\)\)\}\}\)\.catch/);
  // A finding changes the health line and the notice only; it never ends the session.
  assert.doesNotMatch(
    read('app/application/storage-health.ts') + read('app/components/useStorageHealth.ts'),
    /setSessionState|setAccessMode|releaseLease|blocked/
  );
  // Every check that passes goes through one place, which opens or ends the state of the start-up checks.
  assert.equal(page.split('recordVerificationRecovery(').length - 1, 8, 'seven checks and the declaration');
  assert.match(page, /result:StorageVerificationResult\)\{[^{]*startChecksOpened\(systemId,result\.deferred\);/);
  assert.match(
    page,
    /const health=healthOf\(effectiveSelected\)\?\?/,
    'the operator sees the line with the checks in it'
  );
  assert.match(page, /if\(!result\.noChanges\)startChecksOpened\(systemId\);return result/);
  assert.equal(startChecksRunning.message, runningText);
});

test('the status line shows a check under way and a problem in full', () => {
  assert.match(
    read('app/globals.css'),
    /\.storage-health\.checking \.health-summary small,\.storage-health\.error \.health-summary small\{display:block\}/
  );
});

test('a finding whose message has no end gets one', () => {
  assert.ok(failed.failure);
  assert.match(
    startChecksFinding({...failed, failure: {...failed.failure, message: 'Synthetic failure'}}) ?? '',
    /: Synthetic failure\. Your saves/
  );
  assert.equal(startChecksFinding(passed), null);
  assert.equal(startChecksFinding(undefined), null);
});

test('what the texts say holds in the code', () => {
  const page = read('app/page.tsx'),
    card = read('app/components/StorageHealthCard.tsx'),
    policy = read('portable-launcher/LauncherPolicy.cs'),
    run = read('portable-launcher/PortableStartChecksRun.cs');
  // Verify Storage is the button's name; it is off while the health line says checking, on for an error.
  assert.match(card, /Verify Storage/);
  assert.match(
    page,
    /verifyDisabled=\{!rootFor\(effectiveSelected\)\|\|health\.status==='saving'\|\|health\.status==='checking'\}/
  );
  // The restores are let through while a finding stands.
  const exempt = policy.slice(policy.indexOf('internal static bool StartChecksExempt('));
  for (const action of ['restore', 'catalog-restore-previous', 'verify'])
    assert.ok(exempt.slice(0, exempt.indexOf('StorageQueueWaitMilliseconds')).includes(`"${action}"`), action);
  // The report the decoder reads is the one the launcher writes.
  for (const name of ['state', 'stage', 'backup', 'filename', 'auditEntries', 'backupRecoveryWarning', 'failure'])
    assert.ok(run.includes(`{ "${name}", `) || run.includes(`"${name}",`), name);
});
