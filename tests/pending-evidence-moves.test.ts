import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';

import {
  decodePendingEvidenceMoves,
  newPendingEvidenceMove,
  queuePendingEvidenceMove,
  updatePendingEvidenceQueue,
  withPendingMoves,
  type PendingEvidenceMove
} from '../app/domain/pending-evidence-moves.ts';
import {runPendingEvidenceMoves, type PendingEvidenceOperations} from '../app/application/pending-evidence-commit.ts';
import type {Artifact, SystemRecord, UserRecord} from '../app/domain/tracker-models.ts';
import {elementAt} from './support/defined.ts';

// Synthetic records only; no operational data.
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
const file = (last: string, kind: string, token: string, folder = 'GOV DoD Cyber Cert'): Artifact => ({
  kind,
  filename: `${last}_Test_(GOV)_${token}_01OCT2026.pdf.zip`,
  path: `Organizations/GOV/${folder}/${last}_Test_(GOV)_${token}_01OCT2026.pdf.zip`
});
const at = '2026-11-25T12:00:00.000Z';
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
  pendingEvidenceMoves: moves
});
const read = (path: string) => readSource(new URL(`../${path}`, import.meta.url), 'utf8');

class MissingFile extends Error {}
class LeaseLost extends Error {}
function operations(overrides: Partial<PendingEvidenceOperations> = {}) {
  const calls: string[] = [];
  const ops: PendingEvidenceOperations = {
    archive: async (_owner, artifact) => {
      calls.push(`archive ${artifact.path}`);
      if (artifact.filename.includes('MISSING')) throw new MissingFile('gone');
      if (artifact.filename.includes('BUSY')) throw new Error('The shared folder is busy.');
      return artifact.path!.replace(/\/[^/]+\/([^/]+)$/, '/GOV Archive/2026-11-25/$1');
    },
    relabel: async next => {
      calls.push(`relabel ${next.last}`);
      return {user: next, issues: 0, detail: ''};
    },
    restoreSaar: async next => {
      calls.push(`restore ${next.last}`);
      return {
        artifact: {
          kind: 'SAAR',
          filename: `${next.last}_Test_(GOV)_GEN_SAAR_01OCT2026.pdf.zip`,
          path: 'Organizations/GOV/GOV SAAR/restored.pdf.zip'
        },
        destination: 'Organizations/GOV/GOV SAAR/restored.pdf.zip'
      };
    },
    archiveDeletedUser: async deleted => {
      calls.push(`delete ${deleted.last}`);
      return {
        moved: [{source: 'Organizations/GOV/GOV SAAR/a', destination: 'b'}],
        missingErrors: [],
        blockingErrors: []
      };
    },
    isArchived: path => / Archive\//i.test(path),
    isMissing: error => error instanceof MissingFile,
    isFatal: error => error instanceof LeaseLost,
    describe: error => (error instanceof Error ? error.message : 'failed'),
    actor: 'Operator',
    now: () => at,
    ...overrides
  };
  return {ops, calls};
}

