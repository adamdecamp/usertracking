import assert from 'node:assert/strict';
import test from 'node:test';
import {changeDescription, changeDescriptionLimit} from '../app/domain/change-description.ts';
import {runPendingEvidenceMoves, type PendingEvidenceOperations} from '../app/application/pending-evidence-commit.ts';
import {newPendingEvidenceMove} from '../app/domain/pending-evidence-moves.ts';
import type {SystemRecord, UserRecord} from '../app/domain/tracker-models.ts';
import {readSource} from './support/read-source.ts';
import {readPageSource} from './page-source.ts';
import {elementAt} from './support/defined.ts';

const read = (path: string) => readSource(new URL(`../${path}`, import.meta.url), 'utf8');

test('a change description fits the 500 characters the browser and the launcher accept', () => {
  assert.equal(changeDescriptionLimit, 500);
  assert.equal(changeDescription('  Evidence\r\nupdated  '), 'Evidence updated');
  const justification = 'x'.repeat(500),
    long = changeDescription(
      `Initial access record created; Official Email entered manually; missing evidence override for DoD Cyber Cert; justification: ${justification}`
    );
  assert.equal(long.length, 500);
  assert.ok(long.endsWith('…'));
  assert.ok(
    long.startsWith('Initial access record created; Official Email entered manually; missing evidence override')
  );
  const exact = 'y'.repeat(500);
  assert.equal(changeDescription(exact), exact);
});

test('every change that can carry operator text or long names is fitted to the limit', () => {
  const addUser = read('app/components/AddUser.tsx'),
    page = readPageSource(),
    commit = read('app/application/pending-evidence-commit.ts');
  assert.match(
    addUser,
    /description:changeDescription\(`Initial access record created; Official Email \$\{emailSource\}\$\{overrideDetail\}`\)/,
    'Add User with an override justification'
  );
  assert.match(
    page,
    /action:'Edit User Information',description:changeDescription\(\[\.\.\.details,/,
    'Edit User Information lists both affiliation lists and both names'
  );
  assert.match(
    page,
    /description:changeDescription\(`Accepted \$\{released\.length\}/,
    'accepted releases list every prior owner'
  );
  assert.match(
    page,
    /description:changeDescription\(`Verified SAAR \$\{match\.filename\}/,
    'a SAAR metadata change lists every privileged type'
  );
  assert.match(
    page,
    /action:'Flag Possible Duplicate After User Edit',description:changeDescription\(conflictSummary\)/,
    'a possible-duplicate flag names two users and organizations'
  );
  assert.match(
    commit,
    /description:changeDescription\(description\)/,
    'Session Commit file-move changes carry file errors'
  );
});

test('Session Commit records a long SAAR restore error within the limit', async () => {
  const user: UserRecord = {
    id: 'u1',
    systemId: 's1',
    organization: 'GOV',
    affiliatedOrganizations: [],
    last: 'Example',
    first: 'Avery',
    middle: '',
    email: 'avery@example.test',
    disabled: false,
    roles: ['General'],
    privilegedUsernames: [],
    privilegedTypes: [],
    artifacts: []
  };
  const system = {
    id: 's1',
    name: 'Test System',
    type: 'Test',
    organization: 'GOV',
    archived: false,
    pendingEvidenceMoves: [newPendingEvidenceMove('restore-saar', user, 'Operator', {}, '2026-11-25T12:00:00.000Z')]
  } as SystemRecord;
  const ops: PendingEvidenceOperations = {
    archive: async () => '',
    relabel: async next => ({user: next, issues: 0, detail: ''}),
    restoreSaar: async () => ({
      error: `${'Example_Avery_(GOV)_GEN_SAAR_DISABLED_'.repeat(10)}01OCT2026.pdf.zip: ${'The shared folder refused the move. '.repeat(10)}`
    }),
    archiveDeletedUser: async () => ({moved: [], missingErrors: [], blockingErrors: []}),
    movedAtOnce: () => false,
    isArchived: () => false,
    isMissing: () => false,
    isFatal: () => false,
    describe: () => 'failed',
    actor: 'Operator',
    now: () => '2026-11-25T12:00:00.000Z'
  };
  const result = await runPendingEvidenceMoves(system, [user], ops),
    change = elementAt(result.users, 0).changes?.at(-1);
  assert.equal(change?.action, 'Restore Disabled SAAR Exception');
  assert.ok(change.description.length <= 500, `${change.description.length} characters`);
});
