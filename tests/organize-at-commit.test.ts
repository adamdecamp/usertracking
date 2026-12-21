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
import {readSource} from './support/read-source.ts';

// Local-first PR 8e: organize and normalize (rename, clear the REWORK marker) of a committed file are queued by the
// launcher and applied at Commit. Inside a Full Rescan run they still move at once, so the page marks every request.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
const evidence = read('../app/evidence-storage.ts'),
  launcher = read('../portable-launcher/Program.cs'),
  batches = read('../portable-launcher/PortableBatchMoves.cs'),
  storage = read('../portable-launcher/PortableStorage.cs');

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
  assert.match(storage, /waitingMove = fullRescanRun \? null : QueueCommittedOrganize\(systemId, relative, folder\);/);
  assert.match(storage, /waitingMove = fullRescanRun \? null : QueueCommittedRename\(systemId, relative, filename\);/);
});

const page = read('../app/page.tsx'),
  renamer = read('../app/components/DocumentRenamerModal.tsx');

test('a queued organize or rename carries queued through to the audit line', () => {
  const organize = decodePathMutationResponse('organized', 'Evidence organization');
  assert.equal(organize({organized: 'Organizations/GOV/GOV SAAR/x.pdf.zip', queued: true}).queued, true);
  assert.equal(organize({organized: 'Organizations/GOV/GOV SAAR/x.pdf.zip'}).queued, undefined);
  assert.equal(atCommitSuffix(true), ' (system folder at Commit)');
  assert.equal(atCommitSuffix(false), '');
  assert.equal(atCommitSuffix(undefined), '');
  assert.equal((evidence.match(/queued:result\.queued,/g) ?? []).length, 2);
  assert.match(evidence, /collisionPath:value\.collision\?value\.existing:undefined,queued:value\.queued,/);
  assert.equal((evidence.match(/existing:value\.existing,queued:value\.queued===true\}/g) ?? []).length, 2);
  for (const line of [
    'CLEARREWORKMARKER:${previousPath}renamedto${result.path}${atCommitSuffix(result.queued)}after',
    'NORMALIZEEVIDENCEFILENAME:${previousPath}renamedto${result.path}${atCommitSuffix(result.queued)};',
    '${source}movedto${result.path}${atCommitSuffix(result.queued)};documenttype',
    'NORMALIZENEW-USERSAAR:${previousPath}renamedto${result.path}${atCommitSuffix(result.queued)};',
    'SYNCDOCUMENTRENAMER:${previousPath}renamedto${result.path}${atCommitSuffix(result.queued)};'
  ])
    assert.ok(page.replace(/\s+/g, '').includes(line), line);
  assert.ok(
    renamer
      .replace(/\s+/g, '')
      .includes('RENAMEPDFWITHOUTCONTENTCHANGE:${item.path}renamedto${result.path}${atCommitSuffix(result.queued)};')
  );
});

test('a queued audit line claims no SHA-256 check before Commit makes it', () => {
  assert.equal(atCommitCheck(false, 'SHA-256 verified'), 'SHA-256 verified');
  assert.equal(atCommitCheck(undefined, 'SHA-256 verified'), 'SHA-256 verified');
  assert.equal(atCommitCheck(true, 'SHA-256 verified'), 'SHA-256 checked at Commit');
  assert.equal(
    atCommitCheck(
      true,
      'strict filename gate and SHA-256 verification passed',
      'strict filename gate passed; SHA-256 checked at Commit'
    ),
    'strict filename gate passed; SHA-256 checked at Commit'
  );
  const flatPage = page.replace(/\s+/g, ''),
    flatRenamer = renamer.replace(/\s+/g, '');
  assert.ok(
    flatRenamer.includes("${atCommitSuffix(result.queued)};${atCommitCheck(result.queued,'SHA-256verified')}`")
  );
  assert.ok(flatPage.includes("daterulespassed;${atCommitCheck(result.queued,'SHA-256verified')}`"));
  assert.ok(
    flatPage.includes(
      "documenttype${entry.kind};${atCommitCheck(result.queued,'strictfilenamegateandSHA-256verificationpassed','strictfilenamegatepassed;SHA-256checkedatCommit')}`"
    )
  );
  // No line with the at-Commit suffix still claims a check outright.
  for (const source of [flatPage, flatRenamer])
    assert.doesNotMatch(source, /atCommitSuffix\(result\.queued\)\}[^`]*(SHA-256verified|verificationpassed)[^`']*`/);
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
  assert.match(renamer, /if\(result\.queued\)queuedMoves\.push\(\{from:item\.path,to:result\.path\}\);/);
  assert.match(renamer, /if\(queuedMoves\.length\)try\{await onRenamesQueued\(queuedMoves\)\}/);
  assert.match(
    page,
    /onRenamesQueued=\{async moves=>\{const next=retargetInSystem\(latestUsers\.current,effectiveSelected,own=>retargetArtifactPaths\(own,moves\)\);if\(next===latestUsers\.current\)return;await writeSystemManifest\(recoveryRoot,effectiveSelected,systems,next\);latestUsers\.current=next;setUsers\(next\)\}\}/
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
