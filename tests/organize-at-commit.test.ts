import test from 'node:test';
import assert from 'node:assert/strict';
import {portableNormalizeAction, portableOrganizeAction} from '../app/portable-request-utils.ts';
import {decodePathMutationResponse} from '../app/infrastructure/portable-contracts.ts';
import {
  atCommitCheck,
  atCommitSuffix,
  retargetArtifactPaths,
  retargetInSystem
} from '../app/application/move-review.ts';
import {
  queuedRenameAudit,
  renamerSelectedDetail,
  retargetQueuedRenames,
  settleQueuedRenames
} from '../app/application/queued-renames.ts';
import {readSource} from './support/read-source.ts';

// Local-first PR 8e: organize and normalize (rename, clear the REWORK marker) of a committed file are queued by the
// launcher and applied at Commit. Inside a Full Rescan run they still move at once, so the page marks every request.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
const evidence = read('../app/evidence-storage.ts'),
  launcher = read('../portable-launcher/Program.cs'),
  batches = read('../portable-launcher/PortableBatchMoves.cs'),
  storage = read('../portable-launcher/PortableStorage.cs');

test('the launcher queues an organize or rename of a file no record names too, and says so (PR 9a)', () => {
  const organize = read('../portable-launcher/PortableShareMovesOrganize.cs'),
    rules = read('../portable-launcher/PortableShareMovesPlanRules.cs');
  assert.match(organize, /if \(!named\)\s+LastCommittedRecordsMayName\(workspace, source, out named\);/);
  assert.match(
    organize,
    /QueueHashedShareMove\(systemId, source, canonical, action, null, expected, named, stamp, null, RunHold\(systemId, fullRescanRun, recorded\)\);\s*result\["queued"\] = true;\s*if \(!named\)\s+result\["unrecorded"\] = true;/
  );
  // The file is read once when its move is queued, and an organize checks those bytes.
  assert.match(
    organize,
    /expected = QueuedSourceSha256\(systemId, source, canonical, action == "organize", named && !unreadable, out stamp, fullRescanRun\);/
  );
  // Commit still leaves a relabel or a restored SAAR of such a file for review, and a rename chained onto one says so.
  // The one relabel it makes is that of a matched document that Apply left out of the records on purpose.
  assert.match(
    read('../portable-launcher/PortableShareMovesSettle.cs'),
    /return !MapFlag\(entry, "shareMoveRecordsNamedSource"\) && \(MapFlag\(entry, ShareMoveUnrecordedField\) \|\| !NeedsRecord\(MapField\(entry, "shareMoveAction"\)\)\);/
  );
  assert.match(
    read('../portable-launcher/PortableRestoreActiveQueue.cs'),
    /return action == "relabel" \|\| action == "restore-saar" \|\| action == "restore";/
  );
  assert.match(organize, /result\.ContainsKey\("queued"\) && AppliesWithoutRecord\(entry\)/);
  assert.match(
    rules,
    /else if \(!destinationNamed && !AppliesWithoutRecord\(entry\)\)\s+reason = ShareMoveNeverNamedReason;/
  );
  assert.equal(
    decodePathMutationResponse('renamed', 'x')({renamed: 'G/a.pdf', queued: true, unrecorded: true}).unrecorded,
    true
  );
  assert.equal(decodePathMutationResponse('renamed', 'x')({renamed: 'G/a.pdf', queued: true}).unrecorded, undefined);
  assert.match(evidence, /cancelled:result\.cancelled,unrecorded:result\.unrecorded,/);
});

test("the Document Renamer's hint claims a SHA-256 check only for a rename that moves a file", () => {
  const renamerSource = read('../app/components/DocumentRenamerModal.tsx').replace(/\s+/g, ' ');
  assert.match(
    renamerSource,
    /every rename that moves a file is checked by SHA-256 \(now, or at Commit for a file on the system folder\), and every rename is recorded in the audit log\./
  );
  assert.doesNotMatch(renamerSource, /every rename is checked by SHA-256/);
});

