import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';
import {documentOnlyUsers, newUserPossibleMatches} from '../app/application/document-only-users.ts';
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
import {withoutReworkMarker} from '../app/rework-marker.ts';
import {syncNewUserReviewText} from '../app/sync-review-utils.ts';
import {requiredKinds, statusFor} from '../app/user-status-utils.ts';
import type {UserRecord} from '../app/domain/tracker-models.ts';

// A person named only by PDFs whose file names are not complete. All names are synthetic.
const page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
const review = readSource(new URL('../app/components/SyncReview.tsx', import.meta.url), 'utf8');
const identityReview = readSource(new URL('../app/components/SyncIdentityReview.tsx', import.meta.url), 'utf8');
const summary = readSource(new URL('../app/executive-summary.ts', import.meta.url), 'utf8');
const guide = readSource(new URL('../app/user-guide/page.tsx', import.meta.url), 'utf8').replace(/\s+/g, ' ');
const inOrg = (name: string, organization = 'ORG') => ({
  filename: withoutReworkMarker(name),
  path: `Organizations/${organization}/${name}`
});
type Item = {filename: string; path: string};
const propose = (
  nameOnly: Item[],
  options: {
    evidence?: Item[];
    excluded?: string[];
    proposed?: {last: string; first: string; organization: string}[];
    organizations?: string[];
  } = {}
) => {
  let next = 0;
  return documentOnlyUsers(options.evidence ?? [], {
    systemId: 'sys-1',
    newId: () => `n${next++}`,
    organizationOf: (item, identity) => organizationFromFolderPath(item.path, 'Root', identity),
    excluded: key => (options.excluded ?? []).includes(key),
    nameOnly,
    proposed: (options.proposed ?? []).map(item => ({...item, email: ''})),
    organizations: options.organizations ?? []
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
  'REWORK_Doe_Jane_Cyber.pdf',
  // A recognised type and a full past date, refused all the same: no tag, another tag, a one-digit day.
  'Doe_Jane_DoD_Cyber_Cert_05JAN2025.pdf',
  'Doe_Jane_(Other)_DoD_Cyber_Cert_05JAN2025.pdf',
  'Doe_Jane_(ORG)_DoD_Cyber_Cert_5JAN2025.pdf',
  // The complete form, refused for its future date.
  'Doe_Jane_(ORG)_GEN_SAAR_01JAN2099.pdf',
  // Every spelling of the REWORK marker, and a repeated one.
  'Rework Doe_Jane_Cyber.pdf',
  'REWORK-Doe_Jane.pdf',
  'REWORK_REWORK_Doe_Jane.pdf',
  'Doe_Jane_x.pdf',
  'Doe_Jane_Refresher_Training.pdf',
  // Names the app recognises as a SAAR, a DoD Cyber Cert or a User Agreement, and plural document words.
  'Doe_Jane_DD_Form_2875.pdf',
  'Doe_Jane_DoW_Cyber.pdf',
  'Doe_Jane_System_Authorization_Access_Request.pdf',
  'Doe_Jane_Combined_Agreement.pdf',
  'Doe_Jane_Certs.pdf',
  'Doe_Jane_Certificates.pdf',
  'Doe_Jane_Forms.pdf',
  'Doe_Jane_SAARs.pdf',
  'Doe_Jane_OPSEC.pdf',
  'Doe_Jane_redo.pdf',
  // A course name the app does not know, beside a document word, a part with a digit or text in parentheses.
  'Doe_Jane_Phishing_Training.pdf',
  'Doe_Jane_(ORG)_Phishing_Course.pdf',
  'Doe_Jane_PII_Training.pdf',
  'Doe_Jane_IA_Training.pdf',
  'Doe_Jane_Ethics_Training_05JAN2025.pdf',
  'Doe_Jane_Admin_Cert.pdf',
  'Doe_Jane_Sec+_Cert.pdf',
  'Doe_Jane_Ethics_2025.pdf',
  'Doe_Jane_Ethics (1).pdf',
  'Doe_Jane_A_B_Cyber.pdf',
  'Doe_Jane_CompTIA_Security_Plus.pdf',
  // Parentheses where the organization tag goes, directly after the name or its initial.
  'Doe_Jane_(ORG)_Phishing.pdf',
  'Doe_Jane_M_(ORG)_Phishing.pdf'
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
  // Two-word titles.
  'Network_Diagram.pdf',
  'Cover_Sheet.pdf',
  'Insider_Threat.pdf',
  'Derivative_Classification.pdf',
  'Derivative_Classification_05JAN2025.pdf',
  'Non_Disclosure_Agreement.pdf',
  'Non_Disclosure.pdf',
  'Risk_Assessment.pdf',
  'Password_Reset.pdf',
  'Site_Survey.pdf',
  'Travel_Voucher.pdf',
  'Monday_Tuesday.pdf',
  'NDA_Doe.pdf',
  'Privacy_Act.pdf',
  'Network_Plus.pdf',
  'Position_Description.pdf',
  'Background_Check.pdf',
  'Appointment_Orders.pdf',
  'Fax_Cover.pdf',
  'Read_Me.pdf',
  'Microsoft_Word.pdf',
  'Print_Job.pdf',
  'Project_Plan.pdf',
  'Quarterly_Review.pdf',
  'Kickoff_Agenda.pdf',
  // Unknown words after the name with no document word, digit or parenthesis beside them: a longer name or a title.
  'Derivative Classification Cert Doe.pdf',
  'Doe_Mary_Jane.pdf',
  'Doe_Jane_Roe.pdf',
  'Mc_Sample_Lee.pdf',
  'Mc_Doe_Jane.pdf',
  'Doe_Jane_Roe_Sam.pdf',
  'Doe_Jane_Overviewx.pdf',
  // A name suffix or a month beside an unknown word does not make the name plain.
  'Doe_Mary_Jane_Jr.pdf',
  'Doe_Mary_Jane_III.pdf',
  'Doe_Jane_Roe_Jan.pdf',
  // A name suffix in the name position.
  'Doe_Jr_Jane.pdf',
  'Doe_III_Jane.pdf',
  // A document word inside a hyphenated name word.
  'Insider-Threat_Awareness-Course.pdf',
  'Sec-Plus_Voucher-Code.pdf',
  'Network-Plus_Jane_Cert.pdf',
  'Doe_Jane-Training_Cert.pdf',
  // More two-word titles.
  'Help_Desk.pdf',
  'Team_Photo.pdf',
  'Lunch_Menu.pdf',
  'Parking_Pass.pdf',
  'Phone_Tree.pdf',
  'Building_Map.pdf',
  'Welcome_Packet.pdf',
  'Staff_Directory.pdf',
  'Emergency_Contacts.pdf',
  'Lastname_Firstname.pdf',
  // A surname that is not one word after its prefixes, and an unclosed parenthesis.
  'Roe Doe, Jane.pdf',
  'Doe_Jane_(ORG.pdf',
  `${'A'.repeat(600)}_Jane.pdf`,
  // A title word that refuses a name is not a document word after one, and parentheses elsewhere excuse nothing.
  'Welcome Aboard Packet.pdf',
  'Sample Unit Staff Roster.pdf',
  'Holiday Party Flyer (final).pdf',
  'Happy Birthday Jane (card).pdf'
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
    // The saved provenance names the file as it is on disk, REWORK marker included.
    for (const field of ['identity', 'organization', 'accountType'] as const)
      assert.equal(found.record.extractionProvenance?.[field]?.filename, name, `${name} ${field}`);
  }
});

