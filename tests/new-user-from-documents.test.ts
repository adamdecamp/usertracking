import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';
import {
  applyConfirmedUserMatches,
  dropMatchesBehindUnreworked,
  leaveMatchesUnrecorded,
  type UnrecordedMatch
} from '../app/application/sync-user-match-application.ts';
import {documentOnlyUsers} from '../app/application/document-only-users.ts';
import {deletedUserScopes, identityOrganizationKey} from '../app/application/user-identity-duplicate.ts';
import {evidenceFilenamePassesStorageGate} from '../app/filename-utils.ts';
import {statusFor} from '../app/user-status-utils.ts';
import type {Artifact, SystemRecord, UserRecord} from '../app/domain/tracker-models.ts';
import type {SyncCandidate, SyncNewUser} from '../app/tracker-workflow-types.ts';

// A person with documents but no user record. All names are synthetic.
const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
const person = (id: string, first: string, artifacts: Artifact[]): UserRecord => ({
  id,
  systemId: 'sys-1',
  organization: 'LM',
  affiliatedOrganizations: [],
  last: 'Brown',
  first,
  middle: '',
  email: '',
  disabled: false,
  roles: ['General'],
  privilegedUsernames: [],
  privilegedTypes: [],
  artifacts
});
const cert = (first: string, date: string): Artifact => ({
  kind: 'DoD Cyber Cert',
  filename: `Brown_${first}_(LM)_DoD_Cyber_Cert_${date}.pdf`,
  path: `Organizations/LM/LM DoD Cyber Cert/Brown_${first}_(LM)_DoD_Cyber_Cert_${date}.pdf`
});
const proposal = (id: string, date: string): SyncNewUser => ({
  id,
  record: person(id, 'Jake', [cert('Jake', date)]),
  source: 'Supporting evidence',
  emailRequired: false,
  matchToUserId: 'u1'
});
const match = (
  recorded: Artifact[],
  items: SyncNewUser[],
  approved: SyncCandidate[] = [],
  reworkPaths: string[] = []
) =>
  applyConfirmedUserMatches({
    items,
    users: [person('u1', 'Jacob', recorded)],
    approved,
    reworkPaths,
    emailAccepted: () => true,
    relabel: async previous => ({
      moves: previous.artifacts.map(before => ({
        before,
        after: {
          ...before,
          filename: before.filename.replace('Jake', 'Jacob'),
          path: (before.path ?? '').replace('Jake', 'Jacob')
        }
      })),
      issues: []
    })
  });

test('a document of any past year passes the gate, and one dated in the future does not', () => {
  const gate = (date: string) => evidenceFilenamePassesStorageGate(cert('Jacob', date).filename, 'LM');
  assert.equal(gate('05MAR2019'), true);
  assert.equal(gate('05MAR2099'), false);
});

test('a user added from an expired document has the SAAR Missing and that document Overdue', () => {
  const user = person('n1', 'Jacob', [cert('Jacob', '05MAR2019')]);
  assert.equal(statusFor(user, 'SAAR'), 'Missing');
  assert.equal(statusFor(user, 'DoD Cyber Cert'), 'Overdue');
});

test('a matched older document never replaces a newer one on the record', async () => {
  const older = await match([cert('Jacob', '05MAR2026')], [proposal('n1', '05MAR2023')]);
  assert.deepEqual(older.candidates, []);
  assert.equal(older.moves.length, 1, 'the file still gets the name of the user it belongs to');
  assert.deepEqual(older.failures, []);
  assert.deepEqual(older.older, [cert('Jacob', '05MAR2023').filename], 'the completion message counts it');
  const same = await match([cert('Jacob', '05MAR2026')], [proposal('n1', '05MAR2026')]);
  assert.deepEqual(same.candidates, []);
});

