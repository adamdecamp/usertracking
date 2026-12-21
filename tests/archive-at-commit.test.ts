import test from 'node:test';
import assert from 'node:assert/strict';
import {portableArchiveAction} from '../app/portable-request-utils.ts';
import {readSource} from './support/read-source.ts';

// Local-first PR 8c: an archive of a committed file is queued by the launcher and applied at Commit. The page sends the
// recorded hash so the launcher need not read the file from the system folder, and marks a Full Rescan run, inside
// which archives still move at once.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
const page = read('../app/page.tsx'),
  evidence = read('../app/evidence-storage.ts'),
  launcher = read('../portable-launcher/Program.cs'),
  batches = read('../portable-launcher/PortableBatchMoves.cs');

test('the archive request carries the recorded hash and the Full Rescan run only when they apply', () => {
  const plain = new URLSearchParams(portableArchiveAction('Organizations/GOV/a.pdf.zip').split('?')[1]);
  assert.equal(plain.get('sha256'), null);
  assert.equal(plain.get('fullRescan'), null);
  const hash = 'a'.repeat(64),
    queued = new URLSearchParams(
      portableArchiveAction('Organizations/GOV/a.pdf.zip', undefined, false, hash).split('?')[1]
    );
  assert.equal(queued.get('sha256'), hash);
  assert.equal(queued.get('fullRescan'), null);
  const full = new URLSearchParams(
    portableArchiveAction('Organizations/GOV/a.pdf.zip', 'b.pdf.zip', true, undefined, true).split('?')[1]
  );
  assert.equal(full.get('fullRescan'), '1');
  assert.equal(full.get('rework'), '1');
  assert.equal(full.get('filename'), 'b.pdf.zip');
  assert.equal(full.get('sha256'), null);
});

test('every archive caller sends the recorded hash it has', () => {
  // The single route, the batch, archive-user (archiveArtifactsBatch), the page's single archive and
  // archive-deleted-user.
  assert.match(
    evidence,
    /portableArchiveAction\(candidate\.path,candidate\.archiveFilename,allowReworkSource,candidate\.sha256,fullRescanRunOpen\)/
  );
  assert.match(
    evidence,
    /\.\.\.\(candidate\.sha256\?\{sha256:candidate\.sha256\}:\{\}\),\.\.\.\(fullRescanRunOpen\?\{fullRescanRun:true\}:\{\}\)/
  );
  assert.match(evidence, /currentFilename:artifact\.filename,sha256:artifact\.sha256,ref:item\.value\.ref/);
  assert.match(page, /currentFilename:artifact\.filename,sha256:artifact\.sha256,ref:located\.ref/);
  assert.match(evidence, /if\(artifact\.sha256\)recordedHashes\.set\(scanPathKey\(located\.path\),artifact\.sha256\);/);
  assert.match(evidence, /sha256:recordedHashes\.get\(scanPathKey\(item\.path\)\)/);
  assert.match(
    launcher,
    /OptionalQueryValue\(target, "sha256"\), String\.Equals\(OptionalQueryValue\(target, "fullRescan"\), "1", StringComparison\.Ordinal\)/
  );
  assert.match(batches, /item\.TryGetValue\("sha256", out sha256\) \? sha256 as string : null/);
  assert.match(
    batches,
    /item\.TryGetValue\("fullRescanRun", out fullRescan\) && fullRescan is bool && \(bool\)fullRescan/
  );
});

test('a Full Rescan run is open for its scan and for its Clean Up and Apply, and closed afterwards', () => {
  assert.match(
    page,
    /try\{setFullRescanRun\(forceFull\);finishLauncherOperation=await startLauncherProtectedOperation\(\);const prior=/
  );
  assert.match(
    page,
    /try\{setFullRescanRun\(pendingSync\.fullRescan\);finishLauncherOperation=await startLauncherProtectedOperation\(\);const matchedResult=/
  );
  assert.equal((page.match(/syncInProgress\.current=false;setFullRescanRun\(false\);/g) ?? []).length, 2);
  assert.match(
    page,
    /to organization Archive folders\$\{isPortableRoot\(pendingSync\.handle\)&&!pendingSync\.fullRescan\?' \(system folder at Commit\)':''\};/
  );
});