test('a file in a document-type folder of the organization proposes its person too', () => {
  const found = propose([{filename: 'Doe_Jane.pdf', path: 'Organizations/ORG/DoD Cyber Cert/REWORK-Doe_Jane.pdf'}]);
  assert.deepEqual(names(found), ['Doe, Jane']);
  assert.equal(found[0]?.record.organization, 'ORG');
  assert.equal(found[0]?.source, 'File name only, no document recorded: REWORK-Doe_Jane.pdf');
});

test('the role provenance names the file that marked the account privileged', () => {
  const [found] = propose([inOrg('Doe_Jane_notes.pdf'), inOrg('REWORK_Doe_Jane_PRIV.pdf')]),
    provenance = found?.record.extractionProvenance;
  assert.deepEqual(found?.record.roles, ['Privileged']);
  assert.equal(provenance?.identity?.filename, 'Doe_Jane_notes.pdf');
  assert.equal(provenance?.accountType?.filename, 'REWORK_Doe_Jane_PRIV.pdf');
  assert.equal(
    provenance?.accountType?.detail,
    'Privileged account role inferred from this file name, which the file name check refused.'
  );
  const [general] = propose([inOrg('Doe_Jane_notes.pdf'), inOrg('Doe_Jane_Cyber.pdf')]);
  assert.equal(
    general?.record.extractionProvenance?.accountType?.detail,
    "General account role: none of this person's 2 refused file names marks a privileged account."
  );
  assert.equal(
    propose([inOrg('Doe_Jane_notes.pdf')])[0]?.record.extractionProvenance?.accountType?.detail,
    'General account role: this file name does not mark a privileged account.'
  );
});

