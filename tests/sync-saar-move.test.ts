import assert from 'node:assert/strict';
import test from 'node:test';
import {
  reworkMarkedSaarReturns,
  syncSaarReturnMovable,
  syncSaarReturns,
  syncSaarReworkHint,
  type SyncSaarReturn
} from '../app/application/sync-saar-returns.ts';
import {moveSyncSaarReturns, syncSaarMoveMessage} from '../app/application/sync-saar-move.ts';
import {moveSyncFileToNewSaars, type NewSaarsRequest} from '../app/infrastructure/new-saars-client.ts';
import {decodeNewSaarMoveResponse} from '../app/infrastructure/portable-contracts.ts';
import {SessionLeaseLostError} from '../app/portable-request-utils.ts';
import type {FileDigest} from '../app/application/sync-file-digests.ts';
import type {SaarRequest} from '../app/domain/saar-requests.ts';
import {readSource} from './support/read-source.ts';

// Sync review's Move to New SAARs folder (R-A2): which rows can move, the REWORK_ copy hint, the client, the
// orchestration and the launcher rules. tests/PortableNewSaarMoveTests.cs runs the move itself. Synthetic data only.
const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8'),
  review = readSource(new URL('../app/components/SyncReview.tsx', import.meta.url), 'utf8'),
  policy = readSource(new URL('../portable-launcher/LauncherPolicy.cs', import.meta.url), 'utf8'),
  routes = readSource(new URL('../portable-launcher/PortableNewSaarFiles.cs', import.meta.url), 'utf8'),
  folder = readSource(new URL('../portable-launcher/PortableNewSaars.cs', import.meta.url), 'utf8');
const sha = (character: string) => character.repeat(64);
const row = (filename: string, extra: Partial<SyncSaarReturn> = {}): SyncSaarReturn => ({
  id: `saar-return:Organizations/ABC/${filename}`,
  filename,
  path: `Organizations/ABC/${filename}`,
  requestIds: ['r1'],
  requests: ['Doe, Jane (ABC)'],
  how: 'copy-name',
  form: 'not-read',
  ...extra
});
const moveReply = (name: string, hash: string) =>
  new Response(JSON.stringify({moved: true, organization: 'ABC', name, sha256: hash}), {
    status: 200,
    headers: {'Content-Type': 'application/json'}
  });

test('only a PDF directly in an organization folder can move; REWORK-marked rows are found for the hint', () => {
  assert.equal(syncSaarReturnMovable(row('Doe_Jane_(ABC)_SAAR_copy_02.pdf')), true);
  assert.equal(syncSaarReturnMovable({path: 'Organizations\\ABC\\Doe_Jane_(ABC)_SAAR_copy_02.pdf'}), true);
  assert.equal(syncSaarReturnMovable({path: 'Organizations/ABC/ABC SAAR/Doe_Jane_(ABC)_SAAR_copy_02.pdf'}), false);
  assert.equal(syncSaarReturnMovable({path: 'Organizations/ABC/Doe_Jane_(ABC)_SAAR_copy_02.pdf.zip'}), false);
  assert.equal(syncSaarReturnMovable({path: 'ABC/Doe_Jane_(ABC)_SAAR_copy_02.pdf'}), false);
  const marked = row('REWORK_Doe_Jane_(ABC)_SAAR_copy_02.pdf'),
    nested = row('REWORK_Doe_Jane_(ABC)_SAAR_copy_03.pdf', {
      path: 'Organizations/ABC/Old/REWORK_Doe_Jane_(ABC)_SAAR_copy_03.pdf'
    });
  assert.deepEqual(reworkMarkedSaarReturns([row('Doe_Jane_(ABC)_SAAR_copy_02.pdf'), marked, nested]), [marked]);
});

test('the REWORK_ copy hint says what happened and what the move does', () => {
  assert.equal(
    syncSaarReworkHint(1),
    'One file here was marked REWORK by an earlier Sync. It belongs to an open SAAR request, so it is not REWORK. Move it to the New SAARs folder; the REWORK_ prefix is dropped.'
  );
  assert.equal(
    syncSaarReworkHint(3),
    '3 files here were marked REWORK by an earlier Sync. They belong to an open SAAR request, so they are not REWORK. Move them to the New SAARs folder; the REWORK_ prefix is dropped.'
  );
});

