import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';
import {documentOnlyUsers} from '../app/application/document-only-users.ts';
import {reworkNameOnlyRejection, reworkNotFiledReason} from '../app/application/scan-rejection.ts';
import {applyConfirmedUserMatches} from '../app/application/sync-user-match-application.ts';
import {identityOrganizationKey} from '../app/application/user-identity-duplicate.ts';
import {possibleExistingUserMatches} from '../app/application/user-match-service.ts';
import {shouldPreselectRework} from '../app/cleanup-utils.ts';
import {organizationFromFolderPath} from '../app/document-renamer-utils.ts';
import {
  evidenceFilenamePassesStorageGate,
  identityFromFilename,
  personFromIncompleteFilename
} from '../app/filename-utils.ts';
import {syncNewUserReviewText} from '../app/sync-review-utils.ts';
import {requiredKinds, statusFor} from '../app/user-status-utils.ts';
import type {UserRecord} from '../app/domain/tracker-models.ts';

// A person named only by PDFs whose file names are not complete. All names are synthetic.
const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
const review = readSource(new URL('../app/components/SyncReview.tsx', import.meta.url), 'utf8');
const guide = readSource(new URL('../app/user-guide/page.tsx', import.meta.url), 'utf8').replace(/\s+/g, ' ');
const inOrg = (name: string, organization = 'ORG') => ({
  filename: name.replace(/^REWORK_/, ''),
  path: `Organizations/${organization}/${name}`
});
type Item = {filename: string; path: string};
const propose = (
  nameOnly: Item[],
  options: {
    evidence?: Item[];
    excluded?: string[];
    proposed?: {last: string; first: string; organization: string}[];
  } = {}
) => {
  let next = 0;
  return documentOnlyUsers(options.evidence ?? [], {
    systemId: 'sys-1',
    newId: () => `n${next++}`,
    organizationOf: (item, identity) => organizationFromFolderPath(item.path, 'Root', identity),
    excluded: key => (options.excluded ?? []).includes(key),
    nameOnly,
    proposed: (options.proposed ?? []).map(item => ({...item, email: ''}))
  });
};
const names = (items: ReturnType<typeof propose>) => items.map(item => `${item.record.last}, ${item.record.first}`);

const incompleteNames = [
  'Doe_Jane_Cyber_Awareness.pdf',
  'Doe_Jane_(ORG)_Certificate_05JAN2025.pdf',
  'Doe_Jane_05JAN2025.pdf',
  'Doe_Jane_(ORG)_DoD_Cyber_Cert_2025.pdf',
  'Doe_Jane_(ORG)_DoD_Cyber_Cert_05JAN2099.pdf',
  'Doe_Jane_SAAR.pdf',
  'Doe, Jane Cyber.pdf',
  'Doe_Jane_M_(ORG)_Cert.pdf',
  'Doe_Jane.pdf',
  'REWORK_Doe_Jane_Cyber.pdf'
];
const junkNames = [
  'Scan0001.pdf',
  'Scan 0001.pdf',
  'Untitled.pdf',
  'Training_Doe_05JAN2025.pdf',
  'ORG_Doe_Jane_Cert.pdf',
  'Jan_Doe_Cert.pdf',
  'May_Jane_Cert.pdf',
  '05JAN2025_Doe_Jane.pdf',
  '8570_Memo_Doe.pdf',
  'DD2875_SAAR.pdf',
  'New Document.pdf',
  'Document_1.pdf',
  'Copy_of_Doe_Jane.pdf',
  'Signed_Agreement.pdf',
  'Final_Version.pdf',
  'IMG_0001.pdf',
  'Meeting_Summary.pdf',
  'Cyber Awareness Certificate.pdf',
  'Doe_Training.pdf',
  'Doe_2025.pdf',
  'Doe_J_Cyber.pdf',
  'Doe-Jane-Cyber.pdf',
  'Doe_Doe_Cyber.pdf',
  'Doe_Jr.pdf',
  'Doe.pdf',
  'Doe_Jane2_Cyber.pdf',
  'REWORK_Scan_Copy.pdf',
  `${'A'.repeat(600)}_Jane.pdf`
];

test('every incomplete name here fails the filename gate, so none of these files is recorded', () => {
  for (const name of [...incompleteNames, ...junkNames])
    assert.equal(evidenceFilenamePassesStorageGate(inOrg(name).filename, 'ORG'), false, name);
});

