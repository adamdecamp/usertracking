import assert from 'node:assert/strict';
import test from 'node:test';
import {decodeSavedSyncReview, restoredSyncReview, savedSyncReview} from '../app/application/last-results.ts';
import {
  changedSinceRecorded,
  changedSinceRecordedLabel,
  changedVersionAuditLines,
  contentChangedFrom,
  contentRecheckDue,
  initiallyApprovedCandidateIds,
  recordedPdfRecheckKeys
} from '../app/application/sync-changed-evidence.ts';
import {createSyncDigests, digestOfCheckedBytes} from '../app/application/sync-file-digests.ts';
import {sha256Bytes} from '../app/backup-utils.ts';
import type {UserRecord} from '../app/domain/tracker-models.ts';
import type {PendingSync, SyncCandidate} from '../app/tracker-workflow-types.ts';
import {verifySyncProvenance} from '../app/provenance-utils.ts';
import {applySyncArtifactProvenance} from '../app/workflow-utils.ts';
import {readSource} from './support/read-source.ts';

// Synthetic hashes and names only.
const recorded = 'a'.repeat(64),
  changed = 'b'.repeat(64),
  pdf = 'Sample_Alex_(EXA)_DoD_Cyber_Cert_01JAN2026.pdf',
  digest = (containerSha256: string) => ({
    containerSha256,
    pdfSha256: containerSha256,
    encryptedPdf: false,
    pdfName: pdf
  });
const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8'),
  syncReview = readSource(new URL('../app/components/SyncReview.tsx', import.meta.url), 'utf8');

test('a moved file keeps its digest at the new path only, and a size or time change still means read again', () => {
  const digests = createSyncDigests(),
    incoming = 'Organizations/EXA/EXA Incoming/' + pdf,
    organized = 'Organizations/EXA/DoD Cyber Cert/' + pdf;
  digests.record(incoming, {...digest(changed), size: 100, lastModifiedUnixMs: 5});
  digests.move(incoming, organized);
  assert.equal(digests.find({path: incoming}), undefined, 'the old path is gone');
  assert.equal(
    digests.find({path: organized.toLowerCase(), size: 100, lastModifiedUnixMs: 5})?.containerSha256,
    changed,
    'the digest is found at the organized path'
  );
  assert.equal(digests.find({path: organized, size: 101}), undefined, 'a size changed by the move is not trusted');
  assert.equal(
    digests.find({path: organized, lastModifiedUnixMs: 6}),
    undefined,
    'a time changed by the move is not trusted'
  );
  assert.equal(
    changedSinceRecorded({filename: pdf, sha256: recorded}, digests.find({path: organized, size: 101})),
    false,
    'when the moved file no longer matches its digest, the row is not flagged rather than falsely flagged'
  );
  digests.record('stale.pdf', digest(recorded));
  digests.move('unchecked.pdf', 'stale.pdf');
  assert.equal(digests.find({path: 'stale.pdf'}), undefined, 'moving an unchecked file over a path clears it');
  assert.equal(digests.size, 1);
});

test('only a .pdf record with a valid SHA-256 and a different digest from this Sync is changed since recorded', () => {
  assert.equal(changedSinceRecorded({filename: pdf, sha256: recorded}, digest(changed)), true, 'changed');
  assert.equal(
    changedSinceRecorded({filename: pdf, sha256: recorded.toUpperCase()}, digest(recorded)),
    false,
    'the same hash in another case'
  );
  assert.equal(changedSinceRecorded({filename: pdf}, digest(changed)), false, 'no recorded hash');
  assert.equal(changedSinceRecorded({filename: pdf, sha256: 'not-a-hash'}, digest(changed)), false, 'bad hash');
  assert.equal(changedSinceRecorded({filename: pdf, sha256: recorded}, undefined), false, 'no digest');
  assert.equal(changedSinceRecorded(undefined, digest(changed)), false, 'no record');
  assert.equal(
    changedSinceRecorded({filename: `${pdf}.zip`, sha256: recorded}, digest(changed)),
    false,
    'a .zip record is out of scope'
  );
  assert.deepEqual(contentChangedFrom({filename: pdf, sha256: recorded.toUpperCase()}, digest(changed)), {
    recordedSha256: recorded
  });
  assert.equal(contentChangedFrom({filename: pdf, sha256: recorded}, digest(recorded)), undefined);
});

