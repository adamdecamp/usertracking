import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {
  commitAuditBatch,
  commitMovesAuditSuffix,
  decodeMoveReviewList,
  decodeMoveRetry,
  moveReviewDismissAudit,
  moveReviewRetryAudit,
  retargetArtifactPath
} from '../app/application/move-review.ts';
import {decodePublishResponse} from '../app/infrastructure/portable-contracts.ts';
import {readSource} from './support/read-source.ts';

const from = 'Organizations/GOV/GOV DoD Cyber Cert/Sample_Person_(GOV)_DoD_Cyber_Cert_04JAN2026.pdf.zip',
  to = 'Organizations/GOV/GOV Archive/2026-12-17/Sample_Person_(GOV)_DoD_Cyber_Cert_04JAN2026.pdf.zip';

test('Try Again points the records at the intended path, and leaves other records untouched', () => {
  const users = [
    {id: 'u1', artifacts: [{kind: 'cyber', filename: 'Sample_Person.pdf.zip', path: from.replaceAll('/', '\\')}]},
    {id: 'u2', artifacts: [{kind: 'cyber', filename: 'Other.pdf.zip', path: 'Organizations/GOV/Other.pdf.zip'}]}
  ];
  const next = retargetArtifactPath(users, from, to);
  assert.equal(next[0]?.artifacts[0]?.path, to);
  assert.equal(next[0]?.artifacts[0]?.filename, 'Sample_Person_(GOV)_DoD_Cyber_Cert_04JAN2026.pdf.zip');
  assert.equal(next[1], users[1]);
  assert.equal(retargetArtifactPath(users, 'Organizations/GOV/None.pdf.zip', to), users);
});

test('the foreground COMMIT line carries the moves part before its details, then the per-move lines', () => {
  const moves = {
    applied: 2,
    healed: 1,
    reviewed: 1,
    retired: 1,
    retirePending: 0,
    oldCopies: 1,
    auditLines: ['COMMIT FILE MOVE REVIEW: a → b (archive) not moved: missing on the system folder; records keep a']
  };
  assert.equal(commitMovesAuditSuffix(undefined), '');
  assert.equal(commitMovesAuditSuffix({...moves, applied: 0, healed: 0, reviewed: 0, oldCopies: 0}), '');
  assert.deepEqual(commitAuditBatch('COMMIT LOCAL WORKSPACE: x; 0 publication warnings', moves, 'detail'), [
    'COMMIT LOCAL WORKSPACE: x; 0 publication warnings; file moves: 2 applied, 1 restored from the local copy, 1 left for review, 1 old copies left in place; detail',
    moves.auditLines[0]
  ]);
  assert.deepEqual(commitAuditBatch('COMMIT LOCAL WORKSPACE: x', undefined, ''), ['COMMIT LOCAL WORKSPACE: x']);
  // The background job writes the same words (PortableShareMovesAudit.cs ShareMoveAuditSuffix).
  const launcher = readFileSync(new URL('../portable-launcher/PortableShareMovesAudit.cs', import.meta.url), 'utf8');
  for (const words of ['"; file moves: "', '" applied, "', '" restored from the local copy, "', '" left for review, "'])
    assert.ok(launcher.includes(words), words);
  assert.ok(launcher.includes('" old copies left in place"'));
});

test('a Commit result decodes its file moves and refuses a malformed moves part', () => {
  const base = {saved: '2026-12-17T00:00:00Z'},
    moves = {applied: 1, healed: 0, reviewed: 0, retired: 1, retirePending: 0, oldCopies: 0, auditLines: []};
  assert.equal(decodePublishResponse(base).moves, undefined);
  assert.deepEqual(decodePublishResponse({...base, moves}).moves, moves);
  assert.throws(() => decodePublishResponse({...base, moves: {...moves, applied: -1}}));
  assert.throws(() => decodePublishResponse({...base, moves: {...moves, auditLines: ['x'.repeat(501)]}}));
});

test('the Recovery Center decodes file move items and refuses unknown kinds', () => {
  const items = decodeMoveReviewList({
    items: [
      {key: from, kind: 'move', path: from, intended: to, action: 'archive', reason: 'missing on the system folder'},
      {
        key: to,
        kind: 'retire-pending',
        path: from,
        intended: to,
        action: 'retire',
        reason: 'could not be removed',
        attempts: 2
      }
    ]
  });
  assert.equal(items.length, 2);
  assert.equal(items[1]?.attempts, 2);
  assert.throws(() => decodeMoveReviewList({items: [{...items[0], kind: 'other'}]}));
  assert.throws(() => decodeMoveReviewList({}));
  assert.deepEqual(decodeMoveRetry({retried: true, from, to}), {from, to});
  const item = items[0];
  assert.ok(item);
  assert.equal(
    moveReviewRetryAudit(item, to),
    `FILE MOVE REVIEW RETRY: ${from} → ${to} (archive) armed again for the next Commit`
  );
  assert.equal(
    moveReviewDismissAudit(item),
    `FILE MOVE REVIEW DISMISS: ${from} kept in place (archive: missing on the system folder)`
  );
});

test('the Recovery Center lists moves to try again and old copies to dismiss, for Full Access only', () => {
  const hook = readSource('app/components/useRecoveryCenter.ts', 'utf8'),
    panel = readSource('app/components/RecoveryPanel.tsx', 'utf8'),
    modal = readSource('app/components/OperationalPanels.tsx', 'utf8'),
    page = readSource('app/page.tsx', 'utf8');
  assert.match(hook, /options\.canWrite\?await decodeJsonResponse\(await options\.request\('share-move-review'\)/);
  assert.match(hook, /body:JSON\.stringify\(\{operation,key:item\.key,path:item\.path\}\)/);
  assert.match(hook, /await options\.onMoveRetargeted\?\.\(moved\.from,moved\.to\)/);
  assert.match(panel, /File Moves Not Done at Commit/);
  assert.match(panel, /Old Copies Left on the System Folder/);
  assert.match(panel, /canWrite&&item\.kind==='old-copy'&&/);
  assert.match(modal, /<MoveReviewSection items=\{moveReviews\} canWrite=\{canWrite\}/);
  assert.match(page, /const next=retargetArtifactPath\(users,from,to\)/);
});
