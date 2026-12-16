import assert from 'node:assert/strict';
import test from 'node:test';
import {syncSaarReturnDetail, syncSaarReturns} from '../app/application/sync-saar-returns.ts';
import type {FileDigest} from '../app/application/sync-file-digests.ts';
import {shouldPreselectRework} from '../app/cleanup-utils.ts';
import type {SaarRequest} from '../app/domain/saar-requests.ts';
import {readSource} from './support/read-source.ts';

const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8'),
  review = readSource(new URL('../app/components/SyncReview.tsx', import.meta.url), 'utf8'),
  returnsModule = readSource(new URL('../app/application/sync-saar-returns.ts', import.meta.url), 'utf8');

const sha = (digit: string) => digit.repeat(64);
function request(id: string, email: string, extra: Partial<SaarRequest> = {}): SaarRequest {
  return {
    id,
    created: '2026-12-01T15:00:00.000Z',
    createdBy: 'Synthetic Operator',
    person: {last: 'Doe', first: 'Jane', middle: '', organization: 'ABC', email, designation: 'CIV'},
    accountType: 'General',
    privilegedTypes: [],
    justification: 'Synthetic access.',
    stage: 'accountCreated',
    stageSince: '2026-12-02T15:00:00.000Z',
    copies: [],
    drafts: [],
    status: 'open',
    ...extra
  };
}
const digest = (extra: Partial<FileDigest> = {}): FileDigest => ({
  containerSha256: sha('0'),
  pdfSha256: sha('0'),
  encryptedPdf: false,
  pdfName: 'x.pdf',
  ...extra
});
const at = (name: string) => ({path: `Organizations/ABC/${name}`, filename: name});
const run = (
  evidence: {path: string; filename: string}[],
  requests: SaarRequest[],
  digests: Record<string, FileDigest> = {},
  rejected: {path: string; filename: string}[] = [],
  formsChecked = true
) =>
  syncSaarReturns({
    evidence,
    rejected,
    requests,
    templateNames: [],
    rootName: 'Root',
    digest: file => digests[file.path],
    inSaarArchive: path => /(?:^|\/)(?:[^/]* )?saar archive\//i.test(path),
    formsChecked
  });

test('RAPTOR copy names of an open request leave the REWORK list; an unmatched copy name stays REWORK, ticked', () => {
  const returns = run(
    [at('Doe_Jane_(ABC)_SAAR_copy_02.pdf'), at('Roe_Rick_(ABC)_SAAR_copy_02.pdf')],
    [request('r1', 'jane.doe@example.test')]
  );
  assert.deepEqual([...returns.keys()], ['ORGANIZATIONS/ABC/DOE_JANE_(ABC)_SAAR_COPY_02.PDF']);
  assert.equal([...returns.values()][0]?.requests[0], 'Doe, Jane (ABC)');
  // The unmatched copy name keeps today's REWORK reason, which is preselected.
  assert.equal(
    shouldPreselectRework(
      'Recognized as SAAR, but the filename does not follow the required format Last_First_(ORG)_Document_DDMMMYYYY.'
    ),
    true
  );
});

test('a closed request no longer claims its copy name', () => {
  const returns = run(
    [at('Doe_Jane_(ABC)_SAAR_copy_02.pdf')],
    [request('r1', 'jane.doe@example.test', {status: 'closed'})]
  );
  assert.equal(returns.size, 0);
});

test('a name matching two open requests is listed as "Matches more than one request"', () => {
  const [row] = run(
    [at('Doe_Jane_(ABC)_SAAR_copy_02.pdf')],
    [request('r1', 'jane.doe@example.test'), request('r2', 'jane.doe2@example.test', {})]
  ).values();
  assert.ok(row);
  assert.deepEqual(row.requestIds, ['r1', 'r2']);
  assert.match(syncSaarReturnDetail(row), /^Matches more than one request: /);
});

test('a copy whose form could not be read stays with SAAR Requests, marked unreadable', () => {
  const name = 'Doe_Jane_(ABC)_SAAR_copy_02.pdf',
    file = at(name);
  const failed = run([file], [request('r1', 'jane.doe@example.test')], {[file.path]: digest()});
  assert.equal(failed.get(file.path.toUpperCase())?.form, 'unreadable');
  // The browser-folder scan never reads form fields, so a missing read there is "not read", not a failure.
  const browser = run([file], [request('r1', 'jane.doe@example.test')], {[file.path]: digest()}, [], false);
  assert.equal(browser.get(file.path.toUpperCase())?.form, 'not-read');
  assert.match(
    syncSaarReturnDetail({requests: ['Doe, Jane (ABC)'], how: 'copy-name', form: 'unreadable'}),
    /Could not read the form/
  );
  const refused = run([], [request('r1', 'jane.doe@example.test')], {}, [file]);
  assert.equal(refused.get(file.path.toUpperCase())?.form, 'unreadable');
  const read = run([file], [request('r1', 'jane.doe@example.test')], {
    [file.path]: digest({saarFields: {fillable: true, email: 'jane.doe@example.test'}})
  });
  assert.equal(read.get(file.path.toUpperCase())?.form, 'email-matches');
});