test('a Full Rescan of a file overwritten in place flags it on every run until the record is updated', () => {
  const record = {filename: pdf, sha256: recorded},
    path = 'Organizations/EXA/DoD Cyber Cert/' + pdf;
  for (let run = 0; run < 3; run++) {
    const digests = createSyncDigests();
    digests.record(path, {...digest(changed), size: 200, lastModifiedUnixMs: 9});
    assert.equal(
      changedSinceRecorded(record, digests.find({path, size: 200, lastModifiedUnixMs: 9})),
      true,
      `an unchecked row comes back on Full Rescan ${run + 1}`
    );
  }
  const resolved = {filename: pdf, sha256: changed},
    digests = createSyncDigests();
  digests.record(path, digest(changed));
  assert.equal(changedSinceRecorded(resolved, digests.find({path})), false, 'recording the new version resolves it');
});

const candidate = (id: string, extra: Partial<SyncCandidate> = {}): SyncCandidate => ({
  id,
  userId: 'u1',
  kind: 'DoD Cyber Cert',
  filename: pdf,
  path: 'Organizations/EXA/DoD Cyber Cert/' + pdf,
  status: 'Current',
  organization: 'EXA',
  ...extra
});

test('a Changed since recorded row starts unchecked; normal rows are still preselected', () => {
  const rows = [
    candidate('normal'),
    candidate('changed', {contentChanged: {recordedSha256: recorded}}),
    candidate('reactivation')
  ];
  assert.deepEqual(initiallyApprovedCandidateIds(rows, new Set(['reactivation'])), ['normal']);
  assert.equal(
    changedSinceRecordedLabel,
    'Changed since recorded: same filename, different content. Open the file before you record it.'
  );
  assert.ok(
    syncReview.includes(
      'useState<string[]>(()=>initiallyApprovedCandidateIds(pending.candidates,reactivationCandidateIdSet,inProgressUserIds))'
    ),
    'the review starts from the helper'
  );
  assert.ok(
    syncReview.includes(
      '{candidate.contentChanged&&<small className="sync-content-changed">{changedSinceRecordedLabel}</small>}'
    ),
    'the matched row shows the label'
  );
});

test('a saved and restored Sync review keeps the Changed since recorded field', () => {
  const ref = (path: string) => ({
      kind: 'portable' as const,
      systemId: 'storage-1',
      path,
      name: path.split('/').pop() ?? path
    }),
    root = {kind: 'portable' as const, systemId: 'storage-1', name: 'Mapped'},
    row = candidate('changed', {contentChanged: {recordedSha256: recorded}}),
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
      evidence: [{id: row.path, path: row.path, filename: pdf, ref: ref(row.path)}],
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
  assert.deepEqual(restored.candidates[0]?.contentChanged, {recordedSha256: recorded});
  assert.deepEqual(initiallyApprovedCandidateIds(restored.candidates, new Set()), [], 'still not preselected');
});

