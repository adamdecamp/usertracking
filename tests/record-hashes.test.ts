import test from 'node:test';
import assert from 'node:assert/strict';
import {compressedRecord, missingHashAudit} from '../app/application/record-hashes.ts';
import {retargetQueuedRenames, settleQueuedRenames} from '../app/application/queued-renames.ts';
import {auditEntryLimit, auditEntryParts} from '../app/application/audit-entry.ts';
import {auditGenesisHash, buildAuditEntry} from '../app/audit-utils.ts';
import {decodePathMutationResponse} from '../app/infrastructure/portable-contracts.ts';
import {applySyncArtifactProvenance} from '../app/workflow-utils.ts';
import {readSource} from './support/read-source.ts';
import {defined} from './support/defined.ts';

// RH-4: a record's hash and path stay together in the page, and a Full Rescan counts the records with no saved hash.
// All names are synthetic.

const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8'),
  renamer = readSource(new URL('../app/components/DocumentRenamerModal.tsx', import.meta.url), 'utf8'),
  evidence = readSource(new URL('../app/evidence-storage.ts', import.meta.url), 'utf8');

const one = '1'.repeat(64),
  inner = '2'.repeat(64),
  other = '3'.repeat(64);

type TestArtifact = {kind: string; filename: string; path?: string; sha256?: string};
const user = (id: string, artifacts: TestArtifact[], organization = 'GOV') => ({
  id,
  systemId: 's1',
  organization,
  artifacts
});
const at = (path: string, sha256?: string, kind = 'DoD Cyber Cert'): TestArtifact => ({
  kind,
  path,
  filename: path.split('/').pop() ?? path,
  ...(sha256 ? {sha256} : {})
});

const oldPath = 'Organizations/GOV/GOV DoD Cyber Cert/scan 1.pdf.zip',
  newPath = 'Organizations/GOV/GOV DoD Cyber Cert/Sample_Person_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf.zip',
  decodeRename = decodePathMutationResponse('renamed', 'Evidence filename normalization');

test('the rename answer gives the hashes of the Document, and an answer without them is still accepted', () => {
  assert.deepEqual(decodeRename({renamed: newPath, queued: true, sha256: [one, inner]}).sha256, [one, inner]);
  assert.equal(decodeRename({renamed: newPath, queued: true}).sha256, undefined);
  assert.throws(() => decodeRename({renamed: newPath, queued: true, sha256: one}), /invalid data at \$\.sha256/);
  assert.throws(() => decodeRename({renamed: newPath, queued: true, sha256: [7]}), /invalid data at \$\.sha256\[0\]/);
  assert.throws(() => decodeRename({renamed: newPath, queued: true, sha256: ['a'.repeat(65)]}), /\$\.sha256\[0\]/);
});

test('of two records at one old path, a queued rename moves only the one with a hash of the Document', async () => {
  const users = [
      user('u1', [at(oldPath, one.toUpperCase())]),
      user('u2', [at(oldPath, other)]),
      user('u3', [at(oldPath, inner)]),
      user('u4', [at(oldPath)])
    ],
    answer = decodeRename({renamed: newPath, queued: true, sha256: [one, inner]});
  let saved = users;
  const settled = await settleQueuedRenames(
    [{from: oldPath, to: answer.path, hashes: answer.sha256}],
    async moves => {
      const {named, users: next} = retargetQueuedRenames(saved, 's1', moves);
      saved = next;
      return named;
    },
    async () => assert.fail('the rename is kept')
  );
  assert.equal(settled.kept.length, 1);
  // The hash of the ZIP, that of its PDF and a record with no hash follow; the other Document's record stays whole.
  assert.deepEqual(
    saved.map(item => item.artifacts[0]?.path),
    [newPath, oldPath, newPath, newPath]
  );
  assert.equal(saved[1], users[1]);
  assert.equal(saved[0]?.artifacts[0]?.filename, newPath.split('/').pop());
  assert.equal(saved[0]?.artifacts[0]?.sha256, one.toUpperCase());
  assert.equal(saved[3]?.artifacts[0]?.sha256, undefined);
  // An answer with no hashes points every record at the old path, as before.
  assert.deepEqual(
    retargetQueuedRenames(users, 's1', [{from: oldPath, to: newPath}]).users.map(item => item.artifacts[0]?.path),
    [newPath, newPath, newPath, newPath]
  );
});