test('a renamed document that is not recorded is named to storage once the records are saved, so a rename that waits for Commit is made', async () => {
  const paths = (list: readonly UnrecordedMatch[]) => list.map(item => item.artifact.path),
    one = await match([cert('Jacob', '05MAR2026')], [proposal('n1', '05MAR2023')]);
  assert.deepEqual(paths(one.unrecorded), [cert('Jacob', '05MAR2023').path]);
  assert.equal(one.unrecorded[0]?.target.id, 'u1');
  // The newer of two matches is recorded; the one it replaces was renamed already.
  const two = await match([], [proposal('n1', '05MAR2024'), proposal('n2', '05MAR2025')]);
  assert.deepEqual(paths(two.unrecorded), [cert('Jacob', '05MAR2024').path]);
  assert.deepEqual(two.older, [cert('Jacob', '05MAR2024').filename]);
  assert.deepEqual((await match([], [proposal('n1', '05MAR2023')])).unrecorded, [], 'a recorded document is not named');

  // Storage is told of a rename that waits for Commit, and of no other.
  const waiting = cert('Jacob', '05MAR2023'),
    renamed = cert('Jacob', '05MAR2022'),
    refused = cert('Jacob', '05MAR2021'),
    target = person('u1', 'Jacob', []),
    queued = new Set([waiting.path ?? '', refused.path ?? '', 'another relabel']),
    told: [string, string][] = [],
    result = await leaveMatchesUnrecorded(
      [waiting, renamed, refused].map(artifact => ({artifact, target})),
      queued,
      async (artifact, user) => {
        if (artifact === refused) throw new Error('refused');
        told.push([artifact.path ?? '', user.id]);
      }
    );
  assert.deepEqual(told, [[waiting.path, 'u1']]);
  assert.deepEqual(result.failures, [
    `${refused.filename}: the rename waits for Commit and is left for review there (refused)`
  ]);
  assert.deepEqual(
    [...queued],
    [waiting.path, 'another relabel'],
    'a rename left for review is not one made at Commit'
  );
  assert.equal(
    result.summary,
    ' 1 matched document was renamed but not recorded, and 1 matched document is renamed at Commit and not recorded, because the user has one that is as new or newer.'
  );
  assert.equal(
    result.audit,
    ' (2 matched document(s) renamed for their user and not recorded: the user has one as new or newer; 1 of them at Commit)'
  );
  assert.deepEqual(await leaveMatchesUnrecorded([], new Set(), async () => undefined), {
    failures: [],
    audit: '',
    summary: ''
  });
  const atOnce = await leaveMatchesUnrecorded(
    [waiting, renamed].map(artifact => ({artifact, target})),
    new Set(),
    async () => {
      throw new Error('not asked');
    }
  );
  assert.deepEqual(atOnce, {
    failures: [],
    audit: ' (2 matched document(s) renamed for their user and not recorded: the user has one as new or newer)',
    summary: ' 2 matched documents were renamed but not recorded, because the user has one that is as new or newer.'
  });

  // Apply names the files only once its records are saved: one that fails before leaves the renames for review.
  const save = 'await writeSystemManifest(pendingSync.handle,pendingSync.systemId,pendingSync.systems,nextUsers);',
    name =
      'const leftUnrecorded=await leaveMatchesUnrecorded(matchedResult.unrecorded,queuedRelabels,(artifact,target)=>leaveRelabelUnrecorded(pendingSync.handle,artifact,target,queuedRelabels));matchedDiscoveryFailures.push(...leftUnrecorded.failures);';
  assert.ok(page.includes(save + name), 'the files are named straight after the records are saved');
  assert.equal(page.split('leaveRelabelUnrecorded(').length, 2, 'and nowhere else');
  assert.ok(page.includes('${leftUnrecorded.audit}') && page.includes('${leftUnrecorded.summary}'));
  const storage = readSource(new URL('../app/evidence-storage.ts', import.meta.url), 'utf8'),
    leave = storage.slice(storage.indexOf('export async function leaveRelabelUnrecorded('));
  assert.match(
    leave,
    /^[^]*?if\(!isPortableRoot\(root\)\|\|!artifact\.path\|\|!queued\.has\(artifact\.path\)\)return;/
  );
  assert.ok(
    leave
      .slice(0, leave.indexOf('export async function', 1))
      .includes(
        "portableRelabelAction(artifact.path,user.organization,artifact.kind,artifact.filename,artifact.sha256??'',fullRescanRunOpen,true),{method:'POST'}"
      ),
    'the request says unrecorded'
  );
  assert.match(
    readSource(new URL('../app/portable-request-utils.ts', import.meta.url), 'utf8'),
    /unrecorded\?'&unrecorded=1':''/
  );
  const launcher = (file: string) => readSource(new URL(`../portable-launcher/${file}`, import.meta.url), 'utf8');
  assert.match(launcher('Program.cs'), /OptionalQueryValue\(target, "unrecorded"\), "1"/);
  assert.match(
    launcher('PortableShareMovesSettle.cs'),
    /MapFlag\(entry, ShareMoveUnrecordedField\) \|\| !NeedsRecord\(MapField\(entry, "shareMoveAction"\)\)/
  );
  assert.match(
    launcher('PortableRestoreActiveQueue.cs'),
    /return action == "relabel" \|\| action == "restore-saar" \|\| action == "restore";/
  );
});

