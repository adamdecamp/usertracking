import assert from 'node:assert/strict';
import {test} from 'node:test';
import './support/storage-modules.ts';
import {
  drainQueuedEvidenceMoves,
  queuedMoveOperations,
  type QueuedMoveStorage
} from '../app/application/commit-preparation.ts';
import {MoveAnswers} from '../app/application/move-answers.ts';
import {editedUserEvidenceReconciliation} from '../app/application/sync-user-match-application.ts';
import {newPendingEvidenceMove, type PendingEvidenceMoveWork} from '../app/domain/pending-evidence-moves.ts';
import type {SystemRecord, UserRecord} from '../app/domain/tracker-models.ts';
import type {PortableRoot} from '../app/tracker-workflow-types.ts';
import {readSource} from './support/read-source.ts';

// Whether the lines about queued file moves may wait for Commit is decided by what the launcher answered. The real
// operations of every kind of request run here against synthetic answers.
Object.assign(globalThis, {__trackerSessionId: 'synthetic-session'});
const evidence = await import('../app/evidence-storage.ts'),
  {withStorageMutationTimeout} = await import('../app/system-storage.ts');

const root: PortableRoot = {kind: 'portable', systemId: 'system-1', name: 'Synthetic'};
const artifact = (filename: string) => ({
  kind: 'SAAR',
  filename,
  path: `Organizations/ORG/ORG SAAR/${filename}`,
  sha256: 'a'.repeat(64)
});
const user = (last: string, filename: string, disabled = false): UserRecord => ({
  id: 'u1',
  systemId: 'system-1',
  organization: 'ORG',
  affiliatedOrganizations: [],
  last,
  first: 'Test',
  middle: '',
  email: 'u1@example.test',
  disabled,
  roles: ['General'],
  privilegedUsernames: [],
  privilegedTypes: [],
  artifacts: [artifact(filename)]
});
const saar = (last: string, disabled = '') => `${last}_Test_(ORG)_GEN_SAAR_${disabled}05JAN2026.pdf.zip`;
const requests: Record<PendingEvidenceMoveWork, UserRecord> = {
  'relabel-user': user('Newname', saar('Oldname')),
  'restore-saar': user('Back', saar('Back', 'DISABLED_')),
  'archive-user': user('Gone', saar('Gone'), true),
  'archive-file': user('Prior', saar('Prior')),
  'archive-deleted-user': user('Deleted', saar('Deleted'))
};
const works = Object.keys(requests).filter((work): work is PendingEvidenceMoveWork => work in requests);
const storage: QueuedMoveStorage = {
  ...evidence,
  withStorageMutationTimeout,
  editedUserEvidenceReconciliation,
  locateEvidenceForCheck: async () => ({evidence: [], rejected: [], scanned: 0, skippedZips: 0, skippedArchives: 0})
};

type Flags = {
  queued?: boolean;
  cancelled?: boolean;
  local?: boolean;
  alreadyCompleted?: boolean;
  missing?: boolean;
  collision?: boolean;
  existing?: string;
};
/** Runs one queued request against a launcher that answers its move with flags, or refuses it with a text. */
async function movedAtOnce(work: PendingEvidenceMoveWork, answer: Flags | string) {
  const person = requests[work],
    file = artifact(person.artifacts[0]?.filename ?? ''),
    system: SystemRecord = {
      id: 'system-1',
      name: 'Synthetic',
      type: 'Test',
      organization: 'ORG',
      archived: false,
      pendingEvidenceMoves: [
        newPendingEvidenceMove(
          work,
          person,
          'Operator',
          work === 'archive-file'
            ? {file}
            : work === 'archive-deleted-user'
              ? {
                  user: {
                    id: 'u9',
                    organization: 'ORG',
                    last: person.last,
                    first: 'Test',
                    disabled: false,
                    artifacts: [file]
                  }
                }
              : {},
          '2026-12-30T10:00:00.000Z'
        )
      ]
    },
    original = globalThis.fetch,
    given: boolean[] = [];
  let moves = 0;
  globalThis.fetch = async input => {
    const url = input instanceof Request ? input.url : String(input),
      action = url.split('/').at(-1)?.split('?')[0] ?? '';
    if (action.startsWith('lease')) return Response.json({renewed: true, acquired: true});
    moves++;
    const batch = action === 'evidence-batch';
    if (typeof answer === 'string')
      return batch ? Response.json([{ok: false, error: answer}]) : new Response(answer, {status: 400});
    const result = {
      archived: 'Organizations/ORG/ORG Archive/a.pdf.zip',
      path: 'Organizations/ORG/a.pdf.zip',
      ...answer
    };
    return Response.json(batch ? [{ok: true, result}] : result);
  };
  try {
    await drainQueuedEvidenceMoves({
      systemId: 'system-1',
      systems: [system],
      users: work === 'archive-deleted-user' ? [] : [person],
      operations: () => queuedMoveOperations(root, storage, 'Operator'),
      save: async () => undefined,
      audit: async (_, atOnce) => {
        given.push(atOnce);
      }
    });
  } finally {
    globalThis.fetch = original;
  }
  assert.equal(moves, 1, `${work}: one move was asked for`);
  assert.equal(given.length, 1, `${work}: its lines were given once`);
  return given[0];
}

test('the lines of every kind of request wait when the launcher left the system folder as it is', async () => {
  assert.equal(works.length, 5);
  for (const work of works) {
    assert.equal(await movedAtOnce(work, {queued: true}), false, `${work}: queued`);
    assert.equal(await movedAtOnce(work, {alreadyCompleted: true, queued: true}), false, `${work}: queued before`);
    assert.equal(await movedAtOnce(work, {local: true}), false, `${work}: a file only the local copy has`);
  }
  for (const work of ['relabel-user', 'restore-saar'] as const) {
    assert.equal(await movedAtOnce(work, {cancelled: true}), false, `${work}: cancelled`);
    assert.equal(await movedAtOnce(work, {missing: true}), false, `${work}: no file`);
    assert.equal(await movedAtOnce(work, {collision: true, existing: 'x'}), false, `${work}: the name is taken`);
  }
});

test('the lines of every kind of request are written at once when the file can have been moved already', async () => {
  // The recorded path is in an organization folder each time, so only the answer can tell.
  for (const work of works) {
    assert.equal(await movedAtOnce(work, {}), true, `${work}: moved at once`);
    assert.equal(await movedAtOnce(work, {local: false}), true, `${work}: not only in the local copy`);
    assert.equal(await movedAtOnce(work, {alreadyCompleted: true}), true, `${work}: moved before`);
    assert.equal(await movedAtOnce(work, 'The file is in use.'), true, `${work}: an error says nothing about the file`);
  }
});

test('a move whose answer never came stays open, and one unanswered move of several is enough', () => {
  const answers = new MoveAnswers();
  assert.equal(answers.movedAtOnce, false, 'nothing was asked');
  answers.asked(3);
  answers.answeredWithoutChange();
  answers.answeredWithoutChange();
  assert.equal(answers.movedAtOnce, true);
  answers.answeredWithoutChange();
  assert.equal(answers.movedAtOnce, false, 'an answer that came late counts');
});

test('the launcher says which files only the local copy has', () => {
  const launcher = readSource('portable-launcher/PortableStorage.cs', 'utf8');
  assert.match(
    launcher,
    /\{ "archived", StageLocalArchive\(systemId, source, requestedFilename\) \},\s*(?:\/\/[^\n]*\n\s*)?\{ "local", true \}/
  );
  assert.match(launcher, /\{ "sha256", sourceHash \}, \{ "local", local \}/);
});