test('the same bytes as a stored copy match only files Sync would otherwise offer for REWORK', () => {
  const stored = request('r1', 'jane.doe@example.test', {
      copies: [
        {
          filename: '02.pdf',
          sha256: sha('b'),
          received: '2026-12-02',
          receivedBy: 'Synthetic Operator',
          signedStages: []
        }
      ]
    }),
    badName = at('Doe_Jane_SAAR.pdf'),
    canonical = at('Doe_Jane_(ABC)_GEN_SAAR_01DEC2026.pdf'),
    returns = run([badName, canonical], [stored], {
      [badName.path]: digest({pdfSha256: sha('b')}),
      [canonical.path]: digest({pdfSha256: sha('b')})
    });
  assert.deepEqual([...returns.keys()], [badName.path.toUpperCase()]);
  assert.equal(returns.get(badName.path.toUpperCase())?.how, 'hash');
});

test('matching reads nothing: no file, share, launcher or template request is made', () => {
  let digestCalls = 0;
  syncSaarReturns({
    evidence: [at('Doe_Jane_(ABC)_SAAR_copy_02.pdf')],
    rejected: [],
    requests: [request('r1', 'jane.doe@example.test')],
    templateNames: [],
    rootName: 'Root',
    inSaarArchive: () => false,
    formsChecked: true,
    digest: () => {
      digestCalls++;
      return undefined;
    }
  });
  assert.equal(digestCalls, 1, 'only the digest this Sync already holds is consulted');
  assert.doesNotMatch(returnsModule, /fetch\(|portableRequest|portableFile|readSaarTemplates|infrastructure\//);
  // Sync passes only the in-memory digests and the template names SAAR Requests already read.
  assert.match(
    page,
    /syncSaarReturns\(\{evidence:scanResult\.evidence,rejected:scanResult\.rejected,requests:sourceSystem\.saarRequests\?\?\[\],templateNames:heldSaarTemplateNames\(sourceSystem\.id\),rootName:h\.name,digest:item=>syncDigests\.current\.find\(item\),inSaarArchive:insidePermanentSaarArchive,formsChecked:isPortableRoot\(h\)\}\)/
  );
});

test('Sync keeps matched files out of REWORK, ARCHIVE, the Document Renamer and automatic renames', () => {
  assert.match(
    page,
    /const notSaarReturn=\(candidate:\{path:string\}\)=>!saarReturns\.has\(scanPathKey\(candidate\.path\)\);/
  );
  // Every REWORK source (invalid ZIPs, new-user corrections, misnamed PDFs, refused files) and the ARCHIVE duplicates.
  assert.match(page, /\]\.filter\(notSaarReturn\),archiveCandidates=distinctByPath\(duplicateCandidates\)/);
  assert.match(page, /duplicateCandidates=duplicateArchiveCandidates\([^;]*?h\.name\)\.filter\(notSaarReturn\),/);
  assert.match(
    page,
    /!normalizationCollisionPaths\.has\(scanPathKey\(item\.path\)\)&&!saarReturns\.has\(scanPathKey\(item\.path\)\)&&\/\\\.pdf\$\/i\.test\(item\.filename\)&&documentNeedsFilenameNormalization/
  );
  assert.match(
    page,
    /entry\.target\.toUpperCase\(\)!==entry\.item\.filename\.toUpperCase\(\)&&!saarReturns\.has\(scanPathKey\(entry\.item\.path\)\)/
  );
  // Matches are worked out again after Sync's rescans, before the REWORK list is built.
  assert.match(page, /saarReturns=saarReturnsNow\(\);const notSaarReturn=/);
  assert.match(page, /saarRequestReturns\.length\|\|/);
});

test('the review lists them unticked under "Belongs to an open SAAR request"; REWORK preselection is unchanged', () => {
  assert.match(review, /<strong>Belongs to an open SAAR request<\/strong>/);
  assert.match(
    review,
    /<input type="checkbox" checked=\{false\} disabled readOnly aria-label="Leave for SAAR Requests"\/>/
  );
  assert.match(review, /Leave for SAAR Requests ·/);
  assert.match(review, /pending\.reworkCandidates\.filter\(candidate=>shouldPreselectRework\(candidate\.reason\)\)/);
});

test('blank-form names come only from what SAAR Requests already read; Sync reads such a form while it has the bytes', () => {
  const requests = readSource(new URL('../app/components/SaarRequests.tsx', import.meta.url), 'utf8');
  assert.match(
    requests,
    /rememberSaarTemplateNames\(system\.id,read\.templates\.map\(template=>template\.filename\)\);/
  );
  assert.match(
    page,
    /filenameMatchesKind\(withoutReworkMarker\(cleanName\),'SAAR'\)\|\|isHeldSaarTemplateName\(dir\.systemId,cleanName\)/
  );
});