test('applying an approved changed row re-records the new SHA-256 and writes the audit line', async () => {
  const user = {
      id: 'u1',
      last: 'Sample',
      first: 'Alex',
      organization: 'EXA',
      artifacts: [{kind: 'DoD Cyber Cert', filename: pdf, sha256: recorded, path: candidate('x').path}]
    },
    target = {user, artifact: {kind: 'DoD Cyber Cert', filename: pdf, path: candidate('x').path}},
    evidence = [{filename: pdf, path: candidate('x').path, folderOrganization: 'EXA'}],
    verified = await verifySyncProvenance([target], evidence, async () => changed, {concurrency: 1});
  assert.equal(verified.failures.length, 0, 'apply hashes the file as it is now');
  const keys = new Set(['u1:DoD Cyber Cert']),
    [after] = applySyncArtifactProvenance(
      [user],
      keys,
      verified.verified.map(item => item.evidence),
      '2026-12-15T12:00:00.000Z',
      'EXAMPLE\\operator'
    );
  assert.equal(after?.artifacts[0]?.sha256, changed, 'the new SHA-256 is recorded');
  const rows = [
      candidate('changed', {contentChanged: {recordedSha256: recorded}}),
      candidate('normal', {userId: 'u2'})
    ],
    lines = changedVersionAuditLines(rows, new Set(['changed', 'normal']), keys, after ? [after] : []);
  assert.deepEqual(lines, [
    `SYNC RECORDED CHANGED VERSION: ${pdf} (EXA); recorded SHA-256 ${recorded} replaced by ${changed} after operator approval`
  ]);
  assert.deepEqual(
    changedVersionAuditLines(rows, new Set(['normal']), keys, after ? [after] : []),
    [],
    'an unchecked row keeps the recorded version and writes no line'
  );
  assert.deepEqual(
    changedVersionAuditLines(rows, new Set(['changed']), new Set(), after ? [after] : []),
    [],
    'a row whose file failed verification writes no line'
  );
  const zipped = {...user, artifacts: [{kind: 'DoD Cyber Cert', filename: `${pdf}.zip`, sha256: 'c'.repeat(64)}]};
  assert.equal(
    changedVersionAuditLines(rows, new Set(['changed']), keys, [zipped]).length,
    1,
    'a row compressed for the database in the same apply still writes its line'
  );
});

test('Sync carries digests through the verified organize move and flags both matching gates', () => {
  assert.match(
    page,
    /promotedSourcePaths\.add\(scanPathKey\(source\)\);(?:\/\/[^\n]*\n)?syncDigests\.current\.move\(source,result\.path\);applyEvidenceRename\(entry\.item,result\);/,
    'the digest follows a verified organize or Rework promotion to its new path'
  );
  assert.ok(
    page.includes(
      'contentChanged=match&&match.filename===current?contentChangedFrom(currentArtifact,syncDigests.current.find(match)):undefined;if(match&&(match.filename!==current||contentChanged||'
    ),
    'the existing-user gate offers a same-named file whose content changed'
  );
  assert.ok(
    page.includes(
      'contentChanged=filename===current?contentChangedFrom(currentArtifact,syncDigests.current.find(evidence)):undefined'
    ) && page.includes('if(filename!==current||contentChanged||detectedEmail||accountChanged||affiliationsChanged)'),
    'the SAAR gate offers a same-named SAAR whose content changed'
  );
  assert.equal(page.split('...(contentChanged?{contentChanged}:{})').length - 1, 2, 'both gates carry the field');
  assert.ok(
    page.includes(
      'changedVersionAuditLines(pendingSync.candidates,approved,verifiedTouchedArtifactKeys,nextUsers,canonicalArtifactKind);if(changedVersionAudits.length)warnAuditFailure(await appendAudits(changedVersionAudits,pendingSync.systemId))'
    ),
    'apply audits each recorded changed version'
  );
});

