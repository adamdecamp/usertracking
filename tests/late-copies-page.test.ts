import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import ts from 'typescript';
import {decodeCommitJobStatus} from '../app/application/background-commit.ts';
import {CommitSaveGuard, SaveDuringCommitError} from '../app/application/commit-save-guard.ts';
import {
  LateCopiesWatch,
  copiesActionText,
  copiesLogOffText,
  copiesWait,
  logOffAfterCopies,
  refuseDuringCopies
} from '../app/application/late-copies.ts';
import {
  prepareOrganizationNotice,
  type OrganizationNoticeInput,
  type OrganizationNoticeServices
} from '../app/application/organization-notice.ts';
import {startLauncherProtectedOperation} from '../app/infrastructure/launcher-session-client.ts';
import {CommitCopiesRunningError, startChecksRefusal} from '../app/portable-request-utils.ts';
import {readSource} from './support/read-source.ts';

// The parts of page.tsx that run while the last Commit still writes its copies, cut from the page and run with synthetic
// requests. Synthetic names, ids and addresses only.
const page = readFileSync(new URL('../app/page.tsx', import.meta.url), 'utf8').replace(/\r\n/g, '\n');
/** The source from one text to the next, which starts after it. */
function cut(from: string, to: string) {
  const start = page.indexOf(from),
    end = page.indexOf(to, start);
  assert.ok(start >= 0 && end > start, from);
  return page.slice(start, end);
}
/** Runs page source with everything it uses, and returns what the last statement gives. */
function run(source: string, environment: Record<string, unknown>): unknown {
  const {outputText} = ts.transpileModule(source, {
    compilerOptions: {target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.ESNext}
  });
  return new Function(...Object.keys(environment), outputText)(...Object.values(environment));
}
const sleep = (ms: number) => new Promise<void>(resolve => setTimeout(resolve, ms)),
  status = (overrides: Record<string, unknown> = {}) =>
    decodeCommitJobStatus({
      enabled: true,
      active: true,
      jobId: 'job-1',
      handedOff: true,
      phase: 'marker-clear-pending',
      outcome: 'running',
      error: '',
      nextRetryUtc: '',
      progressPhase: '',
      processed: 0,
      total: 0,
      publishedFiles: 1,
      completedFiles: 1,
      warnings: [],
      editing: true,
      finalManifestSha256: 'a'.repeat(64),
      summary: {saved: '2026-12-31T10:00:00Z'},
      ...overrides
    });
/** A watch of one system whose copies end when the test says so. */
function copiesOf(systemId: string) {
  let end = () => undefined as void;
  const ended = new Promise<void>(resolve => {
      end = resolve;
    }),
    copies = new LateCopiesWatch(() => undefined);
  copies.follow(systemId, status(), {
    read: async () => {
      await ended;
      return status({editing: false, active: false, outcome: 'completed'});
    },
    delay: sleep,
    changes: () => 0,
    copiesShown: () => undefined,
    copiesEnded: () => undefined
  });
  return {copies, end: () => end()};
}