test("a queued rename that only another Document's record names is undone, and no record changes", async () => {
  for (const path of [oldPath, newPath]) {
    const users = [user('u2', [at(path, other)])],
      undone: string[] = [],
      settled = await settleQueuedRenames(
        [{from: oldPath, to: newPath, hashes: [one, inner]}],
        async moves => {
          const result = retargetQueuedRenames(users, 's1', moves);
          assert.equal(result.users, users);
          return result.named;
        },
        async move => {
          undone.push(move.to);
        }
      );
    assert.equal(settled.kept.length, 0);
    assert.deepEqual(undone, [newPath]);
  }
});

test('the Document Renamer passes the hashes of the answer on', () => {
  assert.match(evidence, /unrecorded:result\.unrecorded,hashes:result\.sha256,/);
  assert.match(renamer, /unrecorded:result\.unrecorded,hashes:result\.hashes,item,/);
});

const folder = 'Organizations/GOV/GOV DoD Cyber Cert/',
  scanKey = (path: string) => path.toUpperCase();

test('compression finds a record by path, and by file name only when the record has no path', () => {
  const zip = {filename: 'Sample_A.pdf.zip', path: `${folder}Sample_A.pdf.zip`},
    byPath = new Map([[scanKey(`${folder}Sample_A.pdf`), zip]]),
    byName = new Map([['Sample_A.pdf', 'Sample_A.pdf.zip']]);
  // Recorded under another file name than its path has: found by path.
  assert.deepEqual(
    compressedRecord({filename: 'sample_a.PDF', path: `${folder.replaceAll('/', '\\')}Sample_A.pdf`}, byPath, byName),
    zip
  );
  // A same-named file elsewhere is not the compressed one.
  assert.equal(
    compressedRecord({filename: 'Sample_A.pdf', path: 'Organizations/OTHER/OTHER SAAR/Sample_A.pdf'}, byPath, byName),
    undefined
  );
  assert.deepEqual(compressedRecord({filename: 'Sample_A.pdf'}, byPath, byName), {filename: 'Sample_A.pdf.zip'});
  assert.equal(compressedRecord({filename: 'Sample_B.pdf'}, byPath, byName), undefined);
});