test('the organize and normalize requests mark a Full Rescan run only inside one', () => {
  const organize = new URLSearchParams(
      portableOrganizeAction('Organizations/GOV/a b.pdf.zip', 'DTA Training').split('?')[1]
    ),
    normalize = new URLSearchParams(
      portableNormalizeAction('Organizations/GOV/GOV SAAR/REWORK_a.pdf.zip', 'c&d.pdf.zip').split('?')[1]
    );
  assert.ok(portableOrganizeAction('x.pdf', 'SAAR').startsWith('organize?'));
  assert.ok(portableNormalizeAction('x.pdf', 'y.pdf').startsWith('normalize-date?'));
  assert.equal(organize.get('path'), 'Organizations/GOV/a b.pdf.zip');
  assert.equal(organize.get('folder'), 'DTA Training');
  assert.equal(organize.get('fullRescan'), null);
  assert.equal(normalize.get('path'), 'Organizations/GOV/GOV SAAR/REWORK_a.pdf.zip');
  assert.equal(normalize.get('filename'), 'c&d.pdf.zip');
  assert.equal(normalize.get('fullRescan'), null);
  assert.equal(new URLSearchParams(portableOrganizeAction('x.pdf', 'SAAR', true).split('?')[1]).get('fullRescan'), '1');
  assert.equal(
    new URLSearchParams(portableNormalizeAction('x.pdf', 'y.pdf', true).split('?')[1]).get('fullRescan'),
    '1'
  );
});

test('every organize and normalize caller sends the Full Rescan run flag, single and batched', () => {
  assert.match(evidence, /portableOrganizeAction\(candidate\.path,folder,fullRescanRunOpen\)/);
  assert.match(evidence, /portableNormalizeAction\(candidate\.path,target,fullRescanRunOpen\)/);
  assert.doesNotMatch(evidence, /`organize\?|`normalize-date\?/);
  assert.match(
    evidence,
    /moves\.map\(move=>\(\{path:move\.candidate\.path,folder:move\.folder,\.\.\.\(fullRescanRunOpen\?\{fullRescanRun:true\}:\{\}\)\}\)\)/
  );
  assert.match(
    evidence,
    /valid\.map\(item=>\(\{path:item\.rename\.candidate\.path,filename:item\.target,\.\.\.\(fullRescanRunOpen\?\{fullRescanRun:true\}:\{\}\)\}\)\)/
  );
  assert.match(
    launcher,
    /storage\.OrganizeEvidence\(systemId, QueryValue\(target, "path"\), QueryValue\(target, "folder"\), String\.Equals\(OptionalQueryValue\(target, "fullRescan"\), "1", StringComparison\.Ordinal\)\);/
  );
  assert.match(
    launcher,
    /storage\.NormalizeEvidenceFilename\(systemId, QueryValue\(target, "path"\), QueryValue\(target, "filename"\), String\.Equals\(OptionalQueryValue\(target, "fullRescan"\), "1", StringComparison\.Ordinal\)\);/
  );
  assert.match(batches, /BatchText\(item, "folder"\), BatchFlag\(item, "fullRescanRun"\)/);
  assert.match(batches, /BatchText\(item, "filename"\), BatchFlag\(item, "fullRescanRun"\)/);
  // The launcher queues the move inside a run too (PR 9e): the flag never chooses the route's own branch.
  assert.match(storage, /waitingMove = QueueCommittedOrganize\(systemId, relative, folder, fullRescanRun\);/);
  assert.match(storage, /waitingMove = QueueCommittedRename\(systemId, relative, filename, fullRescanRun\);/);
  assert.doesNotMatch(storage, /fullRescanRun \? null/);
});

const page = read('../app/page.tsx'),
  renamer = read('../app/components/DocumentRenamerModal.tsx'),
  queuedRenames = read('../app/application/queued-renames.ts');