test('the queue cancels opposite requests, ignores repeats, and a deletion replaces the user’s other requests', () => {
  const jane = {id: 'u1', last: 'Doe', first: 'Jane'};
  let queue = queuePendingEvidenceMove([], move('archive-user', jane));
  queue = queuePendingEvidenceMove(queue, move('archive-user', jane));
  assert.equal(queue.length, 1, 'disabling twice queues one archive');
  queue = queuePendingEvidenceMove(queue, move('restore-saar', jane));
  assert.deepEqual(
    queue.map(item => item.work),
    ['restore-saar'],
    're-enabling cancels the waiting archive'
  );
  queue = queuePendingEvidenceMove(queue, move('archive-user', jane));
  assert.deepEqual(
    queue.map(item => item.work),
    ['archive-user'],
    'disabling again cancels the waiting restore'
  );
  const released = move('archive-file', jane, {
    file: {kind: 'SAAR', filename: 'x.pdf.zip', path: 'Organizations/GOV/GOV SAAR/x.pdf.zip'}
  });
  queue = updatePendingEvidenceQueue(queue, [released, move('relabel-user', jane)]);
  queue = queuePendingEvidenceMove(queue, {...released, id: 'other'});
  assert.equal(queue.filter(item => item.work === 'archive-file').length, 1, 'the same released file is queued once');
  const deleted = move('archive-deleted-user', jane, {
    user: {id: 'u1', last: 'Doe', first: 'Jane', organization: 'GOV', disabled: true, artifacts: []}
  });
  assert.deepEqual(
    queuePendingEvidenceMove(queue, deleted).map(item => item.work),
    ['archive-file', 'archive-deleted-user'],
    'deleting keeps files released to other records'
  );
  assert.deepEqual(
    updatePendingEvidenceQueue(queue, [], [{userId: 'u1', work: 'archive-user'}]).map(item => item.work),
    ['archive-file', 'relabel-user']
  );
  assert.equal(
    'pendingEvidenceMoves' in withPendingMoves(system([]), []),
    false,
    'an empty queue leaves the field off'
  );
});

test('the decoder accepts a well-formed queue and rejects anything that does not match its work', () => {
  const good = [
    move('archive-user', {id: 'u1', last: 'Doe', first: 'Jane'}),
    move(
      'archive-file',
      {id: 'u2', last: 'Roe', first: 'Sam'},
      {file: {kind: 'SAAR', filename: 'x.pdf.zip', path: 'Organizations/GOV/GOV SAAR/x.pdf.zip'}}
    )
  ];
  assert.deepEqual(decodePendingEvidenceMoves(JSON.parse(JSON.stringify(good))), good);
  for (const bad of [
    [{...good[0], work: 'shred'}],
    [{...good[0], file: elementAt(good, 1).file}],
    [{...good[1], file: undefined}],
    [{...good[1], file: {...elementAt(good, 1).file, path: '../outside.pdf'}}],
    [good[0], good[0]],
    [{...good[0], requestedAt: 'not a date'}],
    [
      move(
        'archive-deleted-user',
        {id: 'u1', last: 'Doe', first: 'Jane'},
        {user: {id: 'someone-else', last: 'Doe', first: 'Jane', organization: 'GOV', disabled: false, artifacts: []}}
      )
    ]
  ])
    assert.equal(
      decodePendingEvidenceMoves(JSON.parse(JSON.stringify(bad))),
      undefined,
      JSON.stringify(bad).slice(0, 80)
    );
});

test('Session Commit archives a disabled user’s active files, keeps archived ones, and records the change', async () => {
  const jane = user(
    'u1',
    'Doe',
    [file('Doe', 'DoD Cyber Cert', 'DoD_Cyber_Cert'), file('Doe', 'SAAR', 'GEN_SAAR', 'GOV SAAR Archive')],
    {disabled: true}
  );
  const {ops, calls} = operations();
  const result = await runPendingEvidenceMoves(system([move('archive-user', jane)]), [jane], ops);
  assert.deepEqual(
    calls,
    ['archive Organizations/GOV/GOV DoD Cyber Cert/Doe_Test_(GOV)_DoD_Cyber_Cert_01OCT2026.pdf.zip'],
    'a file already in an Archive folder is not moved again'
  );
  assert.equal(
    elementAt(elementAt(result.users, 0).artifacts, 0).path,
    'Organizations/GOV/GOV Archive/2026-11-25/Doe_Test_(GOV)_DoD_Cyber_Cert_01OCT2026.pdf.zip'
  );
  assert.equal(elementAt(result.users, 0).changes?.at(-1)?.action, 'Archive Disabled User Evidence');
  assert.equal('pendingEvidenceMoves' in result.system, false, 'a finished queue is cleared');
  assert.equal(result.retained, 0);
  assert.match(elementAt(result.audit, 0), /^SESSION COMMIT FILE MOVES: Doe, Test; archived 1 disabled-user file/);
});