test('Sync keeps the SHA-256 of each matched file it read, so the move refuses a file that changed', () => {
  const open: SaarRequest = {
      id: 'r1',
      created: '2026-12-01T15:00:00.000Z',
      createdBy: 'Synthetic Operator',
      person: {
        last: 'Doe',
        first: 'Jane',
        middle: '',
        organization: 'ABC',
        email: 'jane.doe@example.test',
        designation: 'CIV'
      },
      accountType: 'General',
      privilegedTypes: [],
      justification: 'Synthetic access.',
      stage: 'accountCreated',
      stageSince: '2026-12-02T15:00:00.000Z',
      copies: [],
      drafts: [],
      status: 'open'
    },
    read: FileDigest = {containerSha256: sha('c'), pdfSha256: sha('c'), encryptedPdf: false, pdfName: 'x.pdf'};
  const found = [
    ...syncSaarReturns({
      evidence: [
        {path: 'Organizations/ABC/Doe_Jane_(ABC)_SAAR_copy_02.pdf', filename: 'Doe_Jane_(ABC)_SAAR_copy_02.pdf'},
        {path: 'Organizations/ABC/Doe_Jane_(ABC)_SAAR_copy_03.pdf', filename: 'Doe_Jane_(ABC)_SAAR_copy_03.pdf'}
      ],
      rejected: [],
      requests: [open],
      templateNames: [],
      rootName: 'Root',
      digest: file => (file.path.endsWith('_02.pdf') ? read : undefined),
      inSaarArchive: () => false,
      formsChecked: false
    }).values()
  ];
  assert.deepEqual(
    found.map(item => [item.filename, item.sha256]),
    [
      ['Doe_Jane_(ABC)_SAAR_copy_02.pdf', sha('c')],
      ['Doe_Jane_(ABC)_SAAR_copy_03.pdf', undefined]
    ]
  );
});

test('the client posts the path and the listed SHA-256 to new-saar-move and checks the reply', async () => {
  const calls: {action: string; body: unknown}[] = [];
  const send: NewSaarsRequest = async (action, init) => {
    calls.push({action, body: init?.body ? JSON.parse(String(init.body)) : undefined});
    return moveReply('Doe_Jane_(ABC)_SAAR_copy_02.pdf', sha('a'));
  };
  const moved = await moveSyncFileToNewSaars(send, {
    path: 'Organizations/ABC/REWORK_Doe_Jane_(ABC)_SAAR_copy_02.pdf',
    sha256: sha('A')
  });
  assert.deepEqual(calls, [
    {
      action: 'new-saar-move',
      body: {path: 'Organizations/ABC/REWORK_Doe_Jane_(ABC)_SAAR_copy_02.pdf', sha256: sha('A')}
    }
  ]);
  assert.equal(moved.name, 'Doe_Jane_(ABC)_SAAR_copy_02.pdf');
  await moveSyncFileToNewSaars(send, {path: 'Organizations/ABC/x.pdf'});
  assert.deepEqual(calls[1]?.body, {path: 'Organizations/ABC/x.pdf'}, 'no SHA-256 is sent when Sync did not read one');
  await assert.rejects(
    moveSyncFileToNewSaars(send, {path: 'Organizations/ABC/x.pdf', sha256: sha('b')}),
    /did not confirm the file that was moved/
  );
  assert.throws(() => decodeNewSaarMoveResponse({moved: true, organization: 'ABC', name: 'x.pdf', sha256: 'zz'}));
  const refused: NewSaarsRequest = async () =>
    new Response('The file changed after Sync listed it, so it was not moved. Run Sync again.', {status: 400});
  await assert.rejects(
    moveSyncFileToNewSaars(refused, {path: 'Organizations/ABC/x.pdf', sha256: sha('a')}),
    /The file changed after Sync listed it, so it was not moved\. Run Sync again\./
  );
});

