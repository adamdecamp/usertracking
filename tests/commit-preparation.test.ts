import test from 'node:test';
import assert from 'node:assert/strict';

import {
  drainQueuedEvidenceMoves,
  queuedMovesPhase,
  withMoveWarnings,
  type QueuedMovesResult
} from '../app/application/commit-preparation.ts';
import type {PendingEvidenceOperations} from '../app/application/pending-evidence-commit.ts';
import {movePhaseLabel, publicationPhaseLabel} from '../app/application/publication-progress.ts';
import {newPendingEvidenceMove, type PendingEvidenceMove} from '../app/domain/pending-evidence-moves.ts';
import type {Artifact, SystemRecord, UserRecord} from '../app/domain/tracker-models.ts';
import {elementAt} from './support/defined.ts';
import {readSource} from './support/read-source.ts';

// Local-first PR 8h (BG-7): every publish runs the queued file moves first, from one place, and the records it then
// publishes are the same whether the Commit runs in the foreground or is handed to the background job. With the
// launcher the move routes only record each move in the local copy; what happens on the system folder is decided
// inside the Commit, for both kinds alike (tests/PortableShareMovesParityTests.cs runs the same rows there). Synthetic
// records only.

const at = '2026-12-01T12:00:00.000Z';
const user = (id: string, last: string, artifacts: Artifact[], extra: Partial<UserRecord> = {}): UserRecord => ({
  id,
  systemId: 's1',
  organization: 'GOV',
  affiliatedOrganizations: [],
  last,
  first: 'Test',
  middle: '',
  email: `${id}@example.test`,
  disabled: false,
  roles: ['General'],
  privilegedUsernames: [],
  privilegedTypes: [],
  artifacts,
  ...extra
});
const file = (last: string, kind: string, token: string, folder = 'GOV DoD Cyber Cert', name = ''): Artifact => ({
  kind,
  filename: name || `${last}_Test_(GOV)_${token}_01OCT2026.pdf.zip`,
  path: `Organizations/GOV/${folder}/${name || `${last}_Test_(GOV)_${token}_01OCT2026.pdf.zip`}`,
  sha256: 'a'.repeat(64)
});
const move = (
  work: PendingEvidenceMove['work'],
  person: {id: string; last: string; first: string},
  extra: Partial<PendingEvidenceMove> = {}
): PendingEvidenceMove => ({...newPendingEvidenceMove(work, person, 'Operator', {}, at), ...extra});
const system = (moves: PendingEvidenceMove[]): SystemRecord => ({
  id: 's1',
  name: 'Test System',
  type: 'Test',
  organization: 'GOV',
  archived: false,
  ...(moves.length ? {pendingEvidenceMoves: moves} : {})
});
const other: SystemRecord = {id: 's2', name: 'Other System', type: 'Test', organization: 'GOV', archived: false};
const archived = (path: string) => path.replace(/\/[^/]+\/([^/]+)$/, '/GOV Archive/2026-12-01/$1');

class LocalFileMissing extends Error {}
class LeaseLost extends Error {}

/**
 * The move routes as the launcher answers them since local-first PR 8c: a committed file is recorded in the local
 * copy's move ledger and its new path returned, whatever the system folder holds (a missing or locked file there is
 * found by the Commit). A route can still fail on its own: LOCAL-MISSING when the local file is gone, LOCAL-BUSY when
 * the local copy is busy.
 */