test('an incomplete name that begins with a Last and First Name proposes that person with nothing recorded', () => {
  for (const name of incompleteNames) {
    const [found, ...others] = propose([inOrg(name)]);
    assert.deepEqual(others, [], name);
    assert.ok(found, name);
    assert.deepEqual([found.record.last, found.record.first, found.record.organization], ['Doe', 'Jane', 'ORG'], name);
    assert.deepEqual(found.record.artifacts, [], name);
    assert.equal(found.record.email, '');
    assert.equal(found.record.middle, '');
    assert.equal(found.record.disabled, false);
    assert.equal(found.emailRequired, false);
    assert.equal(found.filenameOnly, true);
    assert.equal(found.source, `File name only, no document recorded: ${name}`);
    assert.ok(requiredKinds(found.record).includes('SAAR'));
    assert.ok(
      requiredKinds(found.record).every(kind => statusFor(found.record, kind) === 'Missing'),
      name
    );
    assert.match(found.record.extractionProvenance?.identity?.detail ?? '', /the file is not recorded\.$/);
  }
});

test('the name is read without the .pdf ending, and other name shapes are kept', () => {
  assert.deepEqual(personFromIncompleteFilename('Doe_Jane.pdf'), {last: 'Doe', first: 'Jane'});
  assert.deepEqual(personFromIncompleteFilename('Doe_Jane.PDF'), {last: 'Doe', first: 'Jane'});
  assert.deepEqual(personFromIncompleteFilename('Van_Doe_Jane_(ORG)_Cert.pdf'), {last: 'Van Doe', first: 'Jane'});
  assert.deepEqual(personFromIncompleteFilename("O'Doe_Mary-Jane_Cyber.pdf"), {last: "O'Doe", first: 'Mary-Jane'});
  assert.deepEqual(personFromIncompleteFilename('Doe_Jane_Jr_Cyber.pdf'), {last: 'Doe', first: 'Jane'});
  assert.deepEqual(personFromIncompleteFilename('Organizations/ORG/Roe_Sam_Cyber.pdf'), {last: 'Roe', first: 'Sam'});
});

test('names that are not plainly a person propose nobody', () => {
  for (const name of junkNames) {
    assert.equal(personFromIncompleteFilename(inOrg(name).filename), undefined, name);
    assert.deepEqual(propose([inOrg(name)]), [], name);
  }
});

test('the organization in the name position proposes nobody, whichever folder or tag names it', () => {
  assert.deepEqual(propose([inOrg('Sample_Doe_Jane_Cert.pdf', 'Sample')]), []);
  assert.deepEqual(propose([inOrg('Doe_Sample_Cert.pdf', 'Sample')]), []);
  assert.deepEqual(propose([inOrg('Sample_Doe_(Sample)_Cert.pdf', 'ORG')]), []);
  assert.deepEqual(names(propose([inOrg('Sample_Jane_Cert.pdf', 'ORG')])), ['Sample, Jane']);
});

test('the stricter reader leaves the reader used for complete names as it was', () => {
  assert.deepEqual(identityFromFilename('Training_Doe_(ORG)_DoD_Cyber_Cert_05JAN2025.pdf'), {
    last: 'Training',
    first: 'Doe'
  });
  assert.deepEqual(identityFromFilename('Doe_Jane.pdf'), {last: 'Doe', first: 'Jane.pdf'});
  assert.equal(identityFromFilename('Cyber Awareness Certificate.pdf'), undefined);
});

test('several incomplete files of one person give one proposal that names them', () => {
  const files = [
      'Doe_Jane_Cyber.pdf',
      'REWORK_Doe_Jane_AUP.pdf',
      'doe_jane_05JAN2025.pdf',
      'Doe_Jane_Memo.pdf',
      'Doe_Jane.pdf'
    ],
    found = propose(files.map(name => inOrg(name)));
  assert.equal(found.length, 1);
  assert.equal(
    found[0]?.source,
    'File name only, no document recorded: Doe_Jane_Cyber.pdf; REWORK_Doe_Jane_AUP.pdf; doe_jane_05JAN2025.pdf and 2 more'
  );
  assert.deepEqual(names(propose([inOrg('Doe_Jane_Cyber.pdf'), inOrg('Roe_Sam_Cyber.pdf')])), [
    'Doe, Jane',
    'Roe, Sam'
  ]);
});

