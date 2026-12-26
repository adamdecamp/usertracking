import test from 'node:test';
import assert from 'node:assert/strict';
import {evidenceMoveOutcomes} from '../app/application/evidence-move-batch.ts';
import {queuedAtCommit, reworkHistory} from '../app/application/rework-queue.ts';
import {queuedReworkPaths, reworkBatchPath} from '../app/evidence-storage-helpers.ts';
import {RuntimeDecodeError} from '../app/infrastructure/runtime-decoders.ts';
import {readSource} from './support/read-source.ts';

// Local-first PR 9b: Rework of a PDF on the system folder is queued for Commit (PortableShareMovesRework.cs), so no text
// says the file was renamed there already.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');

test('the rework batch notes the PDFs whose new name waits for Commit', () => {
  const queued = new Set<string>(),
    outcomes = evidenceMoveOutcomes(
      [
        {ok: true, result: {reworked: 'Organizations/GOV/REWORK_a.pdf', extracted: false, queued: true}},
        {ok: true, result: {reworked: 'Organizations/GOV/REWORK_b.pdf', extracted: true}},
        {ok: true, result: {reworked: 'Organizations/GOV/REWORK_c.pdf', queued: true, cancelled: true}},
        {ok: false, error: 'Missing.'}
      ],
      4,
      reworkBatchPath(queued)
    );
  assert.deepEqual(
    outcomes.map(outcome => (outcome.ok ? outcome.value : '')),
    ['Organizations/GOV/REWORK_a.pdf', 'Organizations/GOV/REWORK_b.pdf', 'Organizations/GOV/REWORK_c.pdf', '']
  );
  // A cancelled move leaves the file at the REWORK name it already has on the system folder.
  assert.deepEqual([...queued], ['Organizations/GOV/REWORK_a.pdf']);
  assert.throws(() => reworkBatchPath(new Set())({}), RuntimeDecodeError);
});

test('a queued rework is noted by the path the file had, which its dropped record names', () => {
  const candidates = [{path: 'Organizations/GOV/a.pdf'}, {path: 'Organizations/GOV/b.pdf.zip'}, {path: 'c.pdf'}],
    waiting = new Set<string>(),
    outcomes = evidenceMoveOutcomes(
      [
        {ok: true, result: {reworked: 'Organizations/GOV/REWORK_a.pdf', queued: true}},
        {ok: true, result: {reworked: 'Organizations/GOV/REWORK_b.pdf', extracted: true}},
        {ok: false, error: 'Missing.'}
      ],
      3,
      reworkBatchPath(waiting)
    ),
    queued = queuedReworkPaths(candidates, outcomes, waiting);
  assert.deepEqual(queued, ['Organizations/GOV/a.pdf']);
  assert.match(
    reworkHistory(candidates.slice(0, 1), new Set(queued), path => path),
    /\(queued for the system folder at Commit\)\.$/
  );
  assert.match(
    read('../app/evidence-storage.ts'),
    /queuedReworkPaths\(candidates,outcomes,waiting\)\.forEach\(path=>queued\?\.add\(path\)\);return outcomes/
  );
});

test('the change history and the Apply line say which files are only queued', () => {
  const key = (path: string) => path.toUpperCase(),
    removed = [{path: 'Organizations/GOV/a.pdf'}, {path: 'Organizations/GOV/b.pdf.zip'}],
    text = 'after the source was marked REWORK, or extracted to a REWORK PDF, for correction';
  assert.equal(reworkHistory(removed, new Set(), key), `Removed 2 evidence associations ${text}.`);
  assert.equal(
    reworkHistory(removed, new Set(['ORGANIZATIONS/GOV/A.PDF']), key),
    `Removed 2 evidence associations ${text} (1 queued for the system folder at Commit).`
  );
  assert.equal(
    reworkHistory(removed.slice(0, 1), new Set(['ORGANIZATIONS/GOV/A.PDF']), key),
    `Removed 1 evidence association ${text} (queued for the system folder at Commit).`
  );
  assert.equal(queuedAtCommit(0, 3), '');
  const page = read('../app/page.tsx');
  assert.match(page, /description:reworkHistory\(removed,queuedReworkKeys,scanPathKey\)/);
  assert.match(
    page,
    /to REWORK filenames in their organization folders\$\{queuedAtCommit\(queuedRework\.size,reworked\.length\)\}, extracting/
  );
});

test('the Recovery Center names a rework left for review', () => {
  assert.match(read('../app/components/RecoveryPanel.tsx'), /rework:'Rework',/);
  assert.match(read('../portable-launcher/PortableShareMoves.cs'), /"restore-saar", "rework"/);
});