test('a queued organize or rename carries queued through to the audit line', () => {
  const organize = decodePathMutationResponse('organized', 'Evidence organization');
  assert.equal(organize({organized: 'Organizations/GOV/GOV SAAR/x.pdf.zip', queued: true}).queued, true);
  assert.equal(organize({organized: 'Organizations/GOV/GOV SAAR/x.pdf.zip'}).queued, undefined);
  assert.equal(atCommitSuffix({queued: true}), ' (queued for the system folder at Commit)');
  assert.equal(atCommitSuffix({queued: false}), '');
  assert.equal(atCommitSuffix({}), '');
  assert.equal((evidence.match(/queued:result\.queued,cancelled:result\.cancelled,/g) ?? []).length, 2);
  assert.equal((evidence.match(/hashes:result\.sha256,/g) ?? []).length, 2, 'an organize gives its hashes too');
  assert.match(
    evidence,
    /collisionPath:value\.collision\?value\.existing:undefined,queued:value\.queued,cancelled:value\.cancelled,hashes:value\.sha256,/
  );
  assert.equal(
    (
      evidence.match(/existing:value\.existing,queued:value\.queued===true,cancelled:value\.cancelled===true[,}]/g) ??
      []
    ).length,
    2
  );
  for (const line of [
    'CLEARREWORKMARKER:${previousPath}renamedto${result.path}${atCommitSuffix(result)}after',
    'NORMALIZEEVIDENCEFILENAME:${previousPath}renamedto${result.path}${atCommitSuffix(result)};',
    '${source}movedto${result.path}${atCommitSuffix(result)};documenttype',
    'NORMALIZENEW-USERSAAR:${previousPath}renamedto${result.path}${atCommitSuffix(result)};',
    'SYNCDOCUMENTRENAMER:${previousPath}renamedto${result.path}${atCommitSuffix(result)};'
  ])
    assert.ok(page.replace(/\s+/g, '').includes(line), line);
  assert.ok(
    renamer
      .replace(/\s+/g, '')
      .includes('RENAMEPDFWITHOUTCONTENTCHANGE:${item.path}renamedto${result.path}${atCommitSuffix(result)};')
  );
  assert.ok(
    queuedRenames
      .replace(/\s+/g, '')
      .includes(
        'RENAMEPDFWITHOUTCONTENTCHANGE:${move.from}renamedto${move.to}${atCommitSuffix({queued:true,cancelled:move.cancelled})};'
      )
  );
});