function launcherRoutes(
  calls: string[],
  overrides: Partial<PendingEvidenceOperations> = {}
): PendingEvidenceOperations {
  return {
    archive: async (_owner, artifact) => {
      const path = artifact.path ?? artifact.filename;
      calls.push(`archive ${path}`);
      if (artifact.filename.includes('LOCAL-MISSING')) throw new LocalFileMissing('The local file is gone.');
      if (artifact.filename.includes('LOCAL-BUSY')) throw new Error('The local copy is busy.');
      return archived(path);
    },
    relabel: async next => {
      calls.push(`relabel ${next.last}`);
      return {
        user: {
          ...next,
          artifacts: next.artifacts.map(item => ({
            ...item,
            filename: item.filename.replace('_Test_', '_Renamed_'),
            path: item.path?.replace('_Test_', '_Renamed_')
          }))
        },
        issues: 0,
        detail: ''
      };
    },
    restoreSaar: async next => {
      calls.push(`restore ${next.last}`);
      const restored = `Organizations/GOV/GOV SAAR/${next.last}_Test_(GOV)_GEN_SAAR_01OCT2026.pdf.zip`;
      return {
        artifact: {kind: 'SAAR', filename: restored.split('/').at(-1) ?? restored, path: restored},
        destination: restored
      };
    },
    archiveDeletedUser: async deleted => {
      calls.push(`delete ${deleted.last}`);
      return deleted.last === 'Blocked'
        ? {moved: [], missingErrors: [], blockingErrors: ['Blocked.pdf.zip: the local copy is busy.']}
        : {
            moved: [
              {
                source: 'Organizations/GOV/GOV SAAR/Left.pdf.zip',
                destination: 'Organizations/GOV/GOV Archive/2026-12-01/Left.pdf.zip'
              }
            ],
            missingErrors: [],
            blockingErrors: []
          };
    },
    isArchived: path => / Archive\//i.test(path),
    isMissing: error => error instanceof LocalFileMissing,
    isFatal: error => error instanceof LeaseLost,
    describe: error => (error instanceof Error ? error.message : 'failed'),
    actor: 'Operator',
    now: () => at,
    ...overrides
  };
}

type Publish = {mode: 'foreground' | 'background'; systems: SystemRecord[]; users: UserRecord[]};
type Run = {
  calls: string[];
  saved: {systems: SystemRecord[]; users: UserRecord[]}[];
  audits: string[][];
  published: Publish[];
  result?: QueuedMovesResult;
  error?: unknown;
};

/**
 * publishSystemWorkspace as page.tsx runs it: the drain, then the publish of the records it returns, either in the
 * foreground (workspace-publish) or handed to the background job (commit-start). Both get the drained records.
 */
async function publish(
  mode: Publish['mode'],
  systems: SystemRecord[],
  users: UserRecord[],
  overrides: Partial<PendingEvidenceOperations> = {}
): Promise<Run> {
  const run: Run = {calls: [], saved: [], audits: [], published: []};
  try {
    run.result = await drainQueuedEvidenceMoves({
      systemId: 's1',
      systems,
      users,
      operations: () => launcherRoutes(run.calls, overrides),
      save: async (saved, savedUsers) => {
        run.saved.push({systems: saved, users: savedUsers});
      },
      audit: async lines => {
        run.audits.push(lines);
      }
    });
    run.published.push({mode, systems: run.result.systems, users: run.result.users});
  } catch (error) {
    run.error = error;
  }
  return run;
}

/** Both kinds of Commit, which must agree on everything but the mode. */
async function bothCommits(systems: () => SystemRecord[], users: () => UserRecord[], overrides = {}) {
  // The same records (request ids included) for both.
  const records = {systems: systems(), users: users()};
  const foreground = await publish(
      'foreground',
      structuredClone(records.systems),
      structuredClone(records.users),
      overrides
    ),
    background = await publish(
      'background',
      structuredClone(records.systems),
      structuredClone(records.users),
      overrides
    );
  const strip = (run: Run) => ({
    calls: run.calls,
    saved: run.saved,
    audits: run.audits,
    published: run.published.map(item => ({systems: item.systems, users: item.users})),
    warnings: run.result?.warnings,
    error: run.error === undefined ? undefined : String(run.error)
  });
  assert.deepEqual(strip(background), strip(foreground), 'the background Commit publishes what the foreground does');
  return foreground;
}

