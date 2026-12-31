import test from 'node:test';
import assert from 'node:assert/strict';

import {
  preflightQueuedMoves,
  preflightSummary,
  recoveryQueuedMoves,
  unacceptedFormatRejections,
  writePreflightAudits,
  writeRecoveryAudits
} from '../app/application/archive-preflight.ts';
import {waitsForCommit} from '../app/application/audit-timing.ts';
import {syncRunMoves} from '../app/application/sync-run-moves.ts';
import {removePreflightArchivedArtifacts} from '../app/workflow-utils.ts';
import {preflightArchivedDisabledSaars} from '../app/application/sync-saar-account.ts';
import {readSource} from './support/read-source.ts';

// What the page does with the files that Archive preflight moved, or queued to move at Commit (local-first PR 9g). What
// the launcher does is in PortableRetentionQueueTests.cs. Synthetic names only.
const folder = 'Organizations/GOV/',
  saar = 'Sample_Pat_(GOV)_GEN_SAAR_DISABLED_02JAN2026.pdf.zip',
  row = (source: string, archived: string, bucket: string, queued?: true) => ({
    source: folder + source,
    archived: folder + archived,
    bucket,
    evidenceDate: 'Not Applicable',
    ...(queued ? {queued} : {})
  }),
  saarRow = (queued?: true) => row(saar, `GOV SAAR Archive/${saar}`, 'Permanent SAAR', queued),
  noteRow = (queued?: true) => row('note.docx', 'REWORK_note.docx', 'Unaccepted File Format', queued),
  zipRow = (queued?: true) => row('REWORK_a.pdf.zip', 'REWORK_a.pdf', 'Rework Extraction', queued),
  answer = (moved: ReturnType<typeof row>[], more: {errors?: {path: string; message: string}[]} = {}) => ({
    moved,
    compressed: [],
    deleted: [],
    preserved: [],
    errors: [],
    scanned: 3,
    skippedSaar: 0,
    current: 0,
    undated: 0,
    ...more
  }),
  run = () =>
    syncRunMoves(
      (item: {path: string}, result: {path: string; queued?: boolean; cancelled?: boolean; collisionPath?: string}) => {
        item.path = result.path;
      },
      async () => undefined
    );

test('only lines about files that the system folder still has as they were wait for Commit', async () => {
  const given: [string[], boolean][] = [],
    append = async (lines: string[], atOnce: boolean) => {
      given.push([lines, atOnce]);
    };
  await writePreflightAudits(answer([saarRow(true), noteRow(true), zipRow(true), saarRow(), zipRow()]), append);
  assert.deepEqual(given, [
    [
      [
        `ARCHIVE PREFLIGHT: ${folder}${saar} queued to move to ${folder}GOV SAAR Archive/${saar} at Commit; evidence date Not Applicable; destination Permanent SAAR; filename preserved`,
        `UNACCEPTED FILE FORMAT: ${folder}note.docx queued to move to ${folder}REWORK_note.docx at Commit; evidence date Not Applicable; destination Unaccepted File Format`,
        `ARCHIVE PREFLIGHT: PDF of ${folder}REWORK_a.pdf.zip extracted to ${folder}REWORK_a.pdf in the local copy; the ZIP was not changed`
      ],
      false
    ],
    [
      [
        `ARCHIVE PREFLIGHT: ${folder}${saar} moved to ${folder}GOV SAAR Archive/${saar}; evidence date Not Applicable; destination Permanent SAAR; filename preserved`,
        `ARCHIVE PREFLIGHT: ${folder}REWORK_a.pdf.zip moved to ${folder}REWORK_a.pdf; evidence date Not Applicable; destination Rework Extraction; filename preserved`
      ],
      true
    ]
  ]);
  assert.ok(given[0]?.[0].every(waitsForCommit), 'the names are in the list of those that wait');
  given.length = 0;
  await writePreflightAudits(answer([], {errors: [{path: `${folder}x.docx`, message: 'It is in use.'}]}), append);
  assert.equal(given.length, 1);
  assert.equal(given[0]?.[1], true);
  assert.match(given[0]?.[0][0] ?? '', /^ERROR: /);
  given.length = 0;
  await writePreflightAudits(answer([]), append);
  assert.deepEqual(given, []);
});

test('the review and the summary say what was done and what waits', () => {
  const reasons = unacceptedFormatRejections([saarRow(true), noteRow(true), noteRow()]);
  assert.deepEqual(
    reasons.map(item => [item.filename, item.path]),
    [
      ['note.docx', `${folder}REWORK_note.docx`],
      ['note.docx', `${folder}REWORK_note.docx`]
    ]
  );
  assert.match(reasons[0]?.reason ?? '', /The next Commit renames the file to REWORK_note\.docx in its organization/);
  assert.match(reasons[1]?.reason ?? '', /The file was renamed with REWORK_ in its organization folder\.$/);
  assert.equal(preflightSummary([]), '');
  assert.equal(
    preflightSummary([saarRow()]),
    ' Archive check moved 1 administrative or misplaced file. File age alone did not remove any evidence.'
  );
  assert.equal(
    preflightSummary([saarRow(true), noteRow(true), zipRow(true)]),
    ' Archive check queued 2 administrative or misplaced files to move at Commit. File age alone did not remove any evidence. The PDF of 1 REWORK ZIP file was extracted into the local copy; the next Daily Sync lists it.'
  );
});