test('the name is read without the .pdf ending, and other name shapes are kept', () => {
  assert.deepEqual(personFromIncompleteFilename('Doe_Jane.pdf'), {last: 'Doe', first: 'Jane'});
  assert.deepEqual(personFromIncompleteFilename('Doe_Jane.PDF'), {last: 'Doe', first: 'Jane'});
  assert.deepEqual(personFromIncompleteFilename('Van_Doe_Jane_(ORG)_Cert.pdf'), {last: 'Van Doe', first: 'Jane'});
  assert.deepEqual(personFromIncompleteFilename("O'Doe_Mary-Jane_Cyber.pdf"), {last: "O'Doe", first: 'Mary-Jane'});
  assert.deepEqual(personFromIncompleteFilename('Doe_Jane_Jr_Cyber.pdf'), {last: 'Doe', first: 'Jane'});
  assert.deepEqual(personFromIncompleteFilename('Organizations/ORG/Roe_Sam_Cyber.pdf'), {last: 'Roe', first: 'Sam'});
});

test('a surname prefix joins the next word, with or without an organization tag', () => {
  const vanDoe = {last: 'Van Doe', first: 'Jane'};
  assert.deepEqual(personFromIncompleteFilename('Van_Doe_Jane_Cyber.pdf'), vanDoe);
  assert.deepEqual(personFromIncompleteFilename('Van_Doe_Jane.pdf'), vanDoe);
  assert.deepEqual(personFromIncompleteFilename('Van Doe, Jane Cyber.pdf'), vanDoe);
  assert.deepEqual(personFromIncompleteFilename('St_Doe_Jane_Refresher.pdf'), {last: 'St Doe', first: 'Jane'});
  assert.deepEqual(personFromIncompleteFilename('De_La_Doe_Jane_Cert.pdf'), {last: 'De La Doe', first: 'Jane'});
  // With only two words the first is the Last Name, as in every other file name.
  assert.deepEqual(personFromIncompleteFilename('Van_Doe.pdf'), {last: 'Van', first: 'Doe'});
  assert.deepEqual(names(propose([inOrg('Van_Doe_Jane_Cyber.pdf')])), ['Van Doe, Jane']);
});