test('a file renamed to the recorded filename before it is organized still reaches the gate with its digest', () => {
  const digests = createSyncDigests(),
    dropped = 'Organizations/EXA/EXA Incoming/Sample_Alex_(EXA)_DoD_Cyber_Cert_1JAN2026.pdf',
    normalized = 'Organizations/EXA/EXA Incoming/' + pdf,
    organized = 'Organizations/EXA/DoD Cyber Cert/' + pdf;
  digests.record(dropped, {...digest(changed), size: 100, lastModifiedUnixMs: 5});
  digests.move(dropped, normalized);
  digests.move(normalized, organized);
  assert.equal(
    contentChangedFrom(
      {filename: pdf, sha256: recorded},
      digests.find({path: organized, size: 100, lastModifiedUnixMs: 5})
    )?.recordedSha256,
    recorded,
    'normalize then organize keeps the digest, so the same-named new version is flagged'
  );
  assert.match(
    page,
    /NORMALIZE EVIDENCE FILENAME: [^\n]*\);(?:\/\/[^\n]*\n)?syncDigests\.current\.move\(previousPath,result\.path\);applyEvidenceRename\(entry\.item,result\);/,
    'the filename normalization branch carries the digest to the normalized path'
  );
});

test('a browser-picked folder (no launcher) records a digest from the bytes it already read', async () => {
  const bytes = new TextEncoder().encode('%PDF-1.7 synthetic example.test bytes'),
    pdfDigest = await digestOfCheckedBytes(
      bytes,
      {kind: 'pdf', pdfName: pdf, pdfBytes: bytes, encryptedPdf: false},
      false,
      {size: bytes.byteLength, lastModifiedUnixMs: 7}
    ),
    expected = await sha256Bytes(bytes);
  assert.deepEqual(pdfDigest, {
    size: bytes.byteLength,
    lastModifiedUnixMs: 7,
    containerSha256: expected,
    pdfSha256: expected,
    encryptedPdf: false,
    pdfName: pdf
  });
  assert.ok(changedSinceRecorded({filename: pdf, sha256: recorded}, pdfDigest), 'a different file is flagged');
  assert.equal(changedSinceRecorded({filename: pdf, sha256: expected}, pdfDigest), false, 'the same file is not');
  const inner = new TextEncoder().encode('%PDF-1.7 inner'),
    zipDigest = await digestOfCheckedBytes(
      bytes,
      {kind: 'zip', pdfName: 'inner.pdf', pdfBytes: inner, encryptedPdf: false},
      false,
      {}
    );
  assert.equal(zipDigest.containerSha256, expected, 'a ZIP keeps the archive hash as the file hash');
  assert.equal(zipDigest.pdfSha256, await sha256Bytes(inner), 'and hashes the PDF inside separately');
  assert.ok(
    page.includes(
      'bytes=new Uint8Array(await retryFile.arrayBuffer()),inspected=inspectEvidenceBytes(cleanName,bytes)'
    ) &&
      page.includes(
        'const digest=await digestOfCheckedBytes(bytes,inspected,encryptedPdf,{size:retryFile.size,lastModifiedUnixMs:retryFile.lastModified});return{encryptedPdf,digest}'
      ) &&
      page.includes('if(checkedDigest)syncDigests.current.record(path,checkedDigest);found.push(cleanName);'),
    'the browser scan hashes the bytes it validated and records the digest only for an accepted, unchanged file'
  );
  assert.equal(
    page.split('await retryFile.arrayBuffer()').length - 1,
    1,
    'the browser scan still reads each file once'
  );
});