test('a person with a valid supporting document keeps only the document-based proposal', () => {
  const valid = inOrg('Doe_Jane_(ORG)_DoD_Cyber_Cert_05JAN2025.pdf');
  assert.equal(evidenceFilenamePassesStorageGate(valid.filename, 'ORG'), true);
  const found = propose([inOrg('Doe_Jane_Cyber.pdf'), inOrg('Roe_Sam_Cyber.pdf')], {evidence: [valid]});
  assert.deepEqual(names(found), ['Doe, Jane', 'Roe, Sam']);
  assert.equal(found[0]?.record.artifacts.length, 1);
  assert.equal(found[0]?.filenameOnly, undefined);
  assert.equal(found[0]?.source, `Supporting evidence: ${valid.filename}`);
  assert.equal(found[1]?.filenameOnly, true);
});

test('an existing, already proposed, colliding or deleted identity is not proposed from a file name', () => {
  const key = identityOrganizationKey('DOE', 'jane', 'org');
  assert.deepEqual(propose([inOrg('Doe_Jane_Cyber.pdf')], {excluded: [key]}), []);
  assert.equal(
    propose([inOrg('Doe_Jane_Cyber.pdf')], {excluded: [identityOrganizationKey('Doe', 'Jane', 'Other')]}).length,
    1
  );
  assert.match(
    page,
    /\[existingIdentityScopes,proposedNewUserScopes,collisionIdentityScopes,notProposedScopes\]\.some\(/,
    'the four scopes reach the one excluded callback'
  );
});

test('a file outside an organization folder proposes nobody', () => {
  for (const path of ['Doe_Jane.pdf', 'Organizations/Doe_Jane.pdf', 'Organizations/ORG Incoming/Doe_Jane.pdf'])
    assert.deepEqual(propose([{filename: 'Doe_Jane.pdf', path}]), [], path);
  assert.equal(propose([{filename: 'Doe_Jane.pdf', path: 'Organizations\\ORG\\Doe_Jane.pdf'}]).length, 1);
});

test('a proposal from a file name gets the same possible-match check as any other', () => {
  const [found] = propose([inOrg('Doe_Jane_Cyber.pdf')]),
    existing = (last: string, first: string) => ({
      id: 'u1',
      last,
      first,
      organization: 'ORG',
      email: 'jane.doe@example.test',
      disabled: false,
      accountStatus: undefined
    });
  assert.ok(found);
  assert.equal(possibleExistingUserMatches(found.record, [existing('Jane', 'Doe')]).length, 1);
  assert.equal(possibleExistingUserMatches(found.record, [existing('Doe', 'Jayne')]).length, 1);
  assert.deepEqual(possibleExistingUserMatches(found.record, [existing('Roe', 'Sam')]), []);
  assert.match(
    page,
    /proposed:newUsers\.map\(item=>item\.record\),[^;]*scopes\.has\(key\)\)\}\)\);for\(const item of newUsers\)\{const possibleMatches=possibleExistingUserMatches\(item\.record,sourceUsers\)/
  );
});

test('a name that resembles another person proposed in the same Sync is held back', () => {
  assert.deepEqual(names(propose([inOrg('Doe_Jane_Cyber.pdf'), inOrg('Jane_Doe_Cyber.pdf')])), ['Doe, Jane']);
  assert.deepEqual(names(propose([inOrg('Doe_Jane_Cyber.pdf'), inOrg('Doe_Jane_Cyber.pdf', 'Other')])), ['Doe, Jane']);
  assert.deepEqual(
    propose([inOrg('Jane_Doe_Cyber.pdf')], {proposed: [{last: 'Doe', first: 'Jane', organization: 'ORG'}]}),
    []
  );
  assert.deepEqual(
    propose([inOrg('Jane_Doe_Cyber.pdf')], {evidence: [inOrg('Doe_Jane_(ORG)_DoD_Cyber_Cert_05JAN2025.pdf')]}).map(
      item => item.filenameOnly
    ),
    [undefined]
  );
});

test('the role comes from the incomplete names, as it does for documents', () => {
  assert.deepEqual(propose([inOrg('Doe_Jane_Cyber.pdf')])[0]?.record.roles, ['General']);
  const [privileged] = propose([inOrg('Doe_Jane_PRIV_Training.pdf')]),
    [agent] = propose([inOrg('Doe_Jane_DTA.pdf')]);
  assert.deepEqual(privileged?.record.roles, ['Privileged']);
  assert.deepEqual(agent?.record.privilegedTypes, ['DTA']);
});

