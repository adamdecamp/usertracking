import test from 'node:test';
import assert from 'node:assert/strict';
import {
  analyzeDocumentText,
  applySaarFormFallback,
  buildTrackerFilename,
  documentNeedsFilenameNormalization,
  insideArchiveTree,
  normalizeFilenameOrganization,
  organizationCleanupDirectory,
  organizationFromFolderPath,
  organizationStorageLocation,
  validOrganizationFolderName
} from '../app/document-renamer-utils.ts';
import {canonicalEvidenceFilename} from '../app/filename-utils.ts';

const users = [{first: 'Jacob', last: 'Brown', organization: 'LM', roles: ['General'], privilegedTypes: []}];

test('reads a signed general user agreement and builds the ingest filename', () => {
  const analysis = analyzeDocumentText(
    'GENERAL USER AGREEMENT Name of User: Brown, Jacob Signature Date: 08/26/2026',
    'scan 004.pdf',
    users
  );
  assert.equal(analysis.kind, 'User Agreement');
  assert.equal(analysis.date, '2026-08-26');
  assert.equal(analysis.confidence, 'High');
  assert.equal(buildTrackerFilename(analysis), 'Brown_Jacob_(LM)_User_Agreement_26AUG2026.pdf');
});

test('keeps the first name case for a "Last, First" filename', () => {
  for (const filename of [
    'Brown, Jacob (LM) DoD Cyber Cert 07DEC2026.pdf',
    'Brown, Jacob A (LM) DoD Cyber Cert 07DEC2026.pdf',
    'Brown,Jacob_(LM)_DoD Cyber Cert_07DEC2026.pdf'
  ]) {
    const analysis = analyzeDocumentText('', filename, users, 'LM');
    assert.equal(analysis.first, 'Jacob', filename);
    assert.equal(analysis.confidence, 'High', filename);
    assert.equal(buildTrackerFilename(analysis), 'Brown_Jacob_(LM)_DoD_Cyber_Cert_07DEC2026.pdf', filename);
  }
  const unknown = analyzeDocumentText('', 'Shaw, Vivian (GOV) DoD Cyber Cert 07DEC2026.pdf', [], 'GOV');
  assert.equal(buildTrackerFilename(unknown), 'Shaw_Vivian_(GOV)_DoD_Cyber_Cert_07DEC2026.pdf');
});

test('retains both filename and PDF identities and requires review when they conflict', () => {
  const analysis = analyzeDocumentText(
    'DD FORM 2875 Name of User: Wrong, Person Signature Date: 08/26/2026',
    'Shaw_Vivian_(GOV)_GEN_SAAR_26AUG2026.pdf',
    [],
    'GOV'
  );
  assert.equal(analysis.last, 'Shaw');
  assert.equal(analysis.first, 'Vivian');
  assert.equal(analysis.confidence, 'Review');
  assert.match(analysis.evidence.join(' '), /Filename identity: Shaw, Vivian/);
  assert.match(analysis.evidence.join(' '), /conflicts with PDF identity Wrong, Person/);
  const merged = applySaarFormFallback(analysis, {last: 'Wrong', first: 'Person'}, 'OTHER');
  assert.equal(merged.last, 'Shaw');
  assert.equal(merged.first, 'Vivian');
  assert.equal(merged.organization, 'GOV');
});

test('uses SAAR form identity only when the filename has no usable person identity', () => {
  const analysis = analyzeDocumentText('DD FORM 2875 Signature Date: 08/26/2026', 'uploaded-saar.pdf', [], '');
  const merged = applySaarFormFallback(analysis, {last: 'Shaw', first: 'Vivian'}, 'GOV');
  assert.equal(merged.last, 'Shaw');
  assert.equal(merged.first, 'Vivian');
  assert.equal(merged.organization, 'GOV');
});

test('does not misclassify third-party Security+ credentials as DoD Cyber Awareness', () => {
  const analysis = analyzeDocumentText(
    'CompTIA Security+ This is to certify that Jacob Brown Date Certified: August 26, 2026 Expiration Date: August 26, 2029',
    'certificate.pdf',
    users
  );
  assert.equal(analysis.kind, '');
  assert.equal(buildTrackerFilename(analysis), undefined);
});