test('a recorded .pdf with a SHA-256 is read on every Sync, so a later Sync flags it again', () => {
  const other = 'Doe_Jane_(EXA)_User_Agreement_01JAN2026.pdf',
    superseded = 'Sample_Alex_(EXA)_DoD_Cyber_Cert_01JAN2025.pdf',
    record = (id: string, artifacts: UserRecord['artifacts'], roles = ['General']): UserRecord => ({
      id,
      systemId: 'sys-a',
      organization: 'EXA',
      affiliatedOrganizations: [],
      last: 'Sample',
      first: 'Alex',
      middle: '',
      email: `${id}@example.test`,
      disabled: false,
      roles,
      privilegedUsernames: [],
      privilegedTypes: [],
      artifacts
    }),
    keys = recordedPdfRecheckKeys([
      record('u1', [
        {kind: 'DoD Cyber Cert', filename: superseded, sha256: recorded},
        {kind: 'DoD Cyber Cert', filename: pdf, sha256: recorded}
      ]),
      record('u2', [{kind: 'User Agreement', filename: `${other}.zip`, sha256: recorded}]),
      record('u3', [{kind: 'SAAR', filename: 'Doe_Jane_(EXA)_SAAR_01JAN2026.pdf'}]),
      record(
        'u4',
        [{kind: '8140 Cert Memo', filename: 'Doe_Jane_(EXA)_8140_Cert_Memo_01JAN2026.pdf', sha256: 'bad'}],
        ['Privileged']
      )
    ]);
  assert.equal(contentRecheckDue(keys, 'sys-a', pdf), true, 'the newest recorded .pdf with a SHA-256 is read');
  assert.equal(
    contentRecheckDue(keys, 'sys-a', `REWORK_${pdf}`),
    true,
    'a marked file is read under its unmarked name, as Sync matches it'
  );
  assert.equal(
    contentRecheckDue(keys, 'sys-a', superseded),
    true,
    'an older record is read too, because it becomes the newest if a newer record is archived during the Sync'
  );
  assert.equal(
    contentRecheckDue(keys, 'sys-a', pdf.toLowerCase()),
    false,
    'a name that differs only in case is not the exact filename Sync flags, so it is not read'
  );
  assert.equal(contentRecheckDue(keys, 'sys-b', pdf), false, 'a record in another system does not force a read');
  assert.equal(contentRecheckDue(keys, 'sys-a', other), false, 'a .pdf.zip record does not force a read');
  assert.equal(contentRecheckDue(keys, 'sys-a', `${other}.zip`), false, 'nor does the .pdf.zip file itself');
  assert.equal(
    contentRecheckDue(keys, 'sys-a', 'Doe_Jane_(EXA)_SAAR_01JAN2026.pdf'),
    false,
    'a record without a SHA-256 cannot be flagged, so it is not read'
  );
  assert.equal(
    contentRecheckDue(keys, 'sys-a', 'Doe_Jane_(EXA)_8140_Cert_Memo_01JAN2026.pdf'),
    false,
    'a record with an invalid SHA-256 is not read'
  );
  assert.equal(
    contentRecheckDue(keys, 'sys-a', 'Roe_Sam_(EXA)_DoD_Cyber_Cert_01JAN2026.pdf'),
    false,
    'an unrecorded unchanged file is still skipped'
  );

  // Second Sync: the launcher reports the file unchanged. It is not skipped, so the content check records a digest
  // and the row is flagged again.
  const second = createSyncDigests(),
    path = 'Organizations/EXA/DoD Cyber Cert/' + pdf,
    unchangedItem = {unchanged: true, encryptedPdf: false},
    skip = unchangedItem.unchanged && !unchangedItem.encryptedPdf && !contentRecheckDue(keys, 'sys-a', pdf);
  assert.equal(skip, false, 'the unchanged recorded .pdf is content-checked');
  if (!skip) second.record(path, digest(changed));
  assert.deepEqual(contentChangedFrom({filename: pdf, sha256: recorded}, second.find({path})), {
    recordedSha256: recorded
  });

  assert.ok(
    page.includes('const recordedPdfs=useMemo(()=>recordedPdfRecheckKeys(users),[users]);') &&
      page.includes(
        '!signatureCheckDue(recordedEvidence,dir.systemId,cleanName,cleanPath)&&!contentRecheckDue(recordedPdfs,dir.systemId,cleanName),'
      ),
    'the launcher Sync does not skip an unchanged file named like a recorded .pdf'
  );
  assert.ok(
    page.includes(
      'syncIndexEntryMatches(previous,current)&&!contentRecheckDue(recordedPdfs,effectiveSelected,cleanName);'
    ),
    'the browser Sync does not use its cache for a file named like a recorded .pdf'
  );
});