/** The saves, the Commit and the part of Log Off around them, for the records of one render. */
function logOffPage(copies: LateCopiesWatch) {
  const log: string[] = [],
    guard = new CommitSaveGuard(),
    hashes = {current: new Map<string, string>()},
    source = [
      cut('  async function writeSystemManifest(', '  async function saveRecognitionAliases('),
      cut('  async function publishSystemWorkspace(', '  async function publishRecords('),
      '  async function logOffPart() {',
      cut('          const release = await logOffAfterCopies(', '          logOffWarnings = publication.warningCount;'),
      '  }',
      // It only adds the time limit to the same call.
      '  const publishForShutdown = (root, systemId) => publishSystemWorkspace(root, systemId);',
      '  return {save: nextUsers => writeSystemManifest(root, systemId, systems, nextUsers), logOffPart};'
    ].join('\n'),
    environment = {
      root: 'root',
      systemId: 'sys',
      systems: [],
      recognitionAliases: [],
      commitSaves: guard,
      SaveDuringCommitError,
      committedStateHashes: hashes,
      storageHealth: {},
      updateHealth: () => undefined,
      isPortableRoot: () => true,
      trackedBackupWrite: (write: () => Promise<unknown>) => write(),
      throwIfSyncCancelled: () => undefined,
      requireActiveLease: async () => undefined,
      portableNetworkWriteTimeoutMs: 1,
      systemCommitState: async (_systems: unknown, users: unknown) => ({stateHash: JSON.stringify(users)}),
      systemCommitPayload: async (_systems: unknown, users: unknown) => ({
        stateHash: JSON.stringify(users),
        database: users,
        csv: ''
      }),
      portableRequest: async (_root: unknown, action: string, init: {body: string}) => {
        await sleep(20);
        log.push(`${action} ${init.body}`);
      },
      decodeJsonResponse: async () => ({saved: 'now', unchanged: false}),
      decodeStateCommitResponse: undefined,
      saveGenerations: {advance: () => undefined},
      sessionId: 'session',
      afterStartChecks: (_root: unknown, _session: unknown, next: () => unknown) => next(),
      recordQueuedMoves: async (_root: unknown, _system: unknown, systems: unknown, users: unknown) => ({
        systems,
        users,
        warnings: []
      }),
      publicationPhaseLabel: () => '',
      queuedMovesPhase: '',
      withMoveWarnings: (result: unknown) => result,
      publishRecords: async (_root: unknown, systemId: string, _systems: unknown, users: unknown) => {
        await copies.ended(systemId);
        log.push(`published ${JSON.stringify(users)}`);
        return {};
      },
      lateCopies: copies,
      logOffAfterCopies,
      logOffRequest: {},
      startLauncherProtectedOperation: async () => {
        log.push('hold');
        return () => void log.push('release');
      },
      setSessionMessage: (text: string) => void log.push(text)
    },
    // What run gives has no type of its own.
    render = (users: unknown) =>
      run(source, {...environment, users, savedChanges: guard.changes()}) as {
        save: (users: unknown) => Promise<unknown>;
        logOffPart: () => Promise<unknown>;
      };
  return {log, hashes, guard, render};
}

test('Log Off during the copies never saves over a record that another save changed since the click', async () => {
  const before = ['as committed'],
    edited = ['edited'];
  for (const clickAfter of [0, 30]) {
    const {copies, end} = copiesOf('sys'),
      {log, hashes, render} = logOffPage(copies);
    hashes.current.set('sys', JSON.stringify(before));
    const shown = render(before),
      edit = shown.save(edited);
    await sleep(clickAfter);
    const logOff = assert.rejects(shown.logOffPart(), /The change is kept in the local copy/);
    await sleep(60);
    end();
    await logOff;
    await edit;
    assert.deepEqual(
      log.filter(line => line !== 'hold' && line !== 'release'),
      ['state-commit {"database":["edited"],"csv":""}'],
      `${clickAfter} ms: the edit stays the last save, and nothing older is committed`
    );
    assert.equal(log.at(-1), 'release');
    assert.equal(hashes.current.get('sys'), JSON.stringify(edited));
  }
});

test('Log Off during the copies saves what is on the screen once and commits it after them', async () => {
  const {copies, end} = copiesOf('sys'),
    {log, hashes, render} = logOffPage(copies);
  hashes.current.set('sys', JSON.stringify(['as committed']));
  const logOff = render(['on the screen']).logOffPart();
  await sleep(60);
  const saved = ['hold', 'state-commit {"database":["on the screen"],"csv":""}', copiesLogOffText];
  assert.deepEqual(log, saved);
  end();
  await logOff;
  assert.deepEqual(log, [...saved, 'published ["on the screen"]', 'release']);
});

test('Log Off selected while the Commit still publishes holds the launcher until its own Commit and saves nothing', async () => {
  const copies = new LateCopiesWatch(() => undefined),
    {log, guard, render} = logOffPage(copies);
  let ended = () => undefined as void;
  const running = guard.commit(
      'sys',
      0,
      async () => true,
      () =>
        new Promise<void>(resolve => {
          ended = resolve;
        })
    ),
    logOff = render(['on the screen']).logOffPart();
  await sleep(10);
  ended();
  await Promise.all([running, logOff]);
  assert.deepEqual(log, ['hold', 'published ["on the screen"]', 'release']);
  // With no Commit at all, Log Off is as it always was.
  const alone = logOffPage(copies);
  await alone.render(['on the screen']).logOffPart();
  assert.deepEqual(alone.log, ['published ["on the screen"]']);
});