test('recognizes Cyber Awareness Challenge certificates and canonicalizes their filename', () => {
  for (const title of [
    'Cyber Awareness Challenge Certificate',
    'Cyber Awareness Certificate',
    'Awareness Challenge Certificate'
  ]) {
    const analysis = analyzeDocumentText(
      `${title} This certifies that Jacob Brown Date of Completion: August 26, 2026`,
      `${title} FY26.pdf`,
      users
    );
    assert.equal(analysis.kind, 'DoD Cyber Cert', title);
    assert.equal(analysis.date, '2026-08-26', title);
    assert.equal(analysis.confidence, 'High', title);
    assert.equal(buildTrackerFilename(analysis), 'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf', title);
  }
});

test('reads a real recipient from a generic Cyber Awareness certificate instead of using its title', () => {
  const analysis = analyzeDocumentText(
    'Cyber Awareness Challenge Certificate Course Name: Cyber Awareness Challenge Recipient Name: Jacob Brown Completion Date: August 26, 2026',
    'Cyber_Awareness_(LM)_DoD_Cyber_Cert_26AUG2026.pdf',
    [],
    'LM'
  );
  assert.equal(analysis.first, 'Jacob');
  assert.equal(analysis.last, 'Brown');
  assert.equal(analysis.confidence, 'High');
  assert.equal(buildTrackerFilename(analysis), 'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf');
});

test('does not derive a person from Cyber Awareness document-title text', () => {
  const analysis = analyzeDocumentText(
    'Cyber Awareness Challenge Certificate Course Name: Cyber Awareness Challenge Completion Date: August 26, 2026',
    'Cyber_Awareness_(LM)_DoD_Cyber_Cert_26AUG2026.pdf',
    [],
    'LM'
  );
  assert.equal(analysis.first, '');
  assert.equal(analysis.last, '');
  assert.equal(analysis.confidence, 'Manual');
});

test('uses the labeled DoD Cyber completion date instead of print and expiration dates', () => {
  const analysis = analyzeDocumentText(
    'Cyber Awareness Challenge Certificate This certifies that Jacob Brown. Printed 09/01/2026. Completion Date: 08/26/2026. Expiration Date: 08/26/2027.',
    'Cyber Awareness Certificate.pdf',
    users
  );
  assert.equal(analysis.kind, 'DoD Cyber Cert');
  assert.equal(analysis.date, '2026-08-26');
  assert.equal(analysis.confidence, 'High');
});

test('does not guess a DoD Cyber date from print metadata or conflicting completion fields', () => {
  const metadata = analyzeDocumentText(
    'Cyber Awareness Challenge Certificate This certifies that Jacob Brown. Printed Date: 09/01/2026.',
    'Cyber Awareness Certificate.pdf',
    users
  );
  assert.equal(metadata.date, '');
  assert.equal(metadata.confidence, 'Manual');
  const ambiguous = analyzeDocumentText(
    'Cyber Awareness Challenge Certificate Jacob Brown Completion Date: 08/26/2026 Completion Date: 08/27/2026.',
    'Cyber Awareness Certificate.pdf',
    users
  );
  assert.equal(ambiguous.date, '');
  assert.equal(ambiguous.confidence, 'Manual');
});

test('canonicalizes legacy General and Privileged agreement names in every organization folder', () => {
  const organizations = [
      'GOV',
      'GDMS',
      'NGC',
      'LM',
      'Boeing',
      'Raytheon',
      'SAIC',
      'Leidos',
      'MITRE',
      'USAF',
      'USN',
      'USA'
    ],
    variants = [
      'Brown_Jacob_(WRONG)_GEN_User_Agreement_26AUG2026.pdf',
      'Brown, Jacob (WRONG) Privileged User Agreement 26AUG2026.pdf',
      'Brown Jacob (WRONG) GEN and PRIV Agreement 26AUG2026.pdf'
    ];
  let checked = 0;
  for (const organization of organizations)
    for (const filename of variants) {
      const path = `${organization}/Users/Brown_Jacob/${filename}`,
        folder = organizationFromFolderPath(path, 'SYSTEM'),
        target = canonicalEvidenceFilename(filename, folder);
      assert.equal(folder, organization);
      assert.equal(target, `Brown_Jacob_(${organization})_User_Agreement_26AUG2026.pdf`, path);
      checked++;
    }
  assert.equal(checked, organizations.length * variants.length);
});

