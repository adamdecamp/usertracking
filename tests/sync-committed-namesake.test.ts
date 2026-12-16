import assert from 'node:assert/strict';
import test from 'node:test';
import {decodeSavedSyncReview, restoredSyncReview, savedSyncReview} from '../app/application/last-results.ts';
import {
  addSaarCandidate,
  committedNamesake,
  committedNamesakeFrom,
  committedNamesakeLabel,
  initiallyApprovedCandidateIds,
  preferCommittedNamesake
} from '../app/application/sync-changed-evidence.ts';
import type {PendingSync, SyncCandidate} from '../app/tracker-workflow-types.ts';
import {newestMatch} from '../app/user-status-utils.ts';
import {readSource} from './support/read-source.ts';

// Synthetic names only.
const pdf = 'Doe_Jane_(EXA)_DoD_Cyber_Cert_24AUG2026.pdf',
  zip = `${pdf}.zip`,
  kind = 'DoD Cyber Cert',
  now = new Date('2026-12-16T12:00:00Z'),
  page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8'),
  syncReview = readSource(new URL('../app/components/SyncReview.tsx', import.meta.url), 'utf8');

test('a re-sent PDF whose ZIP is already recorded is a committed namesake, by name only', () => {
  assert.equal(committedNamesake({filename: zip}, pdf), true);
  assert.equal(committedNamesake({filename: zip.toUpperCase()}, pdf.toLowerCase()), true, 'case is ignored');
  assert.equal(committedNamesake({filename: zip}, pdf.replace('Jane', 'John')), false, 'a different name');
  assert.equal(committedNamesake({filename: pdf}, pdf), false, 'a recorded .pdf is the Changed since recorded case');
  assert.equal(committedNamesake({filename: `${zip}.zip`}, zip), false, 'only a .pdf candidate');
  assert.equal(committedNamesake(undefined, pdf), false);
  assert.deepEqual(committedNamesakeFrom({filename: zip}, pdf), {recordedFilename: zip});
  assert.equal(committedNamesakeFrom({filename: pdf}, pdf), undefined);
  assert.equal(
    committedNamesakeLabel(zip),
    `A ZIP of a PDF with this name is already recorded: ${zip}. Open both files before you record it.`
  );
});

test('a recorded ZIP listed before its same-date PDF does not hide the PDF', () => {
  const nameOf = (item: {filename: string}) => item.filename,
    recordedFirst = [{filename: zip}, {filename: pdf}],
    pdfFirst = [{filename: pdf}, {filename: zip}],
    artifact = {filename: zip};
  // newestMatch keeps the first of equal dates, so the recorded ZIP wins when it is listed first.
  assert.equal(newestMatch(recordedFirst, kind, nameOf, now)?.filename, zip);
  for (const possible of [recordedFirst, pdfFirst]) {
    const match = preferCommittedNamesake(newestMatch(possible, kind, nameOf, now), possible, artifact, kind, nameOf);
    assert.equal(match?.filename, pdf);
  }
  const onlyZip = [{filename: zip}];
  assert.equal(
    preferCommittedNamesake(newestMatch(onlyZip, kind, nameOf, now), onlyZip, artifact, kind, nameOf)?.filename,
    zip,
    'with no PDF the recorded ZIP stays the match'
  );
  const newer = [{filename: zip}, {filename: pdf.replace('24AUG2026', '01DEC2026')}];
  assert.equal(
    preferCommittedNamesake(newestMatch(newer, kind, nameOf, now), newer, artifact, kind, nameOf)?.filename,
    newer[1]?.filename,
    'a newer file is untouched'
  );
});

const candidate = (id: string, extra: Partial<SyncCandidate> = {}): SyncCandidate => ({
  id,
  userId: 'u1',
  kind,
  filename: pdf,
  path: `Organizations/EXA/${kind}/${pdf}`,
  status: 'Current',
  organization: 'EXA',
  ...extra
});

test('the recorded ZIP is recognised as the match whatever its case', () => {
  const nameOf = (item: {filename: string}) => item.filename,
    possible = [{filename: zip.toUpperCase()}, {filename: pdf}];
  assert.equal(
    preferCommittedNamesake(newestMatch(possible, kind, nameOf, now), possible, {filename: zip}, kind, nameOf)
      ?.filename,
    pdf,
    'a recorded ZIP listed in a different case still yields to its PDF'
  );
  assert.equal(
    preferCommittedNamesake(possible[0], possible, {filename: zip.toLowerCase()}, kind, nameOf)?.filename,
    pdf,
    'the recorded filename case does not matter either'
  );
});