test('a matched newer document is recorded, and the newest of several matches wins in either order', async () => {
  const names = (result: Awaited<ReturnType<typeof match>>) => result.candidates.map(item => item.filename);
  assert.deepEqual(names(await match([cert('Jacob', '05MAR2023')], [proposal('n1', '05MAR2026')])), [
    cert('Jacob', '05MAR2026').filename
  ]);
  assert.deepEqual(names(await match([], [proposal('n1', '05MAR2023')])), [cert('Jacob', '05MAR2023').filename]);
  for (const dates of [
    ['05MAR2024', '05MAR2025'],
    ['05MAR2025', '05MAR2024']
  ])
    assert.deepEqual(
      names(
        await match(
          [],
          dates.map((date, index) => proposal(`n${index}`, date))
        )
      ),
      [cert('Jacob', '05MAR2025').filename]
    );
});

test('a matched document does not replace a newer update approved in the same review', async () => {
  const approved: SyncCandidate = {
    id: 'c1',
    userId: 'u1',
    kind: 'DoD Cyber Cert',
    filename: cert('Jacob', '05MAR2026').filename,
    path: 'x',
    status: 'Current'
  };
  assert.deepEqual((await match([], [proposal('n1', '05MAR2025')], [approved])).candidates, []);
  assert.match(page, /approved:\[\.\.\.byUser\.values\(\)\]\.flat\(\)/);
});

