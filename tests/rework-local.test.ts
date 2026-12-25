import test from 'node:test';
import assert from 'node:assert/strict';
import {portableReworkAction} from '../app/portable-request-utils.ts';
import {readSource} from './support/read-source.ts';

// Local-first PR 8f and 9b: Rework of a ZIP extracts its PDF in the local copy only, and that of a PDF on the system folder
// waits for Commit. Inside a Full Rescan run both still change the system folder at once, so the page marks every Rework
// request, single and batched.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
const evidence = read('../app/evidence-storage.ts'),
  launcher = read('../portable-launcher/Program.cs'),
  batches = read('../portable-launcher/PortableBatchMoves.cs'),
  storage = read('../portable-launcher/PortableStorage.cs'),
  rework = read('../portable-launcher/PortableReworkLocal.cs'),
  ledger = read('../portable-launcher/PortableShareMovesRework.cs');

test('the Rework request marks a Full Rescan run only inside one', () => {
  const plain = new URLSearchParams(portableReworkAction('Organizations/GOV/a b&c.zip').split('?')[1]);
  assert.ok(portableReworkAction('x.zip').startsWith('rework?'));
  assert.equal(plain.get('path'), 'Organizations/GOV/a b&c.zip');
  assert.equal(plain.get('fullRescan'), null);
  assert.equal(new URLSearchParams(portableReworkAction('x.zip', true).split('?')[1]).get('fullRescan'), '1');
});

test('every Rework caller sends the Full Rescan run flag, and the launcher honours it', () => {
  assert.match(evidence, /portableRequest\(root,portableReworkAction\(candidate\.path,fullRescanRunOpen\),/);
  assert.doesNotMatch(evidence, /`rework\?/);
  assert.match(
    evidence,
    /candidates\.map\(candidate=>\(\{action:'rework',path:candidate\.path,\.\.\.\(fullRescanRunOpen\?\{fullRescanRun:true\}:\{\}\)\}\)\)/
  );
  assert.match(
    launcher,
    /else if \(action == "rework" && parts\[0\] == "POST"\)\s+response = ReworkEvidenceRoute\(systemId, target\);/
  );
  assert.match(
    rework,
    /storage\.MoveEvidenceToRework\(systemId, QueryValue\(target, "path"\), String\.Equals\(OptionalQueryValue\(target, "fullRescan"\), "1", StringComparison\.Ordinal\)\);/
  );
  assert.match(
    batches,
    /if \(action == "rework"\)\s+return MoveEvidenceToRework\(systemId, path, BatchFlag\(item, "fullRescanRun"\)\);/
  );
  assert.match(
    storage,
    /string atCommit = fullRescanRun \? null : ReworkOutsideFullRescan\(systemId, relative\);\s*if \(atCommit != null\)\s+return atCommit;\s*RefuseWaitingShareMove\(systemId, relative\);/
  );
});

test('the launcher reworks a ZIP locally and queues a PDF, and never writes the system folder for either', () => {
  assert.match(ledger, /return zip \? ReworkZipLocally\([^)]*\) : QueueRework\([^)]*\);/);
  assert.match(ledger, /QueueHashedShareMove\(systemId, source, destination, "rework", null, sha256, false, stamp\);/);
  assert.doesNotMatch(ledger, /BeginTransaction|File\.Move|File\.Delete|File\.Copy|File\.Write|CreateDirectory/);
  // The extraction's destination is the local copy's organization folder; the system folder is only read.
  assert.match(rework, /string directory = LocalOrganizationFolder\(localRoot, source\);/);
  assert.match(
    read('../portable-launcher/PortableLongNames.cs'),
    /RecordedPathUnder\(localRoot, source\)\s*\?\? SafeRelativePath\(localRoot, [^;]+;\s*return OrganizationStorageLocation\(localRoot, path\)\.Item1;/
  );
  assert.match(rework, /bytes = ReadAllBytesWithRetry\(zip, EvidenceLimit\);/);
  // The PDF is named after the Document's current name (the entry's destination), not the local copy's filename.
  assert.match(
    rework,
    /ExtractReworkCopy\(localRoot, readPath, Path\.GetFileName\(source\), directory, LocalNamesHeld\(systemId, localRoot, null\)\);/
  );
  assert.doesNotMatch(rework, /QueueShareMove|ForgetLocalEvidence|File\.Move|File\.Delete|AtomicWrite/);
});
