import test from 'node:test';
import assert from 'node:assert/strict';
import {portableRelabelAction} from '../app/portable-request-utils.ts';
import {readSource} from './support/read-source.ts';

// Local-first PR 8d: the relabel of a committed file (relabel-user, restore-saar, a daily-Sync matched user) is queued
// by the launcher and applied at Commit. Inside a Full Rescan run the relabel still moves at once, so the page marks it.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
const evidence = read('../app/evidence-storage.ts'),
  launcher = read('../portable-launcher/Program.cs'),
  storage = read('../portable-launcher/PortableStorage.cs');

test('the relabel request marks a Full Rescan run only inside one and always carries the recorded hash field', () => {
  const plain = new URLSearchParams(
    portableRelabelAction('Organizations/GOV/a.pdf.zip', 'GOV', 'SAAR', 'b.pdf.zip', '').split('?')[1]
  );
  assert.equal(plain.get('path'), 'Organizations/GOV/a.pdf.zip');
  assert.equal(plain.get('organization'), 'GOV');
  assert.equal(plain.get('kind'), 'SAAR');
  assert.equal(plain.get('filename'), 'b.pdf.zip');
  assert.equal(plain.get('sha256'), '');
  assert.equal(plain.get('fullRescan'), null);
  const hash = 'a'.repeat(64),
    full = new URLSearchParams(
      portableRelabelAction('Organizations/GOV/a b.pdf.zip', 'GOV', 'SAAR', 'c&d.pdf.zip', hash, true).split('?')[1]
    );
  assert.equal(full.get('path'), 'Organizations/GOV/a b.pdf.zip');
  assert.equal(full.get('filename'), 'c&d.pdf.zip');
  assert.equal(full.get('sha256'), hash);
  assert.equal(full.get('fullRescan'), '1');
});

test('every relabel caller goes through the one request, with the Full Rescan run flag', () => {
  assert.match(
    evidence,
    /portableRelabelAction\(sourcePath,targetUser\.organization,kind,targetFilename,expectedSha256,fullRescanRunOpen\)/
  );
  assert.doesNotMatch(evidence, /`relabel-user-evidence\?/);
  // relabel-user and matched users send the recorded hash; restore-saar sends none and the launcher finds it.
  assert.match(
    evidence,
    /relocateUserEvidenceFile\(root,located\.path,located\.ref,next,artifact\.kind,filename,artifact\.sha256,queued,answers\)/
  );
  assert.match(
    evidence,
    /relocateUserEvidenceFile\(root,located\.path,located\.ref,user,'SAAR',target,'',undefined,answers\)/
  );
  assert.match(
    launcher,
    /QueryValue\(target, "filename"\), OptionalQueryValue\(target, "sha256"\), String\.Equals\(OptionalQueryValue\(target, "fullRescan"\), "1", StringComparison\.Ordinal\), String\.Equals\(OptionalQueryValue\(target, "unrecorded"\), "1", StringComparison\.Ordinal\)\);/
  );
  assert.match(
    storage,
    /chained = QueueCommittedRelabel\(systemId, relative, organization, kind, filename, expectedSha256, fullRescanRun\);/
  );
});