test('a missing file is reported and dropped, a busy folder keeps the request, and a lost lease stops the commit', async () => {
  const missing = user(
    'u1',
    'Gone',
    [{...file('Gone', 'DoD Cyber Cert', 'DoD_Cyber_Cert'), filename: 'MISSING.pdf.zip'}],
    {disabled: true}
  );
  const busy = user('u2', 'Busy', [{...file('Busy', 'DoD Cyber Cert', 'DoD_Cyber_Cert'), filename: 'BUSY.pdf.zip'}], {
    disabled: true
  });
  const result = await runPendingEvidenceMoves(
    system([move('archive-user', missing), move('archive-user', busy)]),
    [missing, busy],
    operations().ops
  );
  assert.equal(result.retained, 1);
  assert.deepEqual(
    result.system.pendingEvidenceMoves?.map(item => item.userId),
    ['u2'],
    'only the busy request waits for the next commit'
  );
  assert.equal(
    elementAt(elementAt(result.users, 1).artifacts, 0).filename,
    'BUSY.pdf.zip',
    'a file that did not move keeps its reference'
  );
  assert.ok(result.warnings.some(item => item.includes('gone')) && result.warnings.some(item => item.includes('busy')));
  await assert.rejects(
    runPendingEvidenceMoves(
      system([move('archive-user', busy)]),
      [busy],
      operations({
        archive: async () => {
          throw new LeaseLost('lease lost');
        }
      }).ops
    ),
    LeaseLost
  );
});

test('archiving a disabled user’s files together gives the same results as one file at a time', async () => {
  const people = () => [
    user(
      'u1',
      'Doe',
      [
        file('Doe', 'DoD Cyber Cert', 'DoD_Cyber_Cert'),
        file('Doe', 'SAAR', 'GEN_SAAR', 'GOV SAAR Archive'),
        {...file('Doe', 'User Agreement', 'User_Agreement'), filename: 'MISSING.pdf.zip'}
      ],
      {disabled: true}
    ),
    user('u2', 'Busy', [{...file('Busy', 'DoD Cyber Cert', 'DoD_Cyber_Cert'), filename: 'BUSY.pdf.zip'}], {
      disabled: true
    })
  ];
  const queue = (records: UserRecord[]) => system(records.map(record => move('archive-user', record)));
  const single = operations(),
    singleUsers = people(),
    oneAtATime = await runPendingEvidenceMoves(queue(singleUsers), singleUsers, single.ops);
  const batches: string[][] = [],
    batched = operations();
  batched.ops.archiveMany = async (owner, artifacts) => {
    batches.push(artifacts.map(artifact => artifact.filename));
    const outcomes: ({ok: true; value: string} | {ok: false; error: unknown})[] = [];
    for (const artifact of artifacts)
      try {
        outcomes.push({ok: true, value: await batched.ops.archive(owner, artifact)});
      } catch (error) {
        outcomes.push({ok: false, error});
      }
    return outcomes;
  };
  const batchedUsers = people(),
    together = await runPendingEvidenceMoves(queue(batchedUsers), batchedUsers, batched.ops);
  assert.deepEqual(
    batches,
    [['Doe_Test_(GOV)_DoD_Cyber_Cert_01OCT2026.pdf.zip', 'MISSING.pdf.zip'], ['BUSY.pdf.zip']],
    'one call per user, without files already in Archive'
  );
  assert.deepEqual(
    {users: together.users, audit: together.audit, retained: together.retained, warnings: together.warnings},
    {users: oneAtATime.users, audit: oneAtATime.audit, retained: oneAtATime.retained, warnings: oneAtATime.warnings}
  );
  const failedUsers = people(),
    failed = await runPendingEvidenceMoves(
      queue(failedUsers),
      failedUsers,
      operations({
        archiveMany: async () => {
          throw new Error('The launcher stopped responding.');
        }
      }).ops
    );
  assert.equal(failed.retained, 2, 'a failed batch keeps every request for the next commit');
  assert.equal(
    elementAt(elementAt(failed.users, 0).artifacts, 0).filename,
    'Doe_Test_(GOV)_DoD_Cyber_Cert_01OCT2026.pdf.zip',
    'files that did not move keep their references'
  );
  const leaseUsers = people();
  await assert.rejects(
    runPendingEvidenceMoves(
      queue(leaseUsers),
      leaseUsers,
      operations({
        archiveMany: async () => {
          throw new LeaseLost('lease lost');
        }
      }).ops
    ),
    LeaseLost
  );
});