test('a queued audit line claims no SHA-256 check before Commit makes it', () => {
  assert.equal(atCommitCheck({queued: false}, 'SHA-256 verified'), 'SHA-256 verified');
  assert.equal(atCommitCheck({}, 'SHA-256 verified'), 'SHA-256 verified');
  assert.equal(atCommitCheck({queued: true}, 'SHA-256 verified'), 'SHA-256 checked at Commit');
  assert.equal(
    atCommitCheck(
      {queued: true},
      'strict filename gate and SHA-256 verification passed',
      'strict filename gate passed; SHA-256 checked at Commit'
    ),
    'strict filename gate passed; SHA-256 checked at Commit'
  );
  const flatPage = page.replace(/\s+/g, ''),
    flatRenamer = renamer.replace(/\s+/g, '');
  assert.ok(flatRenamer.includes("${atCommitSuffix(result)};${atCommitCheck(result,'SHA-256verified')}`"));
  assert.ok(flatPage.includes("daterulespassed;${atCommitCheck(result,'SHA-256verified')}`"));
  assert.ok(
    flatPage.includes(
      "documenttype${entry.kind};${atCommitCheck(result,'strictfilenamegateandSHA-256verificationpassed','strictfilenamegatepassed;SHA-256checkedatCommit')}`"
    )
  );
  // No line with the at-Commit suffix still claims a check outright.
  for (const source of [flatPage, flatRenamer])
    assert.doesNotMatch(source, /atCommitSuffix\(result\)\}[^`]*(SHA-256verified|verificationpassed)[^`']*`/);
});

test('the Document Renamer points the records at a recorded PDF whose rename waits for Commit', () => {
  const users = [
      {
        id: 'u1',
        artifacts: [
          {kind: 'SAAR', path: 'Organizations/GOV/GOV SAAR/doe saar.pdf.zip', filename: 'doe saar.pdf.zip'},
          {kind: 'SAAR', path: 'Organizations/GOV/GOV SAAR/other.pdf.zip', filename: 'other.pdf.zip'}
        ]
      }
    ],
    next = retargetArtifactPaths(users, [
      {from: 'Organizations/GOV/GOV SAAR/doe saar.pdf.zip', to: 'Organizations/GOV/GOV SAAR/Doe_SAAR_01JAN2026.pdf.zip'}
    ]);
  assert.deepEqual(
    next[0]?.artifacts.map(artifact => [artifact.path, artifact.filename]),
    [
      ['Organizations/GOV/GOV SAAR/Doe_SAAR_01JAN2026.pdf.zip', 'Doe_SAAR_01JAN2026.pdf.zip'],
      ['Organizations/GOV/GOV SAAR/other.pdf.zip', 'other.pdf.zip']
    ]
  );
  assert.equal(retargetArtifactPaths(users, []), users);
  assert.match(
    renamer,
    /if\(result\.queued\)queuedMoves\.push\(\{from:item\.path,to:result\.path,cancelled:result\.cancelled,unrecorded:result\.unrecorded,hashes:result\.hashes,item,ref:result\.ref\}\);/
  );
  assert.match(renamer, /const settled=await settleQueuedRenames\(queuedMoves,onRenamesQueued,/);
  assert.match(
    page,
    /onRenamesQueued=\{async moves=>\{const\{named,users:next\}=retargetQueuedRenames\(latestUsers\.current,effectiveSelected,moves\);if\(next!==latestUsers\.current\)\{await writeSystemManifest\(recoveryRoot,effectiveSelected,systems,next\);latestUsers\.current=next;setUsers\(next\)\}return named\}\}/
  );
});

test("a queued rename in one system leaves another system's record at the same relative path untouched", () => {
  const path = 'Organizations/GOV/GOV DoD Cyber Cert/Sample_Person_(GOV)_DoD_Cyber_Cert_04JAN2026.pdf.zip',
    renamed = 'Organizations/GOV/GOV DoD Cyber Cert/Sample_Person_(GOV)_DoD_Cyber_Cert_05JAN2026.pdf.zip',
    record = (id: string, systemId: string) => ({
      id,
      systemId,
      artifacts: [{kind: 'cyber', path, filename: path.split('/').pop() ?? path}]
    }),
    users = [record('a1', 'system-a'), record('b1', 'system-b')],
    rename = (own: typeof users) => retargetArtifactPaths(own, [{from: path, to: renamed}]),
    next = retargetInSystem(users, 'system-a', rename);
  assert.equal(next.length, 2);
  assert.equal(next[0]?.artifacts[0]?.path, renamed);
  assert.equal(next[1], users[1]);
  // Nothing of the selected system matched: the same array comes back, so the page saves nothing.
  assert.equal(retargetInSystem(users, 'system-c', rename), users);
});

// A waiting move undone (renamed or organized back to the path the file never left on the system folder) and a repeat
// of a waiting move change only the local records: the launcher answers queued, and cancelled for the undo.
test('a cancelled waiting move is decoded and its audit wording claims no move and no SHA-256 check', () => {
  const rename = decodePathMutationResponse('renamed', 'Evidence filename normalization');
  assert.deepEqual(rename({renamed: 'Organizations/GOV/GOV SAAR/a.pdf', cancelled: true, queued: true}), {
    path: 'Organizations/GOV/GOV SAAR/a.pdf',
    collision: undefined,
    existing: undefined,
    missing: undefined,
    queued: true,
    cancelled: true,
    unrecorded: undefined,
    sha256: undefined
  });
  assert.equal(
    atCommitSuffix({queued: true, cancelled: true}),
    ' (waiting move cancelled; the system folder still holds the file there)'
  );
  assert.equal(atCommitCheck({queued: true, cancelled: true}, 'SHA-256 verified'), 'no SHA-256 check needed');
  assert.equal(
    atCommitCheck({cancelled: true}, 'strict filename gate and SHA-256 verification passed', 'x'),
    'no SHA-256 check needed'
  );
  const line = queuedRenameAudit({from: 'G/b.pdf', to: 'G/a.pdf', cancelled: true});
  assert.doesNotMatch(line, /verified|checked at Commit/);
  assert.equal(
    queuedRenameAudit({from: 'G/a.pdf', to: 'G/b.pdf'}),
    'RENAME PDF WITHOUT CONTENT CHANGE: G/a.pdf renamed to G/b.pdf (queued for the system folder at Commit); SHA-256 checked at Commit'
  );
});

// Commit applies the rename of a PDF no record was known to name (unrecorded) without a record, so it is kept. Undoing
// it would turn the operator's rename back for no reason.
test('the Document Renamer keeps the queued rename of a PDF no record names', async () => {
  const loose = {from: 'G/loose.pdf', to: 'G/loose2.pdf', unrecorded: true},
    undone: string[] = [],
    undo = async (move: {to: string}) => {
      undone.push(move.to);
    },
    settled = await settleQueuedRenames([loose], async () => [], undo);
  assert.deepEqual(settled.kept, [loose]);
  assert.deepEqual(settled.dropped, []);
  assert.deepEqual(undone, []);
  // With the records not saved, nothing is known to be kept: it is undone like the others.
  const failed = await settleQueuedRenames(
    [loose],
    async () => {
      throw new Error('lease lost');
    },
    undo
  );
  assert.equal(failed.kept.length, 0);
  assert.deepEqual(undone, ['G/loose2.pdf']);
  // It could not be undone either: Commit applies it, so no line or message says the PDF keeps its old name.
  const waits = await settleQueuedRenames(
    [loose],
    async () => {
      throw new Error('lease lost');
    },
    async () => {
      throw new Error('timed out');
    }
  );
  assert.match(
    waits.dropped[0]!.audit,
    /left the rename of G\/loose\.pdf waiting for Commit\..*could not be undone \(timed out\), so Commit Session will rename the PDF to G\/loose2\.pdf/
  );
  assert.match(waits.dropped[0]!.message, /^Still waiting for Commit: /);
  for (const text of [waits.dropped[0]!.audit, waits.dropped[0]!.message])
    assert.doesNotMatch(text, /did not rename|Not renamed|under its old name/);
});

// A queued rename the records cannot follow and that needs one is of a PDF the working records dropped since the last
// Commit: Commit would leave it for review.
test('the Document Renamer keeps only queued renames the records follow, and undoes the rest', async () => {
  // The working records dropped G/loose.pdf: no artifact names it, though the last committed records still do.
  const users = [{id: 'u1', systemId: 's1', artifacts: [{kind: 'cyber', path: 'G/rec.pdf', filename: 'rec.pdf'}]}],
    moves = [
      {from: 'G/rec.pdf', to: 'G/rec2.pdf'},
      {from: 'G/loose.pdf', to: 'G/loose2.pdf'}
    ],
    retargeted = retargetQueuedRenames(users, 's1', moves);
  assert.deepEqual(retargeted.named, [moves[0]]);
  assert.equal(retargeted.users[0]?.artifacts[0]?.path, 'G/rec2.pdf');
  assert.equal(retargetQueuedRenames(users, 's1', [moves[1]!]).users, users);
  // Retargeting stays in the selected system: a file only another system names is not recorded here.
  const withOther = [
      ...users,
      {id: 'u2', systemId: 's2', artifacts: [{kind: 'cyber', path: 'G/loose.pdf', filename: 'loose.pdf'}]}
    ],
    isolated = retargetQueuedRenames(withOther, 's1', moves);
  assert.deepEqual(isolated.named, [moves[0]]);
  assert.equal(isolated.users[1], withOther[1]);
  // Asked again while the rename waits (the listing still shows the old name): the records already follow it, so it is
  // kept, never undone, and nothing needs saving.
  const again = retargetQueuedRenames(users, 's1', [{from: 'G/old.pdf', to: 'G/rec.pdf'}]);
  assert.deepEqual(again.named, [{from: 'G/old.pdf', to: 'G/rec.pdf'}]);
  assert.equal(again.users, users);

  const undone: string[] = [],
    settled = await settleQueuedRenames(
      [...moves, {from: 'G/q.pdf', to: 'G/p.pdf', cancelled: true}],
      async sent => retargetQueuedRenames(users, 's1', sent).named,
      async move => {
        undone.push(move.to);
      }
    );
  assert.deepEqual(
    settled.kept.map(move => move.to),
    ['G/rec2.pdf', 'G/p.pdf']
  );
  assert.deepEqual(undone, ['G/loose2.pdf']);
  assert.equal(settled.dropped.length, 1);
  assert.match(settled.dropped[0]!.audit, /^ERROR: Document Renamer did not rename G\/loose\.pdf\./);
  assert.match(
    settled.dropped[0]!.audit,
    /the current records do not name this PDF, so Commit Session could not apply the rename; the PDF keeps its name/
  );
  assert.doesNotMatch(settled.dropped[0]!.audit, /no record names/);
  assert.doesNotMatch(settled.dropped[0]!.audit, /renamed to/);

  // The records could not be saved: every queued rename, a cancel too, is undone and reported, none is kept.
  const failed = await settleQueuedRenames(
    [...moves, {from: 'G/q.pdf', to: 'G/p.pdf', cancelled: true}],
    async () => {
      throw new Error('lease lost');
    },
    async move => {
      if (move.to === 'G/loose2.pdf') throw new Error('locked');
    }
  );
  assert.equal(failed.kept.length, 0);
  assert.equal(failed.dropped.length, 3);
  assert.equal(failed.recordsError, 'lease lost');
  assert.match(
    failed.dropped[0]!.message,
    /records could not be pointed at the new name \(lease lost\).*keeps its name/
  );
  assert.match(
    failed.dropped[1]!.message,
    /could not be undone \(locked\), so Commit Session leaves the PDF under its old name/
  );
  assert.deepEqual(
    await settleQueuedRenames(
      [],
      async () => [],
      async () => undefined
    ),
    {kept: [], dropped: []}
  );
});

test("the Document Renamer's message counts a dropped rename as unchanged and names a cancel truthfully", () => {
  assert.equal(
    renamerSelectedDetail({renamed: 3, queued: 1, cancelled: 1, failures: 2}),
    '3 selected PDFs were renamed (1 SHA-256 verified; 1 on the system folder at Commit, which checks the SHA-256; 1 back to the name the system folder still holds, so nothing moves at Commit); 2 remained unchanged for review.'
  );
  assert.equal(
    renamerSelectedDetail({renamed: 1, queued: 0, cancelled: 0, failures: 0}),
    '1 selected PDF was renamed (1 SHA-256 verified).'
  );
  assert.equal(
    renamerSelectedDetail({renamed: 0, queued: 0, cancelled: 0, failures: 1}),
    '0 selected PDFs were renamed; 1 remained unchanged for review.'
  );
  // The queued rename's line waits for the records; a dropped rename leaves the renamed count and the success list.
  assert.match(
    renamer,
    /for\(const\{move,audit,message\} of settled\.dropped\)\{failures\+\+;completed\.delete\(move\.item\.id\);patches\.set\(move\.item\.id,\{error:message,selected:false\}\);auditActions\.push\(audit\)\}/
  );
  assert.match(renamer, /detail=renamerSelectedDetail\(result\)/);
  assert.match(renamer, /auditActions\.push\(\.\.\.settled\.kept\.map\(queuedRenameAudit\)\)/);
});