test('what follows the name must be known from file names', () => {
  for (const name of [
    'Doe_Jane_M_Cyber.pdf',
    'Doe_Jane_M._Cyber.pdf',
    'Doe_Jane_Cyber-Awareness_2025.pdf',
    'Doe_Jane (1).pdf',
    'Doe_Jane_(ORG)_(copy)_Cert.pdf',
    'Doe_Jane_Jan_2025.pdf',
    'Doe_Jane_V_Cert.pdf'
  ])
    assert.deepEqual(personFromIncompleteFilename(name), {last: 'Doe', first: 'Jane'}, name);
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

test('an organization of two words, or another organization of the system, is not a person', () => {
  // The two names together are the folder or the tag.
  assert.deepEqual(propose([inOrg('Sample_Unit_cert.pdf', 'Sample Unit')]), []);
  assert.deepEqual(propose([inOrg('Unit_Sample_cert.pdf', 'Sample Unit')]), []);
  assert.deepEqual(propose([inOrg('Sample_Unit_(Sample Unit)_cert.pdf')]), []);
  assert.deepEqual(names(propose([inOrg('Sample_Jane_cert.pdf', 'Sample Unit')])), ['Sample, Jane']);
  // An organization of a user in the system, or of a person already proposed, in a name position.
  assert.deepEqual(names(propose([inOrg('ORGTWO_Doe.pdf')])), ['ORGTWO, Doe']);
  assert.deepEqual(propose([inOrg('ORGTWO_Doe.pdf')], {organizations: ['OrgTwo']}), []);
  assert.deepEqual(propose([inOrg('Doe_ORGTWO.pdf')], {organizations: ['ORGTWO']}), []);
  assert.deepEqual(propose([inOrg('Sample_Unit_cert.pdf')], {organizations: ['Sample Unit']}), []);
  assert.deepEqual(
    propose([inOrg('ORGTWO_Doe.pdf')], {proposed: [{last: 'Roe', first: 'Sam', organization: 'ORGTWO'}]}),
    []
  );
  assert.deepEqual(names(propose([inOrg('Doe_Jane.pdf')], {organizations: ['ORGTWO', 'ORG', '']})), ['Doe, Jane']);
  assert.match(page, /organizations:sourceUsers\.map\(user=>user\.organization\)/);
  assert.match(
    guide,
    /when a name word has a digit, has one letter, is a document word, month, weekday or name suffix the app knows, or holds between hyphens or apostrophes a document word or weekday of three letters or more;/
  );
  // A weekday counts beside an unknown word, as the guide says; a month or a name suffix does not.
  assert.deepEqual(names(propose([inOrg('Doe_Jane_Roe_Monday.pdf')])), ['Doe, Jane']);
  assert.match(
    guide,
    /when a name, or the two names together, is the organization folder that holds the file or the organization tag in the file name; when the two names together are the organization of a user in the system or of a person proposed in the same Sync, or one name is, unless that name is written with small letters and the organization is not written the same way \(Ng beside the organization NG is read as a person\); when the two names together are the first two words of any of these organizations that has three words or more; or when the name resembles another person proposed in the same Sync\./
  );
});

test('an organization of three words or more in the name position is not a person', () => {
  assert.deepEqual(propose([inOrg('Sample_Unit_East_Training.pdf', 'Sample Unit East')]), []);
  assert.deepEqual(propose([inOrg('Sample_Systems_Group_SAAR.pdf')], {organizations: ['Sample Systems Group']}), []);
  assert.deepEqual(propose([inOrg('Sample_Unit_cert.pdf')], {organizations: ['Sample Unit, Inc']}), []);
  assert.deepEqual(propose([inOrg('Sample_Unit_(Sample Unit East)_cert.pdf')]), []);
  assert.deepEqual(
    propose([inOrg('Sample_Unit_cert.pdf')], {
      proposed: [{last: 'Roe', first: 'Sam', organization: 'Sample Unit East'}]
    }),
    []
  );
  // One name of such an organization, or its last two words, can still be a person.
  assert.deepEqual(names(propose([inOrg('Sample_Jane_cert.pdf', 'Sample Unit East')])), ['Sample, Jane']);
  assert.deepEqual(names(propose([inOrg('Unit_East_cert.pdf', 'Sample Unit East')])), ['Unit, East']);
});

test('a person whose name has the letters of another organization is still proposed when written as a name', () => {
  const withOrganizations = (name: string, ...organizations: string[]) =>
    names(propose([inOrg(name)], {organizations: ['ORG', ...organizations]}));
  assert.deepEqual(withOrganizations('Ng_Jane_SAAR.pdf', 'NG'), ['Ng, Jane']);
  assert.deepEqual(withOrganizations('Doe_Ed_SAAR.pdf', 'ED'), ['Doe, Ed']);
  assert.deepEqual(withOrganizations('Doe_Jane_SAAR.pdf', 'DOE'), ['Doe, Jane']);
  // Written as the organization is, or all in capitals, the word is taken as the organization.
  assert.deepEqual(withOrganizations('NG_Jane_SAAR.pdf', 'NG'), []);
  assert.deepEqual(withOrganizations('NG_JANE_SAAR.pdf', 'Ng'), []);
  assert.deepEqual(withOrganizations('Doe_Jane_SAAR.pdf', 'Doe'), []);
  assert.deepEqual(withOrganizations('Doe_ED_SAAR.pdf', 'ED'), []);
  // The file's own folder and tag refuse a name however it is written.
  assert.deepEqual(propose([inOrg('Ng_Jane_SAAR.pdf', 'NG')]), []);
  assert.deepEqual(propose([inOrg('Doe_Ng_(NG)_SAAR.pdf')]), []);
});

test('the organization of a person proposed from another file name is not a person either', () => {
  const person = inOrg('Doe_Jane.pdf', 'Sample Unit'),
    title = inOrg('Sample_Unit_notes.pdf');
  assert.deepEqual(names(propose([person, title])), ['Doe, Jane']);
  assert.deepEqual(names(propose([title, person])), ['Doe, Jane']);
  assert.deepEqual(names(propose([title])), ['Sample, Unit']);
});

test('a hyphenated name with a month or a short word in it is still a person', () => {
  const read = (name: string) => names(propose([inOrg(name)]));
  assert.deepEqual(read('Doe_Min-Jun_SAAR.pdf'), ['Doe, Min-Jun']);
  assert.deepEqual(read('Doe_Jun-Ho_SAAR.pdf'), ['Doe, Jun-Ho']);
  assert.deepEqual(read('Doe_Jan-Erik_SAAR.pdf'), ['Doe, Jan-Erik']);
  assert.deepEqual(read("Doe_Ja'Mar_SAAR.pdf"), ["Doe, Ja'Mar"]);
  assert.deepEqual(read('Doe-May_Jane_SAAR.pdf'), ['Doe-May, Jane']);
  assert.deepEqual(read('No-Roe_Jane_SAAR.pdf'), ['No-Roe, Jane']);
  assert.deepEqual(read('Doe-V_Jane.pdf'), ['Doe-V, Jane']);
  // A document word or weekday of three letters or more between hyphens still refuses the name.
  assert.deepEqual(read('Doe-Page_Jane_SAAR.pdf'), []);
  assert.deepEqual(read('Doe_Jane-Friday_SAAR.pdf'), []);
});

test('an unknown word beside the name keeps the user it may name within reach', () => {
  const existing = (last: string, first: string) => ({
      id: 'u1',
      last,
      first,
      organization: 'ORG',
      email: '',
      disabled: false,
      accountStatus: undefined
    }),
    holds = 'The start of the file name holds every word of this name',
    joined = 'Words at the start of the file name, joined, give this name',
    matched = (name: string, last: string, first: string) => {
      const [found, ...others] = propose([inOrg(name)]);
      assert.ok(found, name);
      assert.deepEqual(others, [], name);
      return newUserPossibleMatches(found, [existing(last, first)]).map(match => [match.reason, match.score]);
    };
  for (const [name, last, first] of [
    ['Mr_Doe_Jane_SAAR.pdf', 'Doe', 'Jane'],
    ['SSgt_Doe_Jane_Cyber_Awareness.pdf', 'Doe', 'Jane'],
    ['CTR_Doe_Jane_Cyber.pdf', 'Doe', 'Jane'],
    ['Phishing_Doe_Jane_Cert.pdf', 'Doe', 'Jane'],
    ['Jane_Mary_Doe_Training.pdf', 'Doe', 'Jane'],
    ['Doe_Roe_Jane_SAAR.pdf', 'Doe', 'Jane'],
    ['Doe_Roe_Jane_SAAR.pdf', 'Roe', 'Jane'],
    ['Jane_Doe_Roe_Training.pdf', 'Roe', 'Jane'],
    ['Doe_Jane_Roe_2026.pdf', 'Roe', 'Jane'],
    ['Doe_Jane_M_Roe_SAAR.pdf', 'Roe', 'Jane']
  ] as const)
    assert.deepEqual(matched(name, last, first), [[holds, 80]], `${name} for ${last}, ${first}`);
  assert.deepEqual(matched('Mc_Doe_Jane_SAAR.pdf', 'McDoe', 'Jane'), [[joined, 80]]);
  assert.deepEqual(matched('Jane_Mc_Doe_SAAR.pdf', 'McDoe', 'Jane'), [[joined, 80]]);
  // Words after the first document word are not name words, and a name with no unknown word beside it is as before.
  assert.deepEqual(matched('Doe_Jane_Training_Roe.pdf', 'Roe', 'Jane'), []);
  assert.deepEqual(matched('Doe_Jane_Phishing_Training.pdf', 'Roe', 'Sam'), []);
  assert.equal(propose([inOrg('Doe_Jane_SAAR.pdf')])[0]?.filenameWords, undefined);
  assert.deepEqual(propose([inOrg('Mr_Doe_Jane_SAAR.pdf'), inOrg('Mr_Doe_Sam_SAAR.pdf')])[0]?.filenameWords, [
    ['Mr', 'Doe', 'Jane'],
    ['Mr', 'Doe', 'Sam']
  ]);
  assert.match(
    guide,
    /For a person proposed from a file name alone, a name whose words are all part of a longer existing name is a possible match too, and so is an existing user whose whole name is found in the two words read as the name and the unknown words right after them, as separate words or joined together\./
  );
});

test('a name shifted by an unknown word is held back when the person it may name is proposed in the same Sync', () => {
  const shifted = ['Mr_Doe_Jane_SAAR.pdf', 'Doe_Roe_Jane_SAAR.pdf', 'Jane_Mary_Doe_Training.pdf'];
  for (const name of shifted) {
    assert.deepEqual(names(propose([inOrg(name), inOrg('Doe_Jane_Cyber.pdf')])), ['Doe, Jane'], name);
    assert.deepEqual(names(propose([inOrg('Doe_Jane_Cyber.pdf'), inOrg(name)])), ['Doe, Jane'], name);
    assert.deepEqual(propose([inOrg(name)], {proposed: [{last: 'Doe', first: 'Jane', organization: 'ORG'}]}), [], name);
    assert.deepEqual(
      propose([inOrg(name)], {evidence: [inOrg('Doe_Jane_(ORG)_DoD_Cyber_Cert_05JAN2025.pdf')]}).map(
        item => item.filenameOnly
      ),
      [undefined],
      name
    );
  }
  // One file with no unknown word after the name is enough for the person to be found, whatever the order.
  assert.deepEqual(
    names(
      propose([inOrg('Mr_Doe_Jane_SAAR.pdf'), inOrg('Doe_Jane_Phishing_Training.pdf'), inOrg('Doe_Jane_Cyber.pdf')])
    ),
    ['Doe, Jane']
  );
  // A course word the app does not know holds nobody back.
  assert.deepEqual(names(propose([inOrg('Doe_Jane_Phishing_Training.pdf'), inOrg('Roe_Sam_Cyber.pdf')])), [
    'Doe, Jane',
    'Roe, Sam'
  ]);
});

test('a longer name beside a document word is read as its first two words, and a longer existing name is offered', () => {
  const read = (name: string) => names(propose([inOrg(name)]));
  assert.deepEqual(read('Doe_Mary_Jane_cert.pdf'), ['Doe, Mary']);
  assert.deepEqual(read('Doe_Mary Jane_cert.pdf'), ['Doe, Mary']);
  assert.deepEqual(read('Smith_Jones_Ann_cert.pdf'), ['Smith, Jones']);
  assert.deepEqual(read('Smith Jones_Ann_AUP.pdf'), ['Smith, Jones']);
  const [found] = propose([inOrg('Doe_Mary_Jane_cert.pdf')]);
  assert.ok(found);
  assert.equal(found.filenameOnly, true);
  for (const [last, first] of [
    ['Doe', 'Mary Jane'],
    ['Doe Mary', 'Jane']
  ] as const)
    assert.equal(
      newUserPossibleMatches(found, [
        {id: 'u1', last, first, organization: 'ORG', email: '', disabled: false, accountStatus: undefined}
      ]).length,
      1,
      `${last}, ${first}`
    );
  assert.match(
    guide,
    /A word after the name that the app does not know from the file names of people&apos;s documents may belong to a longer name or a title, so the file name proposes nobody unless the name is also followed by a word the app takes as naming a person&apos;s document, such as SAAR, Cert, Training or Memo, by a weekday, by a part with a digit \(in parentheses too\), or by parentheses that come directly after the name or its middle initial, where the organization tag goes\. The app reads the first two words as the Last and First Name \(a surname prefix such as Van or St stays with the Last Name when two more words follow\)\. So a longer name, such as <code>Doe_Mary_Jane_Cert<\/code>, is proposed with its first two words only: Doe, Mary\./
  );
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
  // No record is built for the file-name copy of Doe, Jane, so no id is used up between the two proposals.
  assert.deepEqual(
    found.map(item => item.id),
    ['n0', 'n1']
  );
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
  // A folder on the path that is not an organization folder name is refused even when it is given as the organization.
  const inFolder = (organization: string) =>
    documentOnlyUsers([], {
      systemId: 'sys-1',
      newId: () => 'n0',
      organizationOf: () => organization,
      excluded: () => false,
      nameOnly: [{filename: 'Doe_Jane.pdf', path: 'Organizations/ORG/Incoming/Doe_Jane.pdf'}]
    }).length;
  assert.equal(inFolder('Incoming'), 0);
  assert.equal(inFolder('ORG'), 1);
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
    /proposed:newUsers\.map\(item=>item\.record\),[^;]*scopes\.has\(key\)\)\}\)\);for\(const item of newUsers\)\{const possibleMatches=newUserPossibleMatches\(item,sourceUsers\)/
  );
  assert.deepEqual(
    newUserPossibleMatches(found, [existing('Jane', 'Doe'), existing('Doe', 'Jayne'), existing('Roe', 'Sam')]),
    possibleExistingUserMatches(found.record, [
      existing('Jane', 'Doe'),
      existing('Doe', 'Jayne'),
      existing('Roe', 'Sam')
    ])
  );
});

