import test from 'node:test';
import assert from 'node:assert/strict';
import {portableNormalizeAction, portableOrganizeAction} from '../app/portable-request-utils.ts';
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