test('reads a full completion date from a privileged training certificate when its filename has only a year', () => {
  const analysis = analyzeDocumentText(
    'DCSA Privileged User Cybersecurity Responsibilities Training Certificate. This certifies that Jacob Brown completed the course. August 26, 2023 Certificate Date.',
    'Brown_Jacob_(LM)_PRIV_User_Training_2023.pdf',
    users
  );
  assert.equal(analysis.kind, 'Privileged User Training Cert');
  assert.equal(analysis.date, '2023-08-26');
  assert.equal(analysis.confidence, 'High');
  assert.equal(buildTrackerFilename(analysis), 'Brown_Jacob_(LM)_Privileged_User_Training_Cert_26AUG2023.pdf');
});

test('uses a complete filename date to auto-select every recognized legacy training rename', () => {
  const cases: [filename: string, kind: string, target: string][] = [
    [
      'Brown_Jacob_(LM)_Responsibilities_26AUG2026.pdf',
      'Privileged User Training Cert',
      'Brown_Jacob_(LM)_Privileged_User_Training_Cert_26AUG2026.pdf'
    ],
    [
      'Brown_Jacob_(LM)_Course_Completion_26AUG2026.pdf',
      'Privileged User Training Cert',
      'Brown_Jacob_(LM)_Privileged_User_Training_Cert_26AUG2026.pdf'
    ],
    ['Brown_Jacob_(LM)_Awareness_26AUG2026.pdf', 'DoD Cyber Cert', 'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf']
  ];
  for (const [filename, kind, target] of cases) {
    const analysis = analyzeDocumentText('', filename, users, 'LM');
    assert.equal(analysis.kind, kind, filename);
    assert.equal(analysis.date, '2026-08-26', filename);
    assert.equal(analysis.confidence, 'High', filename);
    assert.equal(buildTrackerFilename(analysis), target, filename);
  }
});

test('classifies legacy 8570 filenames as the current 8140 certification memo type', () => {
  const analysis = analyzeDocumentText(
    'Certification memorandum Signature Date: 08/26/2026',
    'Brown_Jacob_(LM)_8570_Memo_26AUG2026.pdf',
    users
  );
  assert.equal(analysis.kind, '8140 Cert Memo');
  assert.equal(
    documentNeedsFilenameNormalization(
      'Brown_Jacob_(LM)_8570_Memo_26AUG2026.pdf',
      'Organizations/LM/Brown_Jacob_(LM)_8570_Memo_26AUG2026.pdf',
      'SYSTEM'
    ),
    false
  );
});

test('a SAAR’s filename marker decides its role over the PRIVILEGED label every DD2875 prints', () => {
  const avery = [{first: 'Avery', last: 'Example', organization: 'LM', roles: ['General'], privilegedTypes: []}];
  const form =
    'SYSTEM AUTHORIZATION ACCESS REQUEST (SAAR) DD FORM 2875 Name of User: Example, Avery 14. TYPE OF ACCESS REQUIRED: AUTHORIZED PRIVILEGED Signature Date: 08/26/2026';
  const general = analyzeDocumentText(form, 'Example_Avery_(LM)_GEN_SAAR_26AUG2026.pdf', avery);
  assert.equal(general.role, 'GEN');
  assert.equal(general.privilegedType, '');
  assert.equal(
    buildTrackerFilename(general),
    'Example_Avery_(LM)_GEN_SAAR_26AUG2026.pdf',
    'a General SAAR keeps its General filename'
  );
  const privileged = analyzeDocumentText(form, 'Example_Avery_(LM)_PRIV_DBA_SAAR_26AUG2026.pdf', avery);
  assert.equal(privileged.role, 'PRIV');
  assert.equal(privileged.privilegedType, 'DBA', 'the type named in the filename is kept');
  assert.equal(
    analyzeDocumentText(form, 'scan001.pdf', avery).role,
    'PRIV',
    'with no filename marker the text is still read, as before'
  );
});