const queueOf = (run: Run) => run.result?.systems.find(item => item.id === 's1')?.pendingEvidenceMoves ?? [];
const paths = (records: UserRecord[], id: string) =>
  records.find(item => item.id === id)?.artifacts.map(item => item.path) ?? [];
const auditText = (run: Run) => run.audits.flat().join('\n');

test('nothing queued: the records are published as given, and nothing is saved or audited', async () => {
  const users = [user('u1', 'Doe', [file('Doe', 'DoD Cyber Cert', 'DoD_Cyber_Cert')])],
    systems = [system([]), other];
  let built = 0;
  const result = await drainQueuedEvidenceMoves({
    systemId: 's1',
    systems,
    users,
    operations: () => {
      built++;
      return launcherRoutes([]);
    },
    save: async () => assert.fail('nothing is saved'),
    audit: async () => assert.fail('nothing is audited')
  });
  assert.equal(result.systems, systems);
  assert.equal(result.users, users);
  assert.deepEqual(result.warnings, []);
  assert.equal(built, 0, 'the storage operations are not even built');
  assert.deepEqual(withMoveWarnings({saved: at}, []), {saved: at});
  assert.deepEqual(withMoveWarnings({saved: at}, ['w']), {saved: at, moveWarnings: ['w']});
});

test('the drain saves the moved records once, then writes one audit batch, and leaves other systems alone', async () => {
  const disabled = user('u1', 'Away', [file('Away', 'DoD Cyber Cert', 'DoD_Cyber_Cert')], {disabled: true});
  const order: string[] = [];
  const progress: [number, number, string][] = [];
  const result = await drainQueuedEvidenceMoves({
    systemId: 's1',
    systems: [system([move('archive-user', disabled)]), other],
    users: [disabled],
    operations: () => launcherRoutes([], {onProgress: (done, total, label) => progress.push([done, total, label])}),
    save: async (saved, savedUsers) => {
      order.push('save');
      assert.equal(saved.find(item => item.id === 's1')?.pendingEvidenceMoves, undefined, 'saved after the drain');
      assert.equal(
        saved.find(item => item.id === 's2'),
        other
      );
      assert.deepEqual(paths(savedUsers, 'u1'), [archived(file('Away', '', 'DoD_Cyber_Cert').path ?? '')]);
    },
    audit: async lines => {
      order.push(`audit ${lines.length}`);
    }
  });
  assert.deepEqual(order, ['save', 'audit 1']);
  assert.deepEqual(progress, [
    [0, 1, 'Away, Test'],
    [1, 1, '']
  ]);
  assert.equal(
    result.systems.find(item => item.id === 's2'),
    other
  );
  assert.equal(queuedMovesPhase, 'Recording queued file moves');
});

// The parity table: one row per case, each run through both kinds of Commit.
test('archive-user: one batch per user gives the same records and audit lines as one file at a time', async () => {
  const people = () => [
    user(
      'u1',
      'Doe',
      [file('Doe', 'DoD Cyber Cert', 'DoD_Cyber_Cert'), file('Doe', 'SAAR', 'GEN_SAAR', 'GOV Archive/2026-11-01')],
      {disabled: true}
    )
  ];
  const queue = () => [system([move('archive-user', elementAt(people(), 0))])];
  const single = await bothCommits(queue, people);
  const batched = await bothCommits(queue, people, {
    archiveMany: async (_owner: UserRecord, artifacts: Artifact[]) =>
      artifacts.map((artifact): {ok: true; value: string} => ({ok: true, value: archived(artifact.path ?? '')}))
  });
  assert.deepEqual(batched.published, single.published);
  assert.deepEqual(batched.audits, single.audits);
  assert.deepEqual(paths(single.published[0]?.users ?? [], 'u1'), [
    'Organizations/GOV/GOV Archive/2026-12-01/Doe_Test_(GOV)_DoD_Cyber_Cert_01OCT2026.pdf.zip',
    'Organizations/GOV/GOV Archive/2026-11-01/Doe_Test_(GOV)_GEN_SAAR_01OCT2026.pdf.zip'
  ]);
  assert.deepEqual(queueOf(single), []);
});