test('requests follow the record as it stands at commit and run renames before archives', async () => {
  const active = user('u1', 'Back', [file('Back', 'DoD Cyber Cert', 'DoD_Cyber_Cert')]);
  const disabled = user('u2', 'Away', [file('Away', 'DoD Cyber Cert', 'DoD_Cyber_Cert')], {disabled: true});
  const {ops, calls} = operations();
  const result = await runPendingEvidenceMoves(
    system([
      move('archive-user', active),
      move('archive-user', disabled),
      move('relabel-user', disabled),
      move('restore-saar', disabled),
      move('restore-saar', active)
    ]),
    [active, disabled],
    ops
  );
  assert.deepEqual(
    calls,
    [
      'relabel Away',
      'restore Back',
      'archive Organizations/GOV/GOV DoD Cyber Cert/Away_Test_(GOV)_DoD_Cyber_Cert_01OCT2026.pdf.zip'
    ],
    'renaming runs first; an archive for a re-enabled user and a restore for a disabled user are skipped'
  );
  assert.equal(
    elementAt(result.users, 0).artifacts.find(item => item.kind === 'SAAR')?.path,
    'Organizations/GOV/GOV SAAR/restored.pdf.zip'
  );
  assert.equal(result.retained, 0);
});

test('a SAAR restore is skipped when the re-enabled user still has an active SAAR', async () => {
  // Disabled and re-enabled before Session Commit: the archive was cancelled, so the SAAR never left its active folder.
  const kept = user('u1', 'Kept', [file('Kept', 'SAAR', 'GEN_SAAR', 'GOV SAAR')]);
  // Disabled, committed, then re-enabled with a new SAAR uploaded later: the newer active SAAR replaced the disabled one.
  const renewed = user('u2', 'Renewed', [file('Renewed', 'SAAR', 'GEN_SAAR', 'GOV SAAR')]);
  // Disabled and committed: only the archived SAAR remains, so the restore still runs.
  const archived = user('u3', 'Archived', [file('Archived', 'SAAR', 'GEN_SAAR', 'GOV Archive/2026-11-01')]);
  const {ops, calls} = operations();
  const result = await runPendingEvidenceMoves(
    system([move('restore-saar', kept), move('restore-saar', renewed), move('restore-saar', archived)]),
    [kept, renewed, archived],
    ops
  );
  assert.deepEqual(calls, ['restore Archived'], 'only the user without an active SAAR is restored');
  assert.equal(elementAt(result.users, 0).changes, undefined, 'no false Restore Disabled SAAR Exception is recorded');
  assert.equal(
    elementAt(elementAt(result.users, 0).artifacts, 0).path,
    'Organizations/GOV/GOV SAAR/Kept_Test_(GOV)_GEN_SAAR_01OCT2026.pdf.zip'
  );
  assert.match(elementAt(result.audit, 0), /SAAR restore for Kept, Test skipped; the user already has an active SAAR/);
  assert.deepEqual(result.warnings, []);
  assert.equal(result.retained, 0);
});