test('matching a file-name proposal to an existing user renames and records nothing', async () => {
  const [found] = propose([inOrg('Doe_Jane_Cyber.pdf')]);
  assert.ok(found);
  const existing: UserRecord = {...found.record, id: 'u1', first: 'Jayne'},
    result = await applyConfirmedUserMatches({
      items: [{...found, matchToUserId: 'u1'}],
      users: [existing],
      approved: [],
      reworkPaths: [],
      emailAccepted: () => true,
      relabel: async previous => ({
        moves: previous.artifacts.map(before => ({before, after: before})),
        issues: []
      })
    });
  assert.deepEqual(result.moves, []);
  assert.deepEqual(result.candidates, []);
  assert.deepEqual(result.failures, []);
  assert.deepEqual(result.older, []);
});

test('the review line says what a file-name proposal holds', () => {
  const [found] = propose([inOrg('Doe_Jane_Cyber.pdf')]);
  assert.ok(found);
  assert.equal(
    syncNewUserReviewText(found),
    'This person comes from a file name only. SAAR, Official Email and all documents are Missing. The named file is not recorded: rename it to Last_First_(ORG)_Document_DDMMMYYYY and run Sync again. Choosing an existing user record here renames and records nothing · Role: General · 0 evidence files matched'
  );
  assert.match(syncNewUserReviewText({...found, filenameOnly: undefined}), /^Supporting evidence created this record/);
});

test('a REWORK file refused for its name alone has its own reason and its own list', () => {
  const nameOnly = reworkNotFiledReason(false),
    notFiled = reworkNotFiledReason(true);
  assert.equal(
    nameOnly,
    'REWORK file name still incomplete: the file keeps its REWORK marker and is not recorded, because the name after REWORK_ does not follow Last_First_(ORG)_Document_DDMMMYYYY.'
  );
  assert.equal(
    notFiled,
    'REWORK correction not filed: The corrected evidence keeps its REWORK marker because it could not be filed during this Sync.'
  );
  assert.equal(reworkNameOnlyRejection(nameOnly), true);
  assert.equal(reworkNameOnlyRejection(notFiled), false);
  assert.equal(reworkNameOnlyRejection('The PDF is encrypted or unreadable.'), false);
  assert.match(page, /reason:reworkNotFiledReason\(evidenceFilenamePassesStorageGate\(item\.filename,/);
  assert.match(review, /reworkNameFiles=rejectedFiles\.filter\(item=>reworkNameOnlyRejection\(item\.reason\)\)/);
  assert.match(review, /otherRejectedFiles=rejectedFiles\.filter\(item=>!reworkNameOnlyRejection\(item\.reason\)\)/);
  assert.match(review, /rejectedIssuePage=paginateItems\(otherRejectedFiles,issuePage\)/);
  assert.match(review, /REWORK Files With Incomplete Names/);
  assert.match(review.replace(/\s+/g, ' '), /These files were refused for their names, not their contents\./);
});

test('Rework rows for an incomplete PDF name start unticked', () => {
  assert.equal(
    shouldPreselectRework(
      'Recognized as DoD Cyber Cert, but the filename does not follow the required format Last_First_(ORG)_Document_DDMMMYYYY.'
    ),
    false
  );
  assert.equal(shouldPreselectRework('Unidentified PDF: the filename does not name a supported document type.'), false);
  assert.equal(shouldPreselectRework('Invalid ZIP filename: extract its PDF for correction.'), true);
});

test('Sync reads the people from every incomplete PDF, REWORK ones included, and the guide says so', () => {
  assert.match(page, /nameOnly:incompletePdfs\.filter\(item=>!saarReturns\.has\(scanPathKey\(item\.path\)\)\)/);
  assert.match(
    page,
    /incompletePdfs=scanResult\.evidence\.filter\(item=>!insidePermanentSaarArchive\(item\.path\)&&!normalizationCollisionPaths\.has\(scanPathKey\(item\.path\)\)&&pdfFilenameNeedsRework\(/
  );
  assert.match(
    page,
    /incompleteActivePdfCorrections=incompletePdfs\.filter\(item=>!insideOrganizationRework\(item\.path\)\)/
  );
  assert.match(
    guide,
    /A PDF in an organization folder whose name is not complete, but begins with a Last and First Name/
  );
  assert.match(guide, /Rework Corrections rows for an incomplete PDF name start unticked\./);
  assert.match(guide, /are marked REWORK in their organization folder when you select them there\./);
});