test('missing file: a committed file is recorded for Commit; only a local route that finds no file drops it', async () => {
  // The file is gone from the system folder, but the route records the move locally; the Commit then finds it missing
  // and reverts the record to the old path with a review line (PortableShareMovesParityTests.cs, row "missing").
  const committed = () => [
    user('u1', 'Gone', [file('Gone', 'DoD Cyber Cert', 'DoD_Cyber_Cert')], {disabled: true}),
    user('u2', 'Local', [file('Local', 'DoD Cyber Cert', '', 'GOV DoD Cyber Cert', 'LOCAL-MISSING.pdf.zip')], {
      disabled: true
    })
  ];
  const run = await bothCommits(() => [system(committed().map(item => move('archive-user', item)))], committed);
  const published = run.published[0]?.users ?? [];
  assert.deepEqual(paths(published, 'u1'), [
    'Organizations/GOV/GOV Archive/2026-12-01/Gone_Test_(GOV)_DoD_Cyber_Cert_01OCT2026.pdf.zip'
  ]);
  assert.deepEqual(paths(published, 'u2'), ['Organizations/GOV/GOV DoD Cyber Cert/LOCAL-MISSING.pdf.zip']);
  assert.deepEqual(queueOf(run), [], 'neither request waits: one is recorded, the other has nothing left to move');
  assert.match(auditText(run), /Gone, Test; archived 1 disabled-user file/);
  assert.match(auditText(run), /Local, Test; archived 0 disabled-user files; 1 missing: LOCAL-MISSING\.pdf\.zip/);
});

test('busy: a locked system folder file is recorded for Commit; a local route that fails keeps the request', async () => {
  // A lock on the system folder is met by the Commit, which leaves the move for review with Try Again
  // (PortableShareMovesParityTests.cs, row "busy"); a route that fails here keeps the request for the next Commit.
  const people = () => [
    user('u1', 'Locked', [file('Locked', 'DoD Cyber Cert', 'DoD_Cyber_Cert')], {disabled: true}),
    user('u2', 'Busy', [file('Busy', 'DoD Cyber Cert', '', 'GOV DoD Cyber Cert', 'LOCAL-BUSY.pdf.zip')], {
      disabled: true
    })
  ];
  const run = await bothCommits(() => [system(people().map(item => move('archive-user', item)))], people);
  const published = run.published[0]?.users ?? [];
  assert.deepEqual(paths(published, 'u1'), [
    'Organizations/GOV/GOV Archive/2026-12-01/Locked_Test_(GOV)_DoD_Cyber_Cert_01OCT2026.pdf.zip'
  ]);
  assert.deepEqual(paths(published, 'u2'), ['Organizations/GOV/GOV DoD Cyber Cert/LOCAL-BUSY.pdf.zip']);
  assert.deepEqual(
    queueOf(run).map(item => item.userId),
    ['u2'],
    'the kept request is in the published records'
  );
  assert.deepEqual(run.result?.warnings, ['LOCAL-BUSY.pdf.zip: The local copy is busy.']);
});

test('a lost lease stops both kinds of Commit before anything is saved, audited or published', async () => {
  const people = () => [user('u1', 'Doe', [file('Doe', 'DoD Cyber Cert', 'DoD_Cyber_Cert')], {disabled: true})];
  const run = await bothCommits(() => [system([move('archive-user', elementAt(people(), 0))])], people, {
    archive: async () => {
      throw new LeaseLost('Full Access was lost.');
    }
  });
  assert.ok(run.error instanceof LeaseLost);
  assert.deepEqual([run.saved, run.audits, run.published], [[], [], []]);
});