test('does not let an 8570 reference inside a SAAR override its filename document type', () => {
  const analysis = analyzeDocumentText(
    'DD FORM 2875 GENERAL USER. Qualification under DoD 8570. Signature Date: 08/26/2026',
    'Brown_Jacob_(LM)_GEN_SAAR_26AUG2026.pdf',
    users
  );
  assert.equal(analysis.kind, 'SAAR');
});

test('requires operator input when a signed date is not labeled', () => {
  const analysis = analyzeDocumentText('GENERAL USER AGREEMENT Jacob Brown 08/26/2026', 'agreement.pdf', users);
  assert.equal(analysis.date, '');
  assert.equal(analysis.confidence, 'Manual');
});

test('builds privileged SAAR names with the account type', () => {
  assert.equal(
    buildTrackerFilename({
      kind: 'SAAR',
      first: 'Ava',
      last: 'Shaw',
      organization: 'GOV',
      date: '2026-08-24',
      role: 'PRIV',
      privilegedType: 'DTA'
    }),
    'Shaw_Ava_(GOV)_PRIV_DTA_SAAR_24AUG2026.pdf'
  );
});

test('uses the organization folder while skipping the managed user-evidence identity folder', () => {
  assert.equal(organizationFromFolderPath('Intelligence Group/certificate.pdf', 'DEFAULT'), 'Intelligence Group');
  assert.equal(organizationFromFolderPath('User Evidence/LM/Brown_Jacob/certificate.pdf', 'DEFAULT'), 'LM');
  assert.equal(
    organizationFromFolderPath('Organizations/GDMS/SAAR/Brown_Jacob_(GDMS)_GEN_SAAR_26AUG2026.pdf', 'DEFAULT'),
    'GDMS'
  );
  assert.equal(
    organizationFromFolderPath(
      'Organizations/GOV/DoD Cyber Cert/Brown_Jacob_(GOV)_DoD_Cyber_Cert_26AUG2026.pdf',
      'DEFAULT'
    ),
    'GOV'
  );
  assert.equal(organizationFromFolderPath('SAAR/Brown_Jacob_(GDMS)_GEN_SAAR_26AUG2026.pdf', 'DEFAULT'), 'DEFAULT');
  assert.equal(organizationFromFolderPath('GDMS/Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf', 'DEFAULT'), 'GDMS');
  assert.equal(organizationFromFolderPath('LM/Brown_Jacob/Brown_Jacob_(GOV)_SAAR_26AUG2026.pdf', 'DEFAULT'), 'LM');
  assert.equal(
    organizationFromFolderPath('GDMS/Privileged/Brown_Jacob/Brown_Jacob_(TEST)_SAAR_26AUG2026.pdf', 'DEFAULT'),
    'GDMS'
  );
  assert.equal(
    organizationFromFolderPath('Active Evidence/GDMS/Brown_Jacob/Brown_Jacob_(TEST)_SAAR_26AUG2026.pdf', 'DEFAULT'),
    'GDMS'
  );
  assert.equal(
    organizationFromFolderPath(
      'Active Evidence/GDMS/Privileged Users/Brown_Jacob/Brown_Jacob_(TEST)_SAAR_26AUG2026.pdf',
      'DEFAULT'
    ),
    'GDMS'
  );
  assert.equal(
    organizationFromFolderPath('GOV/Privileged/Unsorted/Brown_Jacob_(TEST)_SAAR_26AUG2026.pdf', 'DEFAULT'),
    'GOV'
  );
  assert.equal(
    organizationFromFolderPath('Boeing/Hill_Morgan/Last_First_(ORG)_GEN_SAAR_26AUG2026.pdf', 'DEFAULT', {
      last: 'Hill',
      first: 'Morgan'
    }),
    'Boeing'
  );
  assert.equal(organizationFromFolderPath('certificate.pdf', 'DEFAULT'), 'DEFAULT');
  assert.equal(organizationFromFolderPath('Brown_Jacob_(TEST)_SAAR_26AUG2026.pdf', 'NGC'), 'NGC');
  assert.equal(organizationFromFolderPath('Brown_Jacob/Brown_Jacob_(TEST)_SAAR_26AUG2026.pdf', 'NGC'), 'NGC');
});

