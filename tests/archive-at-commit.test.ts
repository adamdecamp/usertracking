import test from 'node:test';
import assert from 'node:assert/strict';
import {portableArchiveAction} from '../app/portable-request-utils.ts';
import {archiveBatchPath, cleanUpArchiveRequest, decodeArchiveResult} from '../app/evidence-storage-helpers.ts';
import type {ArchiveCandidate} from '../app/tracker-workflow-types.ts';
import {readSource} from './support/read-source.ts';

// Local-first PR 8c: an archive of a committed file is queued by the launcher and applied at Commit. The page sends the
// recorded hash so the launcher need not read the file from the system folder, and marks a Full Rescan run, whose
// moves of recorded files the launcher holds while the run's review is open (PR 9e).

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
const page = read('../app/page.tsx'),
  evidence = read('../app/evidence-storage.ts'),
  preparation = read('../app/application/commit-preparation.ts'),
  storage = read('../portable-launcher/PortableStorage.cs'),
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
  assert.equal(full.get('dropFromRecords'), null);
  const dropped = new URLSearchParams(
    portableArchiveAction('Organizations/GOV/a.pdf.zip', undefined, false, hash, false, true).split('?')[1]
  );
  assert.equal(dropped.get('dropFromRecords'), '1');
});

test('the archive of a flattened SAAR gives the hash of the ZIP, compressed just before or found as one', () => {
  // Another file with a recorded name waits in the local copy after the compression, and the launcher refuses its archive
  // without the hash (PortableRecordedNames.cs).
  const step = evidence.slice(
      evidence.indexOf('export async function archiveFlattenedSaars('),
      evidence.indexOf('export async function storeComplianceReport(')
    ),
    compressed = step.indexOf('compressLooseEvidence('),
    hashed = step.indexOf('sha256=isPortableRoot(root)?await hashEvidenceContainer(ref,filename,signal):undefined,'),
    archived = step.indexOf('archiveEvidenceResult(root,');
  assert.ok(compressed > 0 && hashed > compressed && archived > hashed);
  assert.match(step.slice(archived), /kind:'SAAR',filename,path,currentFilename:'',sha256,dropFromRecords:true,ref\}/);
});

test('every archive caller sends the recorded hash it has', () => {
  // The single route, the batch, archive-user (archiveArtifactsBatch), the queued moves' single archive
  // (commit-preparation.ts) and archive-deleted-user.
  assert.match(
    evidence,
    /portableArchiveAction\(candidate\.path,candidate\.archiveFilename,allowReworkSource,candidate\.sha256,fullRescanRunOpen,candidate\.dropFromRecords\)/
  );
  assert.match(
    evidence,
    /\.\.\.\(candidate\.sha256\?\{sha256:candidate\.sha256\}:\{\}\),\.\.\.\(fullRescanRunOpen\?\{fullRescanRun:true\}:\{\}\),\.\.\.\(candidate\.dropFromRecords\?\{dropFromRecords:true\}:\{\}\)/
  );
  assert.match(evidence, /currentFilename:artifact\.filename,sha256:artifact\.sha256,ref:item\.value\.ref/);
  assert.match(preparation, /currentFilename:artifact\.filename,sha256:artifact\.sha256,ref:located\.ref/);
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
  // Inside a run the archive is queued as outside one, and the flag goes along for the hold.
  assert.match(
    storage,
    /waitingMove = QueueCommittedArchive\(systemId, relative, requestedFilename, allowReworkSource, sha256, dropFromRecords, fullRescanRun\);/
  );
});