test('a file-name proposal whose two words are part of a longer existing name is a possible match', () => {
  const existing = (id: string, last: string, first: string, organization = 'ORG') => ({
      id,
      last,
      first,
      organization,
      email: '',
      disabled: false,
      accountStatus: undefined
    }),
    users = [
      existing('u1', 'Doe', 'Mary Jane'),
      existing('u2', 'Smith Jones', 'Ann'),
      existing('u3', 'Doe-Roe', 'Jane', 'Other'),
      existing('u4', 'Roe', 'Sam')
    ],
    matched = (name: string) => {
      const [found] = propose([inOrg(name)]);
      assert.ok(found, name);
      return newUserPossibleMatches(found, users).map(match => [match.userId, match.reason, match.score]);
    },
    reason = 'One name holds every word of the other name';
  assert.deepEqual(matched('Doe_Mary_cert.pdf'), [['u1', reason, 80]]);
  assert.deepEqual(matched('Smith_Jones_cert.pdf'), [['u2', reason, 80]]);
  assert.deepEqual(matched('Jones_Ann_cert.pdf'), [['u2', reason, 80]]);
  assert.deepEqual(matched('Doe_Roe_cert.pdf'), [['u3', reason, 76]]);
  assert.deepEqual(matched('Van_Roe_Sam_cert.pdf'), [['u4', reason, 80]]);
  assert.deepEqual(matched('Roe_Lee_cert.pdf'), []);
  // The standard checks did not find these, and a proposal from a document keeps the standard checks only.
  const [found] = propose([inOrg('Doe_Mary_cert.pdf')]);
  assert.ok(found);
  assert.deepEqual(possibleExistingUserMatches(found.record, users), []);
  assert.deepEqual(newUserPossibleMatches({...found, filenameOnly: undefined}, users), []);
  // A possible match must be resolved by the operator before the proposal can be applied.
  assert.match(review, /confirmedNewUser:item\.confirmedNewUser\?\?!item\.possibleMatches\?\.length/);
});