test('a SAAR restore reads the artifact kind in any case or spacing', async () => {
  // A record added outside the manifest decoder could carry a non-canonical spelling of the SAAR kind.
  const spaced = user('u1', 'Spaced', [file('Spaced', 'saar ', 'GEN_SAAR', 'GOV SAAR')]);
  const mixed = user('u2', 'Mixed', [
    file('Mixed', 'Saar', 'GEN_SAAR', 'GOV Archive/2026-11-01'),
    file('Mixed', 'DoD Cyber Cert', 'DoD_Cyber_Cert')
  ]);
  const {ops, calls} = operations();
  const result = await runPendingEvidenceMoves(
    system([move('restore-saar', spaced), move('restore-saar', mixed)]),
    [spaced, mixed],
    ops
  );
  assert.deepEqual(calls, ['restore Mixed'], 'an active SAAR spelled "saar " still counts as an active SAAR');
  assert.match(
    elementAt(result.audit, 0),
    /SAAR restore for Spaced, Test skipped; the user already has an active SAAR/
  );
  const restored = elementAt(result.users, 1).artifacts;
  assert.deepEqual(
    restored.map(item => item.kind),
    ['DoD Cyber Cert', 'SAAR'],
    'the archived "Saar" entry is replaced by the restored SAAR, leaving one SAAR and the other evidence'
  );
  assert.equal(restored.find(item => item.kind === 'SAAR')?.path, 'Organizations/GOV/GOV SAAR/restored.pdf.zip');
  assert.deepEqual(result.warnings, []);
});

test('released files and deleted users are archived at commit, and a blocked deletion waits for the next commit', async () => {
  const deleted = move(
    'archive-deleted-user',
    {id: 'u9', last: 'Left', first: 'Test'},
    {user: {id: 'u9', last: 'Left', first: 'Test', organization: 'GOV', disabled: false, artifacts: []}}
  );
  const released = move(
    'archive-file',
    {id: 'u3', last: 'Prior', first: 'Owner'},
    {
      file: {
        kind: 'SAAR',
        filename: 'Prior_Owner_(GOV)_GEN_SAAR_01OCT2026.pdf.zip',
        path: 'Organizations/GOV/GOV SAAR/Prior_Owner_(GOV)_GEN_SAAR_01OCT2026.pdf.zip'
      }
    }
  );
  const {ops, calls} = operations();
  const done = await runPendingEvidenceMoves(system([deleted, released]), [], ops);
  assert.deepEqual(calls, [
    'archive Organizations/GOV/GOV SAAR/Prior_Owner_(GOV)_GEN_SAAR_01OCT2026.pdf.zip',
    'delete Left'
  ]);
  assert.equal(done.retained, 0);
  assert.equal(done.movedAtOnce, false, 'the launcher queues moves inside Organizations');
  const blocked = await runPendingEvidenceMoves(
    system([deleted]),
    [],
    operations({
      archiveDeletedUser: async () => ({moved: [], missingErrors: [], blockingErrors: ['x.pdf.zip: access denied']})
    }).ops
  );
  assert.equal(blocked.retained, 1);
  assert.match(elementAt(blocked.audit, 0), /kept for the next commit: x\.pdf\.zip: access denied/);
});

test('lines about a file outside an organization folder do not wait, because its move is made at once', async () => {
  const file = (path: string) =>
    move(
      'archive-file',
      {id: 'u3', last: 'Prior', first: 'Owner'},
      {file: {kind: 'SAAR', filename: 'Prior_Owner_(GOV)_GEN_SAAR_01OCT2026.pdf.zip', path}}
    );
  for (const [path, atOnce] of [
    ['Organizations/GOV/GOV SAAR/Prior.pdf.zip', false],
    ['General Users/Prior.pdf.zip', true],
    ['Organizations/Users/Prior.pdf.zip', true]
  ] as const)
    assert.equal((await runPendingEvidenceMoves(system([file(path)]), [], operations().ops)).movedAtOnce, atOnce);
  for (const file of ['Archive', 'Relabel'])
    assert.match(
      readSource(`portable-launcher/PortableShareMoves${file}.cs`, 'utf8'),
      /"Organizations/,
      'the launcher queues only these'
    );
});