test('moving several rows reports each refusal, keeps going, and stops only when Full Access is lost', async () => {
  const sent: string[] = [];
  const send: NewSaarsRequest = async (_action, init) => {
    const body = JSON.parse(String(init?.body)) as {path: string};
    sent.push(body.path);
    if (body.path.includes('copy_03'))
      return new Response(
        'The same file is already waiting in the New SAARs folder, so this copy was left where it is.',
        {
          status: 400
        }
      );
    return moveReply(
      body.path
        .split('/')
        .pop()!
        .replace(/^REWORK_/, ''),
      sha('a')
    );
  };
  const result = await moveSyncSaarReturns(send, [
    row('REWORK_Doe_Jane_(ABC)_SAAR_copy_02.pdf', {sha256: sha('a')}),
    row('Doe_Jane_(ABC)_SAAR_copy_03.pdf'),
    row('Doe_Jane_(ABC)_SAAR_copy_04.pdf', {path: 'Organizations/ABC/ABC SAAR/Doe_Jane_(ABC)_SAAR_copy_04.pdf'})
  ]);
  assert.deepEqual(sent, [
    'Organizations/ABC/REWORK_Doe_Jane_(ABC)_SAAR_copy_02.pdf',
    'Organizations/ABC/Doe_Jane_(ABC)_SAAR_copy_03.pdf'
  ]);
  assert.deepEqual(result.movedIds, ['saar-return:Organizations/ABC/REWORK_Doe_Jane_(ABC)_SAAR_copy_02.pdf']);
  assert.equal(
    syncSaarMoveMessage(result),
    'Moved 1 file on this computer to:\nABC New SAARs/Doe_Jane_(ABC)_SAAR_copy_02.pdf\n\n' +
      'To add it to its request, open SAAR Requests, choose Add Returned SAARs and pick it from that New SAARs folder in the local copy.\n\nLeft in place:\n' +
      'Doe_Jane_(ABC)_SAAR_copy_03.pdf: The same file is already waiting in the New SAARs folder, so this copy was left where it is.\n' +
      'Doe_Jane_(ABC)_SAAR_copy_04.pdf: only a PDF directly in an organization folder can be moved.'
  );
  assert.equal(syncSaarMoveMessage({movedIds: [], moved: [], failures: []}), 'No file was moved.');
  const lost: NewSaarsRequest = async () => {
    throw new SessionLeaseLostError('Full Access was lost.');
  };
  const stopped = await moveSyncSaarReturns(lost, [
    row('Doe_Jane_(ABC)_SAAR_copy_02.pdf'),
    row('Doe_Jane_(ABC)_SAAR_copy_03.pdf')
  ]);
  assert.ok(stopped.leaseLost?.error instanceof SessionLeaseLostError);
  assert.deepEqual([stopped.movedIds, stopped.leaseLost?.notTried], [[], 2]);
});

test('a lost Full Access lease partway keeps the files already moved and says how many were not moved', async () => {
  const sent: string[] = [];
  const send: NewSaarsRequest = async (_action, init) => {
    const body = JSON.parse(String(init?.body)) as {path: string};
    sent.push(body.path);
    if (sent.length === 2) throw new SessionLeaseLostError('Full Access was lost.');
    return moveReply(
      body.path
        .split('/')
        .pop()!
        .replace(/^REWORK_/, ''),
      sha('a')
    );
  };
  const result = await moveSyncSaarReturns(send, [
    row('REWORK_Doe_Jane_(ABC)_SAAR_copy_02.pdf'),
    row('REWORK_Doe_Jane_(ABC)_SAAR_copy_03.pdf'),
    row('REWORK_Doe_Jane_(ABC)_SAAR_copy_04.pdf')
  ]);
  assert.equal(sent.length, 2, 'the third file is not tried once the lease is lost');
  assert.deepEqual(result.movedIds, ['saar-return:Organizations/ABC/REWORK_Doe_Jane_(ABC)_SAAR_copy_02.pdf']);
  assert.equal(result.leaseLost?.notTried, 2);
  assert.equal(
    syncSaarMoveMessage(result),
    'Moved 1 file on this computer to:\nABC New SAARs/Doe_Jane_(ABC)_SAAR_copy_02.pdf\n\n' +
      'To add it to its request, open SAAR Requests, choose Add Returned SAARs and pick it from that New SAARs folder in the local copy.\n\n' +
      'Full Access ended, so the move stopped. 2 chosen files were not moved and stay in the Sync review.'
  );
  assert.equal(
    syncSaarMoveMessage({
      movedIds: ['a', 'b'],
      moved: ['ABC New SAARs/a.pdf', 'GOV New SAARs/b (2).pdf'],
      failures: []
    }),
    'Moved 2 files on this computer to:\nABC New SAARs/a.pdf\nGOV New SAARs/b (2).pdf\n\n' +
      'To add them to their requests, open SAAR Requests, choose Add Returned SAARs and pick them from those New SAARs folders in the local copy.'
  );
  // The page removes the moved rows and saves the review before it reports the lost lease.
  const handler = page.slice(
    page.indexOf('async function moveSaarReturnsToNewSaars'),
    page.indexOf('async function discardLastResult')
  );
  assert.ok(handler.length > 0);
  assert.match(
    handler,
    /if\(result\.leaseLost&&!moved\.size&&!result\.failures\.length\)throw result\.leaseLost\.error;/
  );
  assert.ok(handler.indexOf('rememberSyncReview(') < handler.indexOf('notify('));
  assert.ok(handler.indexOf('notify(') < handler.indexOf('reportOperationalError('));
});

