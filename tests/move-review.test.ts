import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {
  decodeMoveDismiss,
  decodeMoveReviewList,
  decodeMoveRetry,
  moveReviewDismissAudit,
  moveReviewRetryAudit,
  retargetArtifactPath
} from '../app/application/move-review.ts';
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

test('Keep Where It Is points only the dismissed Document back, by its hashes', () => {
  const own = 'a'.repeat(64),
    other = 'b'.repeat(64),
    at = (id: string, sha256?: string) => ({
      id,
      artifacts: [{kind: 'cyber', filename: 'Sample_Person.pdf.zip', path: to, ...(sha256 ? {sha256} : {})}]
    }),
    users = [at('u1', own.toUpperCase()), at('u2', other), at('u3')],
    kept = decodeMoveDismiss({dismissed: true, key: from, from: to, to: from, sha256: [own]});
  assert.deepEqual(kept, {from: [to], to: from, hashes: [own]});
  const next = retargetArtifactPath(users, to, from, [own]);
  assert.deepEqual(
    next.map(user => user.artifacts[0]?.path),
    [from, to, from]
  );
  // An old copy, or a name the records already have, changes nothing.
  assert.equal(decodeMoveDismiss({dismissed: true, key: from}), undefined);
  assert.throws(() => decodeMoveDismiss({from: to, to: from}), /invalid list of hashes/);
});

test('the planned archive name a Commit gave up for a free _N is pointed the same way as the reviewed path', () => {
  const planned = to,
    reserved = to.replace('.pdf.zip', '_1.pdf.zip'),
    own = 'c'.repeat(64),
    users = [
      {id: 'u1', artifacts: [{kind: 'cyber', filename: 'Sample_Person.pdf.zip', path: planned, sha256: own}]},
      {id: 'u2', artifacts: [{kind: 'cyber', filename: 'Sample_Person.pdf.zip', path: reserved, sha256: own}]}
    ],
    kept = decodeMoveDismiss({dismissed: true, key: from, from: reserved, alsoFrom: planned, to: from, sha256: [own]});
  assert.deepEqual(kept, {from: [reserved, planned], to: from, hashes: [own]});
  assert.deepEqual(
    retargetArtifactPath(users, kept.from, kept.to, kept.hashes).map(user => user.artifacts[0]?.path),
    [from, from]
  );
  const moved = decodeMoveRetry({retried: true, from, alsoFrom: planned, to: reserved, sha256: [own]});
  assert.deepEqual(moved, {from: [from, planned], to: reserved, hashes: [own]});
  assert.deepEqual(
    retargetArtifactPath(users, moved.from, moved.to, moved.hashes).map(user => user.artifacts[0]?.path),
    [reserved, reserved]
  );
  assert.throws(() => decodeMoveRetry({retried: true, from, alsoFrom: 7, to, sha256: [own]}));
});

test('Try Again points only its own Document at the move, never another Document recorded at the planned name', () => {
  const planned = to,
    reserved = to.replace('.pdf.zip', '_1.pdf.zip'),
    own = 'd'.repeat(64),
    other = 'e'.repeat(64),
    users = [
      {id: 'u1', artifacts: [{kind: 'cyber', filename: 'Sample_Person.pdf.zip', path: from, sha256: own}]},
      {id: 'u2', artifacts: [{kind: 'cyber', filename: 'Sample_Person.pdf.zip', path: planned, sha256: other}]},
      {id: 'u3', artifacts: [{kind: 'cyber', filename: 'Sample_Person.pdf.zip', path: from, sha256: other}]}
    ],
    moved = decodeMoveRetry({retried: true, from, alsoFrom: planned, to: reserved, sha256: [own.toUpperCase()]});
  const next = retargetArtifactPath(users, moved.from, moved.to, moved.hashes);
  assert.deepEqual(
    next.map(user => user.artifacts[0]?.path),
    [reserved, planned, from]
  );
  assert.equal(next[1], users[1]);
  // The launcher always gives the Document's hashes; an answer without them is refused before any record changes.
  assert.throws(
    () => decodeMoveRetry({retried: true, from, alsoFrom: planned, to: reserved}),
    /invalid list of hashes/
  );
  assert.throws(() => decodeMoveRetry({retried: true, from, to: reserved, sha256: []}), /invalid list of hashes/);
});

test('the launcher owns the file move audit lines, so no Commit caller in the page carries them', () => {
  const launcher = readFileSync(new URL('../portable-launcher/PortableWaitingAudit.cs', import.meta.url), 'utf8'),
    moves = readFileSync(new URL('../portable-launcher/PortableShareMovesAudit.cs', import.meta.url), 'utf8'),
    storage = readFileSync(new URL('../portable-launcher/PortableStorage.cs', import.meta.url), 'utf8'),
    job = readFileSync(new URL('../portable-launcher/PortableCommitJobAudit.cs', import.meta.url), 'utf8');
  // Both ends of PublishWorkspace (nothing to publish, and published) append them for every foreground caller.
  assert.equal(storage.split('leaseHeld == null ? TryAppendWaitingShareMoveAudit(systemId) : null').length - 1, 2);
  assert.match(job, /AppendWaitingShareMoveAudit\(job\.SystemId\);[^]*?job\.AuditRecorded = true;/);
  // The lines are forgotten only after the append, in one place, and only that place deletes the file.
  assert.match(
    launcher,
    /void AppendWaitingLines\([^]*?AppendLoggedLines\(systemId, directory, missing[^]*?;\s*ForgetWaitingLines\(systemId, workspaceRoot, stored, lines\);\s*\}/
  );
  assert.match(launcher, /void ForgetWaitingLines\([^]*?TryDelete\(ShareMoveAuditPath\(workspaceRoot\)\);/);
  assert.equal((launcher + moves + storage).split('TryDelete(ShareMoveAuditPath(').length - 1, 1);
  assert.doesNotMatch(readSource('app/page.tsx', 'utf8'), /(?<!SESSION )COMMIT FILE MOVE|result\.moves/);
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
  assert.deepEqual(decodeMoveRetry({retried: true, from, to, sha256: ['f'.repeat(64)]}), {
    from: [from],
    to,
    hashes: ['f'.repeat(64)]
  });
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
  assert.match(hook, /await options\.onMoveRetargeted\?\.\(moved\.from,moved\.to,moved\.hashes\)/);
  assert.match(hook, /if\(kept\)await options\.onMoveRetargeted\?\.\(kept\.from,kept\.to,kept\.hashes\)/);
  assert.match(panel, /File Moves Not Done at Commit/);
  assert.match(panel, /Old Copies Left on the System Folder/);
  assert.match(panel, /canWrite&&item\.kind==='old-copy'&&/);
  assert.match(modal, /<MoveReviewSection items=\{moveReviews\} canWrite=\{canWrite\}/);
  assert.match(
    page,
    /const next=retargetInSystem\(users,effectiveSelected,own=>retargetArtifactPath\(own,from,to,hashes\)\)/
  );
});