test('in the SAAR gate a re-sent PDF replaces the row of its recorded ZIP, and otherwise the first row wins', () => {
  const saar = 'Doe_Jane_(EXA)_GEN_SAAR_24AUG2026.pdf',
    row = (filename: string, extra: Partial<SyncCandidate> = {}) =>
      candidate('u1:SAAR', {kind: 'SAAR', filename, path: `Organizations/EXA/${filename}`, ...extra}),
    namesake = row(saar, {committedNamesake: {recordedFilename: `${saar}.zip`}}),
    zipFirst = [row(`${saar}.ZIP`)];
  addSaarCandidate(zipFirst, namesake);
  assert.deepEqual(zipFirst, [namesake], 'the PDF replaces the row for its recorded ZIP');
  const other = [row(saar.replace('24AUG2026', '01SEP2026'))];
  addSaarCandidate(other, namesake);
  assert.equal(other.length, 1);
  assert.equal(other[0]?.filename, saar.replace('24AUG2026', '01SEP2026'), 'a row for another file stays first');
  const plain = [row(`${saar}.zip`)];
  addSaarCandidate(plain, row(saar));
  assert.equal(plain[0]?.filename, `${saar}.zip`, 'an unflagged file never replaces a row');
  const empty: SyncCandidate[] = [];
  addSaarCandidate(empty, namesake);
  assert.deepEqual(empty, [namesake]);
});

test('a committed-namesake row starts unchecked and survives a saved review', () => {
  const rows = [candidate('normal'), candidate('namesake', {committedNamesake: {recordedFilename: zip}})];
  assert.deepEqual(initiallyApprovedCandidateIds(rows, new Set()), ['normal']);
  const root = {kind: 'portable' as const, systemId: 'storage-1', name: 'Mapped'},
    row = rows[1] ?? candidate('missing'),
    review: PendingSync = {
      baseSaveGeneration: 1,
      systemId: 'sys-1',
      handle: root,
      mode: 'daily',
      fullRescan: true,
      syncRunIds: ['11111111-1111-1111-1111-111111111111'],
      scanned: 1,
      unchanged: 0,
      validated: 1,
      ignored: 0,
      scanDurationMs: 10,
      systems: [{id: 'sys-1', name: 'Synthetic System', type: 'Synthetic', organization: 'EXA', archived: false}],
      users: [],
      evidence: [
        {
          id: row.path,
          path: row.path,
          filename: pdf,
          ref: {kind: 'portable', systemId: 'storage-1', path: row.path, name: pdf}
        }
      ],
      externalSharedAdditions: [],
      candidates: [row],
      archiveCandidates: [],
      zipCandidates: [],
      reworkCandidates: [],
      collisionCandidates: [],
      newUsers: [],
      disabledStatusUpdates: [],
      reactivationCandidates: [],
      unmatched: [],
      rejected: [],
      contentDuplicates: [],
      identityConflicts: []
    },
    wire: unknown = JSON.parse(JSON.stringify(savedSyncReview(review, 'c'.repeat(64), 'Operator One'))),
    decoded = decodeSavedSyncReview(wire, 'sys-1', 'storage-1');
  assert.ok(decoded);
  const restored = restoredSyncReview(decoded, root, 2);
  assert.deepEqual(restored.candidates[0]?.committedNamesake, {recordedFilename: zip});
  assert.deepEqual(initiallyApprovedCandidateIds(restored.candidates, new Set()), [], 'still not preselected');
});

test('both Sync gates carry the flag and the review shows it under the matched row', () => {
  assert.ok(
    page.includes(
      'match=preferCommittedNamesake(newestMatch(possible,kind,item=>item.filename),possible,currentArtifact,kind,item=>item.filename),committedNamesake=match?committedNamesakeFrom(currentArtifact,match.filename):undefined'
    ),
    'the existing-user gate prefers the PDF over its recorded ZIP and flags it'
  );
  assert.ok(
    page.includes('committedNamesake=committedNamesakeFrom(currentArtifact,filename)'),
    'the SAAR gate flags it'
  );
  assert.ok(
    page.includes("addSaarCandidate(candidates,{id:candidateId,userId:existing.id,kind:'SAAR',"),
    'the SAAR gate lets a re-sent PDF replace the row of its recorded ZIP'
  );
  assert.equal(page.split('...(committedNamesake?{committedNamesake}:{})').length - 1, 2, 'both gates carry it');
  assert.ok(
    syncReview.includes(
      '{candidate.committedNamesake&&(<small className="sync-content-changed">{committedNamesakeLabel(candidate.committedNamesake.recordedFilename)}</small>)}'
    ) ||
      syncReview.includes(
        '{candidate.committedNamesake&&<small className="sync-content-changed">{committedNamesakeLabel(candidate.committedNamesake.recordedFilename)}</small>}'
      ),
    'the matched row shows the label'
  );
});