test('the archive of a flattened SAAR says that it waits for Commit', () => {
  assert.match(evidence, /FLATTENED SAAR ARCHIVE: [^`]*\$\{archived\}\$\{atCommitSuffix\(\{queued\}\)\}`/);
  assert.match(page, /permanent organization SAAR Archive\$\{atCommitSuffix\(item\)\}\.`/);
});

test('a Full Rescan run is open for its scan and for its Clean Up and Apply, and closed afterwards', () => {
  // The run opens once the saved review is cleared and the queue of record changes is recorded, which is no move of the
  // run (local-first PR 9f), and before its first read of the records.
  assert.match(
    page,
    /try\{finishLauncherOperation=await startLauncherProtectedOperation\(\);if\(forceFull\)await requireChecksForFullRescan\(h,sessionId\);const uncleared=await rememberSyncReview\(systemId,null\);/
  );
  assert.match(
    page,
    /if\(kept\)notify\(kept,'warning'\);?\}setFullRescanRun\(forceFull\);const shared=await readManifest\(h,controller\.signal,true\);/
  );
  assert.equal(page.split('setFullRescanRun(forceFull)').length - 1, 1);
  assert.match(
    page,
    /try\{setFullRescanRun\(pendingSync\.fullRescan\);finishLauncherOperation=await startLauncherProtectedOperation\(\);const recorded=/
  );
  assert.equal((page.match(/syncInProgress\.current=false;setFullRescanRun\(false\);/g) ?? []).length, 2);
});

test('the audit lines say which archives wait for Commit, from the launcher results', () => {
  assert.deepEqual(decodeArchiveResult({archived: 'Organizations/GOV/GOV Archive/a.pdf.zip', queued: true}), {
    path: 'Organizations/GOV/GOV Archive/a.pdf.zip',
    queued: true
  });
  assert.equal(decodeArchiveResult({archived: 'GOV/GOV Archive/b.pdf.zip'}).queued, false);
  const queued = new Set<string>(),
    read = archiveBatchPath(queued);
  assert.equal(
    read({archived: 'Organizations/GOV/GOV Archive/a.pdf.zip', queued: true}),
    'Organizations/GOV/GOV Archive/a.pdf.zip'
  );
  assert.equal(read({archived: 'GOV/GOV Archive/b.pdf.zip'}), 'GOV/GOV Archive/b.pdf.zip');
  assert.deepEqual([...queued], ['Organizations/GOV/GOV Archive/a.pdf.zip']);
  assert.match(
    page,
    /to organization Archive folders\$\{queuedArchives\.size\?` \(\$\{queuedArchives\.size\} committed file\$\{queuedArchives\.size===1\?'':'s'\} on the system folder at Commit\)`:''\};/
  );
  assert.match(
    page,
    /other copy archived to \$\{result\.archived\}\$\{result\.archivedAtCommit\?' \(system folder at Commit\)':''\};/
  );
  assert.match(
    evidence,
    /\{path:archived,queued:archivedAtCommit\}=await archiveEvidenceResult\(root,archiveCandidate,undefined,true\)/
  );
});

test('archives whose file leaves the records say so, so Commit applies them', () => {
  const base: ArchiveCandidate = {
    id: 'a',
    userId: 'user-1',
    kind: 'SAAR',
    filename: 'Sample_Old_(GOV)_SAAR_GEN_02JAN2025.pdf.zip',
    path: 'Organizations/GOV/GOV SAAR/Sample_Old_(GOV)_SAAR_GEN_02JAN2025.pdf.zip',
    currentFilename: 'Sample_New_(GOV)_SAAR_GEN_02JAN2026.pdf.zip',
    ref: {kind: 'portable', systemId: 'system-1', path: 'x', name: 'x'}
  };
  assert.equal(cleanUpArchiveRequest(base).dropFromRecords, true, 'a superseded file Apply drops');
  assert.equal(cleanUpArchiveRequest({...base, currentFilename: base.filename}).dropFromRecords, false);
  assert.equal(cleanUpArchiveRequest({...base, userId: ''}).dropFromRecords, false, 'an unmatched file');
  // A collision, whichever file is kept: Apply records the kept one, and never the archive name of the other.
  assert.match(evidence, /dropFromRecords:true,ref:loser\.ref\}/);
  assert.match(
    launcher,
    /String\.Equals\(OptionalQueryValue\(target, "dropFromRecords"\), "1", StringComparison\.Ordinal\)/
  );
  assert.match(batches, /item\.TryGetValue\("dropFromRecords", out drop\) && drop is bool && \(bool\)drop/);
});