test('a proposal from a file name starts unticked, so nobody is added without a deliberate tick', () => {
  assert.match(review, /pending\.newUsers\.map\(item=>\(\{\.\.\.item,included:!item\.filenameOnly,/);
  assert.match(guide, /A proposal from a file name alone starts unselected/);
  assert.match(
    guide,
    /can propose the same person again, still unselected; this includes a person you added and later deleted\./
  );
  assert.match(guide, /That word list is not complete, so check each of these proposals before you select it\./);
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
    'This person comes from a file name only. SAAR, Official Email and all documents are Missing. No file is recorded for this person until its name passes the file name check: a name that passes has the form Last_First_(ORG)_Document_DDMMMYYYY, with a document type the app recognises and a date that is not in the future. Rename the file, then run Sync again. This proposal starts unselected; select its check box to add the person · Role: General · 0 evidence files matched'
  );
  // The chooser is shown only for a proposal with possible matches, so only then does the line speak of it.
  assert.equal(
    syncNewUserReviewText({...found, possibleMatches: [{userId: 'u1', label: 'Doe, Jayne', reason: 'r', score: 80}]}),
    'This person comes from a file name only. SAAR, Official Email and all documents are Missing. No file is recorded for this person until its name passes the file name check: a name that passes has the form Last_First_(ORG)_Document_DDMMMYYYY, with a document type the app recognises and a date that is not in the future. Rename the file, then run Sync again. This proposal starts unselected; select its check box to add the person. Choosing an existing user record here renames and records nothing · Role: General · 0 evidence files matched'
  );
  assert.equal(syncNewUserReviewText({...found, possibleMatches: []}), syncNewUserReviewText(found));
  assert.match(identityReview, /\{item\.possibleMatches\?\.length&&\(?<label/);
  assert.match(syncNewUserReviewText({...found, filenameOnly: undefined}), /^Supporting evidence created this record/);
});

test('a REWORK file refused for its name alone has its own reason and its own list', () => {
  const nameOnly = reworkNotFiledReason(false),
    notFiled = reworkNotFiledReason(true);
  assert.equal(
    nameOnly,
    'REWORK file name not accepted: the file keeps its REWORK marker and is not recorded, because the name after the marker does not pass the file name check. A name that passes has the form Last_First_(ORG)_Document_DDMMMYYYY, with a document type the app recognises and a date that is not in the future.'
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
  assert.match(review, /REWORK Files Refused For Their Names/);
  assert.doesNotMatch(review, /Incomplete Names|name after REWORK_/);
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
    /A PDF in an organization folder whose name does not pass the file name check, but begins with a Last and First Name/
  );
  assert.match(guide, /In Rework Corrections, a PDF listed only because its name was refused starts unselected/);
  assert.match(guide, /A ZIP with an invalid name starts selected\./);
  assert.match(guide, /are marked REWORK in their organization folder when you select them there\./);
  assert.match(guide, /Files in unaccepted formats are marked REWORK by Sync itself, with no selection\./);
  assert.doesNotMatch(guide, /Files in unaccepted formats are marked the same way/);
});

test('the other sentences about file-name proposals are the ones the operator reads', () => {
  const reviewText = review.replace(/\s+/g, ' '),
    pageText = page.replace(/\s+/g, ' ');
  assert.match(
    summary,
    /'Evidence-driven records discover users from validated SAARs, correctly named supporting evidence, or a name read from a file name that an operator confirms, while clearly marking absent SAARs and email data\.'/
  );
  assert.match(
    reviewText,
    /A PDF whose name does not pass the file name check can propose the person its name begins with; no document is recorded for that person and the proposal starts unselected\./
  );
  assert.match(
    reviewText,
    /A PDF listed here only because its name was refused starts unselected; a ZIP with an invalid name starts selected\./
  );
  assert.match(
    reviewText,
    /The SAAR is not recorded until it is corrected\. A person named at the start of its file name can still be proposed under New Users Found in Documents, with SAAR Missing\./
  );
  assert.match(
    reviewText,
    /These files were refused for their names, not their contents\. Each keeps its REWORK marker and is not added to the records until the name after the marker passes the file name check\. A name that passes has the form Last_First_\(ORG\)_Document_DDMMMYYYY, with a document type the app recognises and a date that is not in the future\. Rename the file, then run Sync again\./
  );
  assert.match(
    pageText,
    /If the person has supporting documents, they are proposed as a new user with SAAR Missing; a refused file name that begins with their name can propose them too\.'/
  );
  assert.match(guide, /One person gives one proposal, however many such files there are\./);
});