test('the run counts the queued moves, and Apply checks the one that a disabled user follows', () => {
  const moves = run(),
    queued = [saarRow(true), noteRow(true), zipRow(true), row('b.pdf', 'GOV Archive/2026-12-30/b.pdf', '2026-12-30')];
  moves.queued(preflightQueuedMoves(queued));
  assert.equal(moves.summary(), ' 2 file moves on the system folder wait for Commit.');
  const {queuedMoves} = moves.review();
  assert.deepEqual(queuedMoves, [`${folder}GOV SAAR Archive/${saar}`, `${folder}REWORK_note.docx`]);
  assert.equal(
    moves.waitsForName('Filename Normalization', {path: 'x', filename: 'x'}, folder + saar),
    true,
    'the old name is free only after the Commit'
  );
  const named = run(),
    back = `${folder}DoD Cyber Cert/a.pdf`;
  named.queued([{from: `${folder}GOV Archive/a.pdf`, to: back}]);
  assert.equal(named.waitsForName('Filename Normalization', {path: 'x', filename: 'x'}, back), false);
  named.apply({path: back}, {path: `${folder}DoD Cyber Cert/b.pdf`, queued: true});
  assert.equal(
    named.waitsForName('Filename Normalization', {path: 'x', filename: 'x'}, back),
    true,
    'a recorded name of a file that Archive recovery brings back is free only after the Commit'
  );
  const person = (id: string, disabled: boolean) => ({
      id,
      disabled,
      roles: ['GEN'],
      artifacts: [{kind: 'SAAR' as const, filename: saar, path: folder + saar}]
    }),
    [off, on] = removePreflightArchivedArtifacts(
      [person('off', true), person('on', false)],
      queued,
      '2026-12-30T00:00:00.000Z',
      'Synthetic Operator'
    );
  assert.equal(off?.artifacts[0]?.path, `${folder}GOV SAAR Archive/${saar}`, 'the record follows the file');
  assert.deepEqual(on?.artifacts, [], 'the record no longer names the file, so Commit makes the move');
  assert.equal(
    preflightArchivedDisabledSaars(queued, () => false).length,
    1,
    'the review still offers the disabled SAAR'
  );
});

// Local-first PR 9h: Archive recovery. The launcher's part is in PortableRestoreActiveQueueTests.cs.
test('a move back from the Archive is counted, checked by Apply and logged as queued', async () => {
  const file = (name: string, more: {alreadyActive?: boolean; queued?: boolean} = {}) => ({
      userId: 'user-1',
      kind: 'SAAR',
      filename: name,
      source: `${folder}GOV Archive/2026-01-02/${name}`,
      path: `${folder}GOV SAAR/${name}`,
      ...more
    }),
    result = {
      restored: [
        file('waits.pdf.zip', {alreadyActive: false, queued: true}),
        file('there.pdf.zip', {alreadyActive: true}),
        file('moved.pdf.zip')
      ],
      errors: [{userId: 'user-1', filename: 'left.pdf.zip', message: 'It is in use.'}],
      checked: 4
    },
    given: [string[], boolean][] = [],
    append = async (lines: string[], atOnce: boolean) => {
      given.push([lines, atOnce]);
    },
    place = `${folder}GOV SAAR/waits.pdf.zip`,
    moves = run();
  await writeRecoveryAudits(result, append);
  assert.deepEqual(given[0], [
    [
      `RESTORE ACTIVE ASSOCIATED EVIDENCE: ${folder}GOV Archive/2026-01-02/waits.pdf.zip queued to move to ${place} at Commit, once the records name it there; user user-1; artifact SAAR; recorded association retained`
    ],
    false
  ]);
  assert.ok(given[0]?.[0].every(waitsForCommit));
  assert.equal(given.length, 2);
  assert.equal(given[1]?.[1], true, 'a file that moved and an error are written at once');
  assert.equal(given[1]?.[0].length, 2);
  assert.match(given[1]?.[0][0] ?? '', /moved\.pdf\.zip moved to .*GOV SAAR\/moved\.pdf\.zip; user user-1;/);
  assert.match(given[1]?.[0][1] ?? '', /^ERROR: .*left\.pdf\.zip/);
  moves.queued(recoveryQueuedMoves(result));
  assert.equal(moves.summary(), ' 1 file move on the system folder waits for Commit.');
  assert.deepEqual(moves.review(), {queuedMoves: [place]});
  given.length = 0;
  await writeRecoveryAudits({restored: [file('there.pdf.zip', {alreadyActive: true})], errors: [], checked: 1}, append);
  assert.deepEqual(given, []);
  assert.match(readSource('app/components/RecoveryPanel.tsx', 'utf8'), /restore:'Restore from Archive'/);
});

test('the page gives the launcher answer to these steps', () => {
  const page = readSource('app/page.tsx', 'utf8');
  assert.match(page, /run\.queued\(preflightQueuedMoves\(retention\.moved\)\);/);
  assert.match(page, /await writePreflightAudits\(retention,appendRunAudits\)/);
  assert.match(
    page,
    /appendRunAudits=async\(lines:string\[\],atOnce:boolean\)=>warnAuditFailure\(await appendAudits\(lines,sourceSystem\.id,atOnce\)\);/
  );
  assert.match(
    page,
    /run\.queued\(recoveryQueuedMoves\(recovery\.result\)\);await writeRecoveryAudits\(recovery\.result,appendRunAudits\)/
  );
  assert.match(page, /unacceptedFormatRejections\(retention\.moved\)/);
  assert.match(page, /\$\{preflightSummary\(retention\.moved\)\}/);
});