test('reserves document-type folders so they cannot become organizations', () => {
  assert.equal(validOrganizationFolderName('GDMS'), true);
  assert.equal(validOrganizationFolderName('Boeing Defense'), true);
  for (const reserved of [
    'Organizations',
    'User Evidence',
    'SAAR',
    'DoD Cyber Cert',
    'User Agreement',
    '8140 Certification Memo',
    'Privileged User Training',
    'DTA Training',
    'System',
    'Error Reports',
    'Audit Logs',
    'backup',
    'Reports',
    'Sync Journals',
    'Storage Transactions',
    'GOV Rework',
    'LM Archive',
    'CON',
    'LPT1.txt'
  ])
    assert.equal(validOrganizationFolderName(reserved), false, reserved);
});

test('keeps Rework in the organization folder itself and places Archive inside it', () => {
  assert.deepEqual(organizationStorageLocation('User Evidence/GDMS/Brown_Jacob/file.pdf', 'SYSTEM'), {
    organization: 'GDMS',
    relativeDirectory: 'User Evidence/GDMS'
  });
  assert.deepEqual(organizationStorageLocation('Organizations/GDMS/SAAR/file.pdf', 'SYSTEM'), {
    organization: 'GDMS',
    relativeDirectory: 'Organizations/GDMS'
  });
  assert.deepEqual(organizationCleanupDirectory('User Evidence/GDMS/Brown_Jacob/file.pdf', 'SYSTEM', 'Rework'), {
    organization: 'GDMS',
    relativeDirectory: 'User Evidence/GDMS',
    folder: '',
    path: 'User Evidence/GDMS'
  });
  assert.equal(
    organizationCleanupDirectory('NGC/Brown_Jacob/Brown_Jacob_(NGC)_SAAR_26AUG2026.pdf', 'SYSTEM', 'Archive').path,
    'NGC/NGC Archive'
  );
  assert.equal(
    organizationCleanupDirectory('Brown_Jacob/Brown_Jacob_(GDMS)_SAAR_26AUG2026.pdf', 'GDMS', 'Rework').path,
    ''
  );
  assert.equal(organizationCleanupDirectory('file.pdf', 'GDMS', 'Archive').path, 'GDMS Archive');
});

test('normalizes the filename organization to its authoritative parent folder', () => {
  assert.deepEqual(normalizeFilenameOrganization('Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf', 'GDMS'), {
    normalized: 'Brown_Jacob_(GDMS)_DoD_Cyber_Cert_26AUG2026.pdf',
    organization: 'GDMS',
    changed: true
  });
  assert.deepEqual(normalizeFilenameOrganization('Brown, Jacob DoD Cyber Cert 26AUG2026.pdf', 'GDMS'), {
    normalized: 'Brown, Jacob_(GDMS)_DoD Cyber Cert 26AUG2026.pdf',
    organization: 'GDMS',
    changed: true
  });
  assert.equal(
    normalizeFilenameOrganization(
      'Brown_Jacob_(TEST)_SAAR_26AUG2026.pdf',
      organizationFromFolderPath('Brown_Jacob_(TEST)_SAAR_26AUG2026.pdf', 'NGC')
    )?.normalized,
    'Brown_Jacob_(NGC)_SAAR_26AUG2026.pdf'
  );
  assert.equal(
    normalizeFilenameOrganization('Brown_Jacob_(GDMS)_User_Agreement_26AUG2026.pdf', 'GDMS')?.changed,
    false
  );
  assert.deepEqual(normalizeFilenameOrganization('Brown_Jacob_(WRONG)_Unrecognized_Form_26AUG2026.pdf', 'GOV'), {
    normalized: 'Brown_Jacob_(GOV)_Unrecognized_Form_26AUG2026.pdf',
    organization: 'GOV',
    changed: true
  });
});