test('a person deleted since the last Commit, or whose SAAR was refused, is not proposed from documents', () => {
  const move = {id: 'm1', userId: 'u9', userLabel: 'Brown, Jacob', requestedAt: '', requestedBy: ''},
    system: Pick<SystemRecord, 'pendingEvidenceMoves'> = {
      pendingEvidenceMoves: [
        {
          ...move,
          work: 'archive-deleted-user',
          user: {id: 'u9', last: 'Brown', first: 'Jacob', organization: 'LM', disabled: false, artifacts: []}
        },
        {...move, id: 'm2', work: 'archive-user'}
      ]
    };
  assert.deepEqual([...deletedUserScopes(system)], [identityOrganizationKey('BROWN', 'jacob', 'lm')]);
  assert.deepEqual([...deletedUserScopes({})], []);
  assert.match(page, /notProposedScopes=deletedUserScopes\(sourceSystem\)/);
  assert.equal(
    page.split('notProposedScopes.add(key)').length - 1,
    2,
    'both when an Official Email is on another record'
  );
  assert.match(
    page,
    /\[existingIdentityScopes,proposedNewUserScopes,collisionIdentityScopes,notProposedScopes\]\.some\(/
  );
});

const propose = (documents: Artifact[], excluded: string[] = []) => {
  let next = 0;
  return documentOnlyUsers(
    documents.map(({filename, path}) => ({filename, path: path ?? ''})),
    {
      systemId: 'sys-1',
      newId: () => `n${next++}`,
      organizationOf: item => item.path.split('/')[1] ?? '',
      excluded: key => excluded.includes(key)
    }
  );
};

test('documents of any age propose one user per person, with the newest of each type and no SAAR', () => {
  const [found, ...others] = propose([cert('Jacob', '05MAR2019'), cert('Jacob', '05MAR2021')]);
  assert.deepEqual(others, []);
  assert.deepEqual(
    found?.record.artifacts.map(item => item.filename),
    [cert('Jacob', '05MAR2021').filename]
  );
  assert.equal(found.record.email, '');
  assert.equal(found.emailRequired, false);
  assert.deepEqual(found.record.roles, ['General']);
  assert.equal(statusFor(found.record, 'SAAR'), 'Missing');
  assert.equal(propose([cert('Jacob', '05MAR2019'), cert('Anna', '05MAR2019')]).length, 2);
});

test('a SAAR alone or an excluded person proposes nobody', () => {
  assert.deepEqual(propose([{kind: 'SAAR', filename: 'Brown_Jacob_(LM)_GEN_SAAR_05MAR2025.pdf', path: 'a/LM/b'}]), []);
  assert.deepEqual(propose([cert('Jacob', '05MAR2019')], [identityOrganizationKey('Brown', 'Jacob', 'LM')]), []);
});

test('a file the record still holds under its old name is recorded again under the new one', async () => {
  const result = await match([cert('Jake', '05MAR2026')], [proposal('n1', '05MAR2026')]);
  assert.deepEqual(
    result.candidates.map(item => item.filename),
    [cert('Jacob', '05MAR2026').filename]
  );
});

test('a newer recorded document that the same review marks REWORK does not hold back a matched one', async () => {
  const recorded = cert('Jacob', '05MAR2026');
  assert.equal(
    (await match([recorded], [proposal('n1', '05MAR2025')], [], [recorded.path ?? ''])).candidates.length,
    1
  );
});

test('when the REWORK of the newer recorded document fails, the matched older one is not recorded', async () => {
  const recorded = cert('Jacob', '05MAR2026'),
    users = [person('u1', 'Jacob', [recorded])],
    {candidates, moves} = await match([recorded], [proposal('n1', '05MAR2025')], [], [recorded.path ?? '']),
    updates = () => new Map([['u1', [...candidates]]]),
    failed = updates(),
    done = updates();
  assert.deepEqual(dropMatchesBehindUnreworked(failed, candidates, users, [recorded.path ?? '']), [
    cert('Jacob', '05MAR2025').filename
  ]);
  assert.deepEqual(failed.get('u1'), []);
  assert.deepEqual(dropMatchesBehindUnreworked(done, candidates, users, []), []);
  assert.equal(done.get('u1')?.length, 1);
  // The file has its new name and is not recorded, so it is named to storage like any other such file.
  const left: UnrecordedMatch[] = [];
  dropMatchesBehindUnreworked(updates(), candidates, users, [recorded.path ?? ''], moves, left);
  assert.deepEqual(
    left.map(item => [item.artifact.path, item.target.id]),
    [[cert('Jacob', '05MAR2025').path, 'u1']]
  );
  dropMatchesBehindUnreworked(updates(), candidates, users, [], moves, left);
  assert.equal(left.length, 1, 'a match that stays in the updates is recorded');
  assert.ok(
    page.includes(
      'dropMatchesBehindUnreworked(byUser,matchedResult.candidates,pendingSync.users,unreworkedPaths,matchedEvidenceMoves,matchedResult.unrecorded)'
    )
  );
});

test('conflicting SAARs still compare their Official Emails with the existing records', () => {
  assert.match(
    page,
    /const\{email\}=await readNewUserSaar\(evidence\);if\(existingEmailGroups\.has\(email\.trim\(\)\.toUpperCase\(\)\)\)emailTaken=true/
  );
  assert.match(page, /if\(emailTaken\)notProposedScopes\.add\(key\)/);
});