// A Full Rescan with the launcher runs the queue before its scan (local-first PR 9f). No Commit Session ran, so the
// change record and the audit lines name the Full Rescan, and a request that stays is kept in the queue: the next
// Commit or Full Rescan runs it. A Commit keeps its own wording.
test('the queue run by a Full Rescan names the Full Rescan in its lines and change records, a Commit names the Commit', async () => {
  const people = () => [
      user(
        'u1',
        'Doe',
        [
          file('Doe', 'DoD Cyber Cert', 'DoD_Cyber_Cert'),
          {...file('Doe', 'User Agreement', 'User_Agreement'), filename: 'BUSY.pdf.zip'}
        ],
        {disabled: true}
      ),
      user('u2', 'Roe', [], {})
    ],
    queue = () => {
      const [doe, roe] = people();
      if (!doe || !roe) throw new Error('two users');
      return {
        users: [doe, roe],
        system: system([
          move('archive-user', doe),
          move('restore-saar', roe),
          move('archive-file', doe, {
            file: {kind: 'SAAR', filename: 'BUSY.pdf.zip', path: 'Organizations/GOV/GOV SAAR/BUSY.pdf.zip'}
          })
        ])
      };
    },
    texts = async (fullRescan: boolean) => {
      const {users, system: queued} = queue(),
        result = fullRescan
          ? await runPendingEvidenceMoves(queued, users, operations().ops, true)
          : await runPendingEvidenceMoves(queued, users, operations().ops);
      return {
        retained: result.retained,
        audit: result.audit,
        changes: result.users.map(item => item.changes?.at(-1)?.description)
      };
    };
  const archived = 'Organizations/GOV/GOV Archive/2026-11-25/Doe_Test_(GOV)_DoD_Cyber_Cert_01OCT2026.pdf.zip',
    busy = 'BUSY.pdf.zip: The shared folder is busy.';
  assert.deepEqual(await texts(true), {
    retained: 2,
    audit: [
      'FULL RESCAN QUEUED FILE MOVES: Roe, Test; restored the disabled SAAR to Organizations/GOV/GOV SAAR/restored.pdf.zip',
      `FULL RESCAN QUEUED FILE MOVES: Doe, Test; archived 1 disabled-user file (${archived}); 1 kept in the queue: ${busy}`,
      `FULL RESCAN QUEUED FILE MOVES: Organizations/GOV/GOV SAAR/BUSY.pdf.zip kept in the queue: ${busy}`
    ],
    changes: [
      'Full Rescan archived 1 file queued when the user was disabled; 1 kept in the queue.',
      'Full Rescan restored the disabled SAAR to the active SAAR folder as Roe_Test_(GOV)_GEN_SAAR_01OCT2026.pdf.zip.'
    ]
  });
  assert.deepEqual(await texts(false), {
    retained: 2,
    audit: [
      'SESSION COMMIT FILE MOVES: Roe, Test; restored the disabled SAAR to Organizations/GOV/GOV SAAR/restored.pdf.zip',
      `SESSION COMMIT FILE MOVES: Doe, Test; archived 1 disabled-user file (${archived}); 1 kept for the next commit: ${busy}`,
      `SESSION COMMIT FILE MOVES: Organizations/GOV/GOV SAAR/BUSY.pdf.zip kept for the next commit: ${busy}`
    ],
    changes: [
      'Commit Session archived 1 file queued when the user was disabled; 1 kept for the next commit.',
      'Commit Session restored the disabled SAAR to the active SAAR folder as Roe_Test_(GOV)_GEN_SAAR_01OCT2026.pdf.zip.'
    ]
  });
  // A request that fails outright is kept the same way.
  const failed = await runPendingEvidenceMoves(
    system([move('relabel-user', elementAt(people(), 0))]),
    people(),
    operations({
      relabel: async () => {
        throw new Error('The shared folder is busy.');
      }
    }).ops,
    true
  );
  assert.deepEqual(failed.audit, [
    'FULL RESCAN QUEUED FILE MOVES: request kept in the queue; Doe, Test: The shared folder is busy.'
  ]);
  // The page says which of the two runs the queue, and the drain passes it on.
  const page = read('app/page.tsx');
  assert.match(
    page,
    /audit:async\(lines,movedAtOnce\)=>warnAuditFailure\(await appendAudits\(lines,systemId,movedAtOnce\)\),fullRescan\}\);async function publishSystemWorkspace\(/
  );
  assert.match(page, /onSaved\?:\(\)=>void,fullRescan=false\)=>drainQueuedEvidenceMoves\(\{/);
});