test('saving the review after a move keeps the records fingerprint it was first saved with', () => {
  const handler = page.slice(
    page.indexOf('async function moveSaarReturnsToNewSaars'),
    page.indexOf('async function discardLastResult')
  );
  assert.match(handler, /rememberSyncReview\(review\.systemId,next,review\.systems,review\.users,true\)/);
  assert.doesNotMatch(handler, /rememberSyncReview\([^)]*,systems,users/);
  const remember = page.slice(
    page.indexOf('const rememberSyncReview='),
    page.indexOf('async function moveSaarReturnsToNewSaars')
  );
  assert.ok(remember.length > 0);
  assert.match(
    remember,
    /previous=syncReviewBases\.get\(systemId\),base=request&&review\?\(keepBase&&previous\)\|\|recordsFingerprint\(baseSystems,baseUsers,/
  );
  assert.match(remember, /if\(base\)syncReviewBases\.set\(systemId,base\);else syncReviewBases\.delete\(systemId\);/);
  assert.match(remember, /savedSyncReview\(review,await base,currentActor\(\)\)/);
  // A review restored from its saved copy carries that copy's fingerprint forward.
  assert.match(
    page,
    /restoredSyncReview\(saved\.sync,root,saveGenerations\.current\(systemId\)\);syncReviewBases\.set\(systemId,Promise\.resolve\(saved\.sync\.baseStateHash\)\);/
  );
});

test('the move is Full Access only, refused in Read-Only, local only, and offered only with Full Access', () => {
  const readOnly = policy.slice(
    policy.indexOf('internal static bool ReadOnlyStorageActionAllowed'),
    policy.indexOf('internal static long RequestBodyLimit')
  );
  assert.ok(readOnly.length > 0);
  assert.doesNotMatch(readOnly, /new-saar-move/, 'no Read-Only entry, so Read-Only refuses it');
  const localOnly = policy.slice(
    policy.indexOf('internal static bool StorageActionWritesOnlyLocalCopy'),
    policy.indexOf('internal static bool StorageActionUsesOperationReceipt')
  );
  assert.match(localOnly, /"new-saar-move"/);
  assert.match(policy, /\|\| action == "new-saar-move" ?\) return 4L \* KiB;/);
  assert.match(
    routes,
    /if \(post && action == "new-saar-move"\) return storage\.MoveSyncFileToNewSaars\(systemId, body\);/
  );
  const move = folder.slice(
    folder.indexOf('public string MoveSyncFileToNewSaars'),
    folder.indexOf('// Where processed New SAARs files are kept')
  );
  assert.ok(move.length > 0);
  assert.doesNotMatch(move, /AppendAudit|(?<![A-Za-z])Root\(|File\.Delete|TryDelete|File\.Copy/);
  assert.match(move, /MoveNewSaarChecked\(source, target, sha256, null\);/);
  assert.match(
    page,
    /onMoveToNewSaars=\{fullAccessActive&&isPortableRoot\(pendingSync\.handle\)\?items=>moveSaarReturnsToNewSaars\(pendingSync,items\):undefined\}/
  );
  assert.match(review, /\{moveToNewSaars&&syncSaarReturnMovable\(item\)&&<button/);
  assert.match(review, /\{moveToNewSaars&&reworkMarkedReturns\.length>0&&<p className="hint">/);
});