// As Apply does it: the records are pointed at the ZIP, and those it found are the ones hashed again.
test('a record that compression finds only by its path gets the hash of the ZIP', () => {
  const pdfName = 'Sample_Person_(GOV)_DoD_Cyber_Cert_02JAN2026.pdf',
    zip = {filename: `${pdfName}.zip`, path: `${folder}${pdfName}.zip`},
    byPath = new Map([[scanKey(folder + pdfName), zip]]),
    byName = new Map([[pdfName, zip.filename]]),
    records = [
      {
        ...user('u1', [{kind: 'DoD Cyber Cert', filename: 'scan 1.pdf', path: folder + pdfName, sha256: one}]),
        last: 'Sample',
        first: 'Person'
      },
      {
        ...user('u2', [
          {kind: 'DoD Cyber Cert', filename: pdfName, path: `Organizations/OTHER/x/${pdfName}`, sha256: other}
        ]),
        last: 'Sample',
        first: 'Person'
      }
    ],
    touched = new Set(
      records.flatMap(item =>
        item.artifacts
          .filter(artifact => compressedRecord(artifact, byPath, byName))
          .map(artifact => `${item.id}:${artifact.kind}`)
      )
    ),
    pointed = records.map(item => ({
      ...item,
      artifacts: item.artifacts.map(artifact => ({...artifact, ...compressedRecord(artifact, byPath, byName)}))
    })),
    next = applySyncArtifactProvenance(
      pointed,
      touched,
      [{...zip, sha256: inner, folderOrganization: 'GOV'}],
      '2026-01-02T00:00:00.000Z',
      'example.test\\operator'
    );
  assert.deepEqual([...touched], ['u1:DoD Cyber Cert']);
  assert.equal(next[0]?.artifacts[0]?.sha256, inner);
  assert.equal(next[0]?.artifacts[0]?.path, zip.path);
  assert.equal(next[0]?.artifacts[0]?.filename, zip.filename);
  assert.deepEqual(next[1]?.artifacts, records[1]?.artifacts);
  assert.match(
    page,
    /\.map\(artifact=>\(\{\.\.\.artifact,\.\.\.compressedRecord\(artifact,compressionResults,compressionNames\)\}\)\)/
  );
  assert.match(
    page,
    /if\(compressedRecord\(artifact,compressionResults,compressionNames\)\)touchedArtifactKeys\.add\(`\$\{user\.id\}:\$\{artifact\.kind\}`\)/
  );
  assert.doesNotMatch(page, /compressionNames\.(get|has)\(/);
});

const row = (path: string, externalSharedAddition?: boolean) => ({
  name: path.split('/').pop(),
  path,
  ...(externalSharedAddition === undefined ? {} : {externalSharedAddition})
});
const nothing = {evidence: [], rejected: []};

// One record or more for each reason, two organizations, and records with a hash that are counted in the total only.
const countedUsers = [
    user('u1', [
      at(`${folder}published.pdf.zip`),
      at(`${folder}hashed.pdf.zip`, one),
      at(`${folder}replaced.pdf.zip`),
      at(`${folder}gone.pdf.zip`),
      {kind: 'SAAR', filename: 'nowhere.pdf'}
    ]),
    user('u2', [
      at(`${folder}Shared.pdf`),
      at(`${folder}shared.PDF.zip`, one),
      at('Organizations/GOV/GOV Archive/2026-01-02/old.pdf.zip'),
      at('Organizations/GOV/GOV SAAR Archive/old saar.pdf.zip'),
      at(`${folder}refused.pdf`)
    ]),
    user('u3', [at('Organizations/OTHER/OTHER SAAR/theirs.pdf.zip'), {kind: 'SAAR', filename: 'x.pdf'}], 'OTHER'),
    // A user of one organization whose file is in the folder of the other: the folder decides what was scanned.
    user('u4', [at(`${folder}visitor.pdf.zip`)], 'OTHER')
  ],
  fullRows = [
    row(`${folder}PUBLISHED.pdf.zip`, false),
    row(`${folder}hashed.pdf.zip`, false),
    row(`${folder}replaced.pdf.zip`, true),
    row(`${folder}Shared.pdf`, false),
    // A row without the flag, such as a file whose size and time could not be read.
    row(`${folder}refused.pdf`),
    row(`${folder}visitor.pdf.zip`, false),
    row('Organizations/OTHER/OTHER SAAR/theirs.pdf.zip', false)
  ];

test('a Full Rescan counts each record with no hash once, by reason', () => {
  assert.equal(
    missingHashAudit(countedUsers, {items: fullRows}, nothing, 'Entire System'),
    'DOCUMENTS WITHOUT A SAVED HASH: 11 of 13 (Entire System); 3 at a file Commit published, 2 at another file, 1 not found, 1 sharing a path, 2 archived, 2 with no path'
  );
});

test('a record is counted under the first reason that fits it: archived comes before sharing a path', () => {
  const archived = 'Organizations/GOV/GOV Archive/2026-01-02/old.pdf.zip';
  assert.match(
    missingHashAudit([user('u1', [at(archived)]), user('u2', [at(archived)])], [], nothing, 'Entire System'),
    /: 2 of 2 .* 0 not found, 0 sharing a path, 2 archived, 0 with no path$/
  );
});

test('a one-organization Full Rescan counts only what it scanned, and still sees every record that shares a path', () => {
  const rows = fullRows.filter(item => item.path.startsWith('Organizations/GOV/'));
  assert.equal(
    missingHashAudit(countedUsers, {items: rows}, nothing, 'GOV Organization', 'GOV'),
    'DOCUMENTS WITHOUT A SAVED HASH: 9 of 11 (GOV Organization); 2 at a file Commit published, 2 at another file, 1 not found, 1 sharing a path, 2 archived, 1 with no path'
  );
  assert.equal(
    missingHashAudit(
      countedUsers,
      {items: fullRows.filter(item => item.path.startsWith('Organizations/OTHER/'))},
      nothing,
      'other Organization',
      'other'
    ),
    'DOCUMENTS WITHOUT A SAVED HASH: 2 of 2 (other Organization); 1 at a file Commit published, 0 at another file, 0 not found, 0 sharing a path, 0 archived, 1 with no path'
  );
  // A folder whose name only starts like the scanned one is outside the scope.
  assert.match(
    missingHashAudit([user('u5', [at('Organizations/GOV2/GOV2 SAAR/a.pdf.zip')], 'GOV2')], [], nothing, 'x', 'GOV'),
    /: 0 of 0 \(x\); 0 at/
  );
  // Another user's record outside the counted ones still shares the path of one inside.
  assert.match(
    missingHashAudit(
      [user('u6', [at(`${folder}a.pdf`)]), user('u7', [at(`${folder.replaceAll('/', '\\')}A.PDF.ZIP`, one)], 'OTHER')],
      [row(`${folder}a.pdf`, false)],
      nothing,
      'GOV Organization',
      'GOV'
    ),
    /: 1 of 2 .* 0 at a file Commit published, 0 at another file, 0 not found, 1 sharing a path/
  );
});

test('the reasons always add up to the number of records with no hash', () => {
  const paths = [
      undefined,
      '',
      `${folder}a.pdf`,
      `${folder}a.pdf.zip`,
      `${folder}b.pdf.zip`,
      'Organizations/GOV/GOV Archive/a.pdf',
      'Organizations/OTHER/OTHER SAAR/c.pdf'
    ],
    scans = [[], [row(`${folder}a.pdf`, false), row(`${folder}b.pdf.zip`, true)], [row(`${folder}b.pdf.zip`, false)]];
  // Every subset of the paths, each path with and without a hash.
  for (let bits = 0; bits < 1 << paths.length; bits++)
    for (const [index, items] of scans.entries())
      for (const organization of [undefined, 'GOV']) {
        const artifacts = paths.flatMap((path, position): TestArtifact[] =>
            bits & (1 << position)
              ? [{kind: 'SAAR', filename: 'a.pdf', ...(path === undefined ? {} : {path})}]
              : [{kind: 'SAAR', filename: 'a.pdf', sha256: one, ...(path === undefined ? {} : {path})}]
          ),
          line = missingHashAudit([user('u1', artifacts)], {items}, nothing, 'x', organization),
          numbers = (line.match(/\d+/g) ?? []).map(Number),
          [missing, total, ...reasons] = numbers;
        assert.equal(reasons.length, 6);
        assert.equal(
          reasons.reduce((sum, count) => sum + count, 0),
          missing,
          `${line} (${index})`
        );
        assert.equal(total, organization ? paths.length - 1 : paths.length);
      }
});

test('without the launcher there is no published list, so no file counts as published', () => {
  assert.equal(
    missingHashAudit(
      [user('u1', [at(`${folder}a.pdf`), at(`${folder}b.pdf`), at(`${folder}c.pdf`)])],
      undefined,
      {evidence: [{path: `${folder}a.pdf`}], rejected: [{path: `${folder}b.pdf`}, {}]},
      'Entire System'
    ),
    'DOCUMENTS WITHOUT A SAVED HASH: 3 of 3 (Entire System); 0 at a file Commit published, 2 at another file, 1 not found, 0 sharing a path, 0 archived, 0 with no path'
  );
});

test('the count is one audit entry the audit log keeps whole, with no user or file name', async () => {
  // 80 characters is the longest organization name the launcher accepts, and a scan lists fewer than 100,000 files.
  const line = missingHashAudit(countedUsers, {items: fullRows}, nothing, `${'W'.repeat(80)} Organization`),
    longest = line.replace(/\d+/g, '99999999');
  assert.ok(longest.length <= auditEntryLimit, String(longest.length));
  assert.deepEqual(auditEntryParts(longest), [longest]);
  assert.equal(
    (await buildAuditEntry({entries: 0, headHash: auditGenesisHash}, 'example.test\\operator', longest)).action,
    longest
  );
  for (const item of countedUsers)
    for (const artifact of item.artifacts) assert.ok(!line.includes(defined(artifact.filename)));
  assert.doesNotMatch(line, /\bu[1-4]\b|\.pdf|Organizations\//);
});

test('a Full Rescan writes the count once, from its own scan, and nothing else does', () => {
  // Taken from the first scan, before anything is renamed or organized, and written with that run's other lines.
  assert.match(
    page,
    /missingHashAudits=forceFull\?\[missingHashAudit\(sourceUsers,portablePipelineScan,scanResult,scopeLabel,organization\)\]:\[\]/
  );
  assert.match(page, /normalizationAudits:string\[\]=missingHashAudits,/);
  assert.equal(page.split('missingHashAudit(').length - 1, 1);
  assert.equal(page.split('missingHashAudits').length - 1, 2);
  assert.ok(page.indexOf('missingHashAudits=') < page.indexOf('scanResult.rejected.push('));
  assert.equal(page.split('appendAudits(normalizationAudits,').length - 1, 1);
});