test('requests follow the records at Commit: renames run before archives, and stale requests are skipped', async () => {
  const people = () => [
    user('u1', 'Back', [file('Back', 'DoD Cyber Cert', 'DoD_Cyber_Cert')]),
    user('u2', 'Away', [file('Away', 'DoD Cyber Cert', 'DoD_Cyber_Cert')], {disabled: true})
  ];
  const run = await bothCommits(() => {
    const [back, away] = [elementAt(people(), 0), elementAt(people(), 1)];
    return [system([move('archive-user', back), move('archive-user', away), move('relabel-user', away)])];
  }, people);
  assert.deepEqual(run.calls, [
    'relabel Away',
    'archive Organizations/GOV/GOV DoD Cyber Cert/Away_Renamed_(GOV)_DoD_Cyber_Cert_01OCT2026.pdf.zip'
  ]);
  assert.deepEqual(paths(run.published[0]?.users ?? [], 'u2'), [
    'Organizations/GOV/GOV Archive/2026-12-01/Away_Renamed_(GOV)_DoD_Cyber_Cert_01OCT2026.pdf.zip'
  ]);
  assert.match(auditText(run), /archive for Back, Test skipped; the user is active again/);
});

test('restore-saar: skipped while an active SAAR exists in any spelling of the kind, otherwise restored', async () => {
  const people = () => [
    user('u1', 'Spaced', [file('Spaced', 'saar ', 'GEN_SAAR', 'GOV SAAR')]),
    user('u2', 'Mixed', [
      file('Mixed', 'Saar', 'GEN_SAAR', 'GOV Archive/2026-11-01'),
      file('Mixed', 'DoD Cyber Cert', 'DoD_Cyber_Cert')
    ])
  ];
  const run = await bothCommits(() => [system(people().map(item => move('restore-saar', item)))], people);
  assert.deepEqual(run.calls, ['restore Mixed']);
  assert.deepEqual(paths(run.published[0]?.users ?? [], 'u2'), [
    'Organizations/GOV/GOV DoD Cyber Cert/Mixed_Test_(GOV)_DoD_Cyber_Cert_01OCT2026.pdf.zip',
    'Organizations/GOV/GOV SAAR/Mixed_Test_(GOV)_GEN_SAAR_01OCT2026.pdf.zip'
  ]);
  assert.match(auditText(run), /SAAR restore for Spaced, Test skipped; the user already has an active SAAR/);
});

test('released files and deleted users are recorded for Commit; a blocked deletion waits for the next one', async () => {
  const released = move(
    'archive-file',
    {id: 'u3', last: 'Prior', first: 'Owner'},
    {
      file: {
        kind: 'SAAR',
        filename: 'Prior_Owner_(GOV)_GEN_SAAR_01OCT2026.pdf.zip',
        path: 'Organizations/GOV/GOV SAAR/Prior_Owner_(GOV)_GEN_SAAR_01OCT2026.pdf.zip',
        sha256: 'b'.repeat(64)
      }
    }
  );
  const deleted = (last: string) =>
    move(
      'archive-deleted-user',
      {id: `d-${last}`, last, first: 'Test'},
      {user: {id: `d-${last}`, last, first: 'Test', organization: 'GOV', disabled: false, artifacts: []}}
    );
  const run = await bothCommits(
    () => [system([released, deleted('Left'), deleted('Blocked')])],
    () => []
  );
  assert.deepEqual(run.calls, [
    'archive Organizations/GOV/GOV SAAR/Prior_Owner_(GOV)_GEN_SAAR_01OCT2026.pdf.zip',
    'delete Left',
    'delete Blocked'
  ]);
  assert.deepEqual(
    queueOf(run).map(item => item.work + ' ' + item.userId),
    ['archive-deleted-user d-Blocked'],
    'only the blocked deletion stays queued in the published records'
  );
  assert.match(
    auditText(run),
    /archived Organizations\/GOV\/GOV SAAR\/Prior_Owner_\(GOV\)_GEN_SAAR_01OCT2026\.pdf\.zip released by Prior, Owner to Organizations\/GOV\/GOV Archive\/2026-12-01\//
  );
  assert.match(auditText(run), /deleted user Blocked, Test; archived 0 files; 1 kept for the next commit/);
});

