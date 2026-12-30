import assert from 'node:assert/strict';
import {test} from 'node:test';
import {
  nothingShownYet,
  startChecksFinding,
  startChecksUpdate,
  type StartChecks,
  type StartChecksShown
} from '../app/application/start-checks.ts';
import {decodeLeaseRenewResponse} from '../app/infrastructure/portable-contracts.ts';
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
const opened = {auditEntries: 400};
const findingText =
  'A check that finished after Full Access opened found a problem in the system folder: Synthetic records failure. ' +
  'Your saves still go to the local copy on this computer. Commit Session and other changes to the records and ' +
  'documents in the system folder are refused, except a restore. Select Verify Storage to run the complete check ' +
  'again. If it fails, Log Off; your changes stay in the local copy. If the check also fails at the next Full Access ' +
  'start, R.A.P.T.O.R. opens Read-Only and shows the recovery choices.';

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

test('the health line in each state after a start that left checks to the background', () => {
  const line = (checks: StartChecks) => startChecksUpdate(checks, nothingShownYet, opened).health;
  assert.deepEqual(line(running), {
    status: 'checking',
    message:
      'Full Access is open. The records checksum and 400 audit-log entries are in order. The checks of the records ' +
      'sections, the backup and the audit history are not finished yet. Commit waits for these checks.'
  });
  assert.deepEqual(line(passed), {
    status: 'healthy',
    lastBackup: passed.backup,
    message: 'Records, backup snapshot-example.json.gz and 412 audit-log entries checked.'
  });
  assert.equal(
    line({...passed, backupRecoveryWarning: 'Synthetic backup warning.'})?.message,
    'Records, backup snapshot-example.json.gz and 412 audit-log entries checked. Synthetic backup warning.'
  );
  const rest =
    ' Commit will run the missing checks before it copies records or documents to the system folder. Select Verify ' +
    'Storage to run the complete check now.';
  for (const [stage, words] of [
    ['records', 'the records'],
    ['audit', 'the audit log'],
    ['backup', 'the backup']
  ] as const)
    assert.deepEqual(line({...unread, stage}), {
      status: 'error',
      message: `The start-up checks are not finished: ${words} could not be checked just now.${rest}`
    });
  assert.deepEqual(line(none), {status: 'error', message: `The start-up checks are not finished.${rest}`});
  assert.deepEqual(line(failed), {status: 'error', message: findingText});
});

test('after a complete check only a finding is shown', () => {
  for (const checks of [none, running, passed, unread])
    assert.deepEqual(startChecksUpdate(checks, nothingShownYet, null), {
      shown: {state: checks.state, finding: ''},
      health: null,
      notice: undefined
    });
  const found = startChecksUpdate(failed, nothingShownYet, null);
  assert.deepEqual(found.health, {status: 'error', message: findingText});
  assert.equal(found.notice, findingText);
});

test('a finding shows its notice once, stays on the health line, and a passed check closes the notice', () => {
  let shown: StartChecksShown = nothingShownYet;
  const renewal = (checks: StartChecks | undefined) => {
    const update = startChecksUpdate(checks, shown, opened);
    shown = update.shown;
    return update;
  };
  assert.equal(renewal(running).notice, undefined);
  assert.equal(renewal(failed).notice, findingText);
  for (let repeat = 0; repeat < 3; repeat++) {
    const again = renewal(failed);
    assert.equal(again.notice, undefined);
    assert.equal(again.health?.message, findingText);
  }
  assert.deepEqual(renewal(undefined), {shown, health: null, notice: undefined}, 'no report changes nothing');
  assert.equal(renewal(failed).notice, undefined, 'a renewal without a report does not repeat the notice');
  const cleared = renewal(passed);
  assert.equal(cleared.notice, '', 'the complete check passed: the notice is closed');
  assert.equal(cleared.health, null, 'Verify Storage wrote the health line');
  assert.equal(renewal(passed).notice, undefined);
  assert.ok(failed.failure);
  assert.equal(
    renewal({...failed, failure: {...failed.failure, atUtc: '2026-12-30T11:00:00.0000000Z'}}).notice,
    findingText,
    'the same problem found again after a pass is a new finding'
  );
});

test('a pass is told once, and never for a new system folder, which had no backup to check', () => {
  const first = startChecksUpdate(passed, {state: 'running', finding: ''}, opened);
  assert.equal(first.health?.status, 'healthy');
  assert.equal(startChecksUpdate(passed, first.shown, opened).health, null);
  assert.equal(startChecksUpdate({...passed, filename: ''}, {state: 'running', finding: ''}, opened).health, null);
});

test('a save in progress keeps its health line; the result follows at the next renewal, the notice does not wait', () => {
  const during = startChecksUpdate(passed, {state: 'running', finding: ''}, opened, 'saving');
  assert.equal(during.health, null);
  assert.equal(startChecksUpdate(passed, during.shown, opened, 'healthy').health?.status, 'healthy');
  const found = startChecksUpdate(failed, {state: 'running', finding: ''}, opened, 'saving');
  assert.equal(found.health, null);
  assert.equal(found.notice, findingText);
  assert.equal(startChecksUpdate(failed, found.shown, opened, 'healthy').health?.message, findingText);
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