test('queues every recognizable but noncanonical PDF and skips only exact canonical names', () => {
  assert.equal(
    documentNeedsFilenameNormalization(
      'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf',
      'Organizations/LM/DoD Cyber Cert/Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf',
      'SYSTEM'
    ),
    false
  );
  assert.equal(
    documentNeedsFilenameNormalization(
      'Brown, Jacob (LM) DoD Cyber Cert 26AUG2026.pdf',
      'Organizations/LM/Brown, Jacob (LM) DoD Cyber Cert 26AUG2026.pdf',
      'SYSTEM'
    ),
    true
  );
  assert.equal(
    documentNeedsFilenameNormalization(
      'Brown_Jacob_(WRONG)_DoD_Cyber_Cert_26AUG2026.pdf',
      'Organizations/LM/LM Rework/Brown_Jacob_(WRONG)_DoD_Cyber_Cert_26AUG2026.pdf',
      'SYSTEM'
    ),
    true
  );
  assert.equal(
    documentNeedsFilenameNormalization(
      'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.zip',
      'Organizations/LM/Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.zip',
      'SYSTEM'
    ),
    false
  );
});

test('never queues nonstandard filenames from Archive trees', () => {
  const filename = 'Brown, Jacob (WRONG) Cyber Awareness 20260826.pdf';
  for (const path of [
    `Organizations/LM/LM Archive/2026-08-26/${filename}`,
    `Organizations/LM/LM SAAR Archive/${filename}`,
    `System/Archive Review/${filename}`
  ]) {
    assert.equal(insideArchiveTree(path), true, path);
    assert.equal(documentNeedsFilenameNormalization(filename, path, 'SYSTEM'), false, path);
  }
  assert.equal(insideArchiveTree(`Organizations/LM/LM Rework/${filename}`), false);
  assert.equal(documentNeedsFilenameNormalization(filename, `Organizations/LM/LM Rework/${filename}`, 'SYSTEM'), true);
});

test('evaluates every artifact in every sibling organization folder', () => {
  const organizations = [
      'GOV',
      'GDMS',
      'NGC',
      'LM',
      'Boeing',
      'Raytheon',
      'SAIC',
      'Leidos',
      'MITRE',
      'USAF',
      'USN',
      'USA'
    ],
    filenames = [
      'Brown_Jacob_(WRONG)_GEN_SAAR_26AUG2026.pdf',
      'Brown_Jacob_(WRONG)_DoD_Cyber_Cert_26AUG2026.pdf',
      'Brown_Jacob_(WRONG)_User_Agreement_26AUG2026.pdf',
      'Brown_Jacob_(WRONG)_8140_Cert_Memo_26AUG2026.pdf',
      'Brown_Jacob_(WRONG)_Privileged_User_Training_Cert_26AUG2026.pdf',
      'Brown_Jacob_(WRONG)_DTA_Training_Cert_26AUG2026.pdf'
    ];
  let checked = 0;
  for (const organization of organizations)
    for (const filename of filenames) {
      const folder = organizationFromFolderPath(`${organization}/Privileged/Brown_Jacob/${filename}`, 'SYSTEM'),
        normalized = normalizeFilenameOrganization(filename, folder)?.normalized,
        canonical = canonicalEvidenceFilename(filename, folder);
      assert.equal(folder, organization);
      assert.ok(normalized?.includes(`_(${organization})_`));
      assert.ok(canonical?.includes(`_(${organization})_`));
      checked++;
    }
  assert.equal(checked, organizations.length * filenames.length);
});