test('the Commit panel names the move phases of the Commit itself', () => {
  assert.equal(publicationPhaseLabel('move-copy'), 'Moving files on the system folder');
  assert.equal(publicationPhaseLabel('move-retire'), 'Removing old copies');
  assert.equal(publicationPhaseLabel('moves-staging'), 'Committing to System Folder');
  assert.equal(movePhaseLabel('move-copy'), publicationPhaseLabel('move-copy'));
});

// Each publish path of the page, and the call that publishes in it: every one reaches publishSystemWorkspace, which
// runs the drain before anything else, so none can publish the queue undrained.
const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
const between = (start: string, end: string) => {
  const from = page.indexOf(start),
    to = page.indexOf(end, from + start.length);
  assert.ok(from >= 0 && to > from, `${start} … ${end}`);
  return page.slice(from, to);
};
const publishPaths: [string, string, string, RegExp][] = [
  [
    'Commit',
    'async function commitSession(',
    'async function logOff(',
    /publishSystemWorkspace\(root,systemId,systems,users,undefined,/
  ],
  ['Log Off', 'async function logOff(', 'finishLogOffCommit(', /publishForShutdown\(root,systemId,logOffRequest\)/],
  [
    'idle',
    'async function disconnectForInactivity(',
    'async function prepareShutdown(',
    /publication=await publishForShutdown\(root,systemId\)/
  ],
  [
    'shutdown',
    'async function prepareShutdown(',
    '// prepareShutdown closes over',
    /const publication=await publishForShutdown\(root,systemId\);/
  ],
  [
    'switch to Read-Only',
    'async function switchAccessMode(',
    'await downgradeLauncherSession()',
    /await publishSystemWorkspace\(root,systemId,systems,users\);/
  ],
  [
    'folder change',
    'async function mapFolder(',
    'SYSTEM FOLDER CHANGE: pending changes',
    /await publishSystemWorkspace\(leavingRoot,leaving\.id,systems,users\);/
  ],
  [
    'first map',
    'if(!existing){await writeSystemManifest(h,mappedSystemId',
    'verifyMappedStorageHealth(h,mappedSystemId',
    /await publishSystemWorkspace\(h,mappedSystemId,nextSystems,nextUsers\)/
  ]
];
for (const [name, start, end, call] of publishPaths)
  test(`the ${name} publish drains the queued file moves first`, () => {
    assert.match(between(start, end), call);
  });

test('the drain runs first in publishSystemWorkspace, the only caller of the publish itself', () => {
  const wrapper = between('async function publishSystemWorkspace(', 'async function publishRecords(');
  assert.match(wrapper, /\):Promise<PreparedPublishResponse>\{const queued=await drainQueuedEvidenceMoves\(\{/);
  assert.match(wrapper, /operations:\(\)=>queuedMoveOperations\(h,queuedMoveStorage,currentActor\(\),/);
  assert.match(wrapper, /onPhase\?\.\(queuedMovesPhase,label,done,total,'requests'\)/);
  assert.equal(
    page.match(/\bpublishRecords\(/g)?.length,
    2,
    'declared once and called once, by publishSystemWorkspace'
  );
  assert.equal(
    page.match(/publishForShutdown\(root,systemId(?:,logOffRequest)?\)/g)?.length,
    4,
    'Log Off, two idle attempts and shutdown'
  );
  assert.match(
    between('async function publishForShutdown(', 'async function releaseLeaseForShutdown('),
    /withOperationTimeout\(signal=>publishSystemWorkspace\(root,systemId,systems,users,signal,undefined,background\)/
  );
  // The browser-mapped branch writes the records only after the drain, inside publishRecords.
  assert.match(
    between('async function publishRecords(', 'async function followBackgroundCommit('),
    /if\(!isPortableRoot\(h\)\)\{onPhase\?\.\('Committing to System Folder'/
  );
});