test('record changes queue their file moves, and every publish runs them before publishing', () => {
  const page = read('app/page.tsx'),
    preparation = read('app/application/commit-preparation.ts'),
    launcher = read('portable-launcher/PortableManifestValidation.cs'),
    storage = read('portable-launcher/PortableStorage.cs');
  // One place runs them: recordQueuedMoves, for publishSystemWorkspace, which every publish path calls
  // (commit-preparation.ts), and for the start of a Full Rescan with the launcher.
  const publish = page.slice(page.indexOf('const recordQueuedMoves=('), page.indexOf('async function publishRecords('));
  assert.ok(
    page.indexOf('const recordQueuedMoves=(') >= 0 &&
      publish.indexOf('drainQueuedEvidenceMoves({') >= 0 &&
      publish.indexOf('drainQueuedEvidenceMoves({') <
        publish.indexOf('const queued=await afterStartChecks(h,sessionId,()=>recordQueuedMoves(') &&
      publish.indexOf('const queued=await afterStartChecks(h,sessionId,()=>recordQueuedMoves(') <
        publish.indexOf('publishRecords(h,systemId,queued.systems,queued.users,signal,onPhase,background)'),
    'queued moves finish before the database is published'
  );
  assert.equal(page.match(/drainQueuedEvidenceMoves\(/g)?.length, 1, 'the queue is drained from one place');
  assert.doesNotMatch(page, /runPendingEvidenceMoves|runQueuedEvidenceMoves/);
  assert.match(
    publish,
    /save:async\(saved,savedUsers\)=>\{await writeSystemManifest\(h,systemId,saved,savedUsers\);onSaved\?\.\(\);setSystems\(saved\);setUsers\(savedUsers\);?\}/,
    'the moved references are saved locally before publication'
  );
  assert.match(
    preparation,
    /const result=await runPendingEvidenceMoves\(system,input\.users,input\.operations\(\),input\.fullRescan\),systems=[^;]*;await input\.save\(systems,result\.users\);if\(result\.audit\.length\)await input\.audit\(result\.audit,result\.movedAtOnce\);return\{systems,users:result\.users,warnings:result\.warnings\}/,
    'the drain saves the moved references, then audits, then returns the saved records'
  );
  assert.match(
    page,
    /nextSystems=systems\.map\(item=>item\.id===u\.systemId\?withPendingMoves\(item,updatePendingEvidenceQueue\(item\.pendingEvidenceMoves,moves,\[\{userId:u\.id,work:u\.disabled\?'restore-saar':'archive-user'\}\]\)\):item\)/,
    'every user save keeps the queue consistent with the record'
  );
  assert.match(
    page,
    /newPendingEvidenceMove\('archive-file',owner,currentActor\(\)/,
    'an evidence transfer queues the prior owner’s file'
  );
  assert.doesNotMatch(
    page.slice(page.indexOf('async function saveUser('), page.indexOf('async function editUserInformation')),
    /archiveEvidence\(/,
    'saving a user never moves files'
  );
  assert.match(launcher, /internal static void ValidateSystemPendingEvidenceMoves/);
  assert.match(storage, /ValidateSystemOrganizationContacts\(system\);ValidateSystemPendingEvidenceMoves\(system\);/);
  assert.match(storage, /if \(version != 14 \|\| !value\.ContainsKey\("systems"\)/);
});