test('the launcher is told of the end only when the last protected operation has ended', async () => {
  const sent: string[] = [],
    before = {window: globalThis.window, fetch: globalThis.fetch};
  Object.assign(globalThis, {
    window: {__portableHost: true, setInterval: () => 1, clearInterval: () => undefined},
    fetch: async (path: string) => {
      sent.push(path.replace('/api/operation-', ''));
      return new Response('{}');
    }
  });
  try {
    const commit = await startLauncherProtectedOperation(),
      logOff = await startLauncherProtectedOperation();
    commit();
    commit();
    await sleep(5);
    assert.deepEqual(sent, ['active', 'active'], 'Log Off still holds it');
    logOff();
    await sleep(5);
    assert.deepEqual(sent, ['active', 'active', 'idle']);
    (await startLauncherProtectedOperation())();
    await sleep(5);
    assert.deepEqual(sent.slice(3), ['active', 'idle']);
  } finally {
    Object.assign(globalThis, before);
  }
});

test('no draft is recorded while it would have to wait for the copies', async () => {
  const {copies, end} = copiesOf('sys'),
    calls: string[] = [];
  const draft = run(
    `${cut('  async function prepareIndividualNotificationDraft(', '  async function saveUser(')}
  return prepareIndividualNotificationDraft;`,
    {
      refuseDuringCopies,
      rootFor: () => {
        calls.push('started');
        throw new Error('The system folder is not mapped.');
      }
    }
  ) as (user: {systemId: string}, issues: unknown[]) => Promise<unknown>;
  await assert.rejects(draft({systemId: 'sys'}, []), {message: copiesActionText});

  const record = (name: string) => {
      calls.push(name);
      throw new Error(`${name} must not run`);
    },
    services: OrganizationNoticeServices = {
      portable: true,
      storeReport: async () => record('report'),
      audit: async () => record('audit'),
      recordHistory: async () => record('history'),
      draft: async () => record('draft')
    },
    input: OrganizationNoticeInput = {
      system: {id: 'sys', name: 'Test System', type: 'IS', organization: 'ORG', archived: false},
      organization: 'ORG',
      groupEmails: ['group@example.test'],
      entries: [],
      operator: 'TEST',
      generatedAt: new Date('2026-12-31T10:00:00Z'),
      noticeId: 'A1B2C3D4'
    };
  await assert.rejects(prepareOrganizationNotice(input, services), {message: copiesActionText});
  assert.deepEqual(calls, []);
  assert.equal(copiesWait('sys'), copiesActionText);
  assert.equal(copiesWait('other'), '');

  end();
  await copies.ended('sys');
  assert.equal(copiesWait('sys'), '');
  refuseDuringCopies('sys');
  await assert.rejects(draft({systemId: 'sys'}, []), /not mapped/);
  await assert.rejects(prepareOrganizationNotice(input, services), /No ORG user/);

  // It is told in its own words, without an error report or an audit entry.
  const refusal = startChecksRefusal(new CommitCopiesRunningError(copiesActionText), 'The draft was not opened.');
  assert.equal(refusal?.audit, 'skipped');
  assert.equal(refusal?.errorReport, '');
  assert.equal(refusal?.message, `${copiesActionText}\n\nThe draft was not opened.`);
});

test('every window that audits a draft before it asks for it waits first', () => {
  for (const [file, start, first] of [
    ['MessageAutomation.tsx', 'async function openOutlook(', 'await appendAudit('],
    ['AllUsersEmail.tsx', 'const open=async(', 'await audit('],
    ['OrganizationStatusModal.tsx', 'async function emailSnapshot(', 'await services.audit('],
    ['ShareWithOrganizationsModal.tsx', 'async function emailEach(', 'await services.audit('],
    ['ComplianceReportModal.tsx', 'async function generate(', 'await storeComplianceReport(']
  ] as const) {
    const source = readSource(new URL(`../app/components/${file}`, import.meta.url), 'utf8'),
      body = source.slice(source.indexOf(start)),
      waits = body.search(/if\(waits\)\{/);
    assert.ok(source.includes(start) && waits > 0 && waits < body.indexOf(first), file);
    assert.match(body.slice(0, waits), /const waits=.*copiesWait/, file);
  }
});
