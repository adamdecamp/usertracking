import test from 'node:test';
import assert from 'node:assert/strict';
import {
  artifactKindFromFilename,
  artifactStorageFolder,
  canRecoverNewUserSaarFromForm,
  canonicalArtifactKind,
  canonicalEvidenceFilename,
  canonicalManualEvidenceFilename,
  canonicalValidatedSaarFilename,
  disabledSaarFilename,
  evidenceFilenamePassesStorageGate,
  filenameIdentityMatches,
  filenameMatchesKind,
  identityFromFilename,
  legacy8570MemoFilename,
  looksLikeEvidenceFilename,
  normalizeFilenameDate,
  operatorMarkedIncomplete,
  organizationArtifactStorageFolder,
  organizationFrom,
  parseDate,
  pdfFilenameNeedsRework,
  preserveEvidenceExtension,
  validateNewUserSaarFilename,
  zipFilenameNeedsRework
} from '../app/filename-utils.ts';

const dod = 'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf';
const general = 'Brown_Jacob_(LM)_GEN_User_Agreement_26AUG2026.pdf';
const spacedDod = 'Brown, Jacob (LM) DoD Cyber Cert 26AUG2026.pdf';
const extraSpaceGeneral = '  Brown  _   Jacob   (LM)   GEN   User   Agreement   26AUG2026.pdf';

test('canonicalizes an explicitly assigned PDF or ZIP to the selected user and artifact', () => {
  assert.equal(
    canonicalManualEvidenceFilename({
      filename: 'archived-copy.zip',
      embeddedPdfFilename: 'Old_Name_(LM)_Cyber_Awareness_20260826.pdf',
      kind: 'DoD Cyber Cert',
      last: 'Brown',
      first: 'Jacob',
      organization: 'LM'
    }),
    'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf.zip'
  );
  assert.equal(
    canonicalManualEvidenceFilename({
      filename: 'old-name.pdf.zip',
      embeddedPdfFilename: 'old-name.pdf',
      kind: 'User Agreement',
      last: 'Brown',
      first: 'Jacob',
      organization: 'LM'
    }),
    undefined
  );
});

test('uses the selected role when canonicalizing manually assigned SAAR evidence', () => {
  assert.equal(
    canonicalManualEvidenceFilename({
      filename: 'archive_20260826.zip',
      kind: 'SAAR',
      last: 'Brown',
      first: 'Jacob',
      organization: 'LM',
      role: 'PRIV',
      privilegedType: '_dta'
    }),
    'Brown_Jacob_(LM)_PRIV_DTA_SAAR_26AUG2026.pdf.zip'
  );
  const disabled = canonicalManualEvidenceFilename({
    filename: 'archive_20260826.zip',
    kind: 'SAAR',
    last: 'Brown',
    first: 'Jacob',
    organization: 'LM',
    role: 'PRIV',
    privilegedType: '_dta',
    disabledSaar: true
  });
  assert.equal(disabled, 'Brown_Jacob_(LM)_PRIV_DTA_SAAR_DISABLED_26AUG2026.pdf.zip');
  assert.equal(
    canonicalManualEvidenceFilename({
      filename: disabled!,
      kind: 'SAAR',
      last: 'Brown',
      first: 'Jacob',
      organization: 'LM',
      role: 'PRIV',
      privilegedType: '_dta'
    }),
    'Brown_Jacob_(LM)_PRIV_DTA_SAAR_26AUG2026.pdf.zip'
  );
  assert.equal(
    canonicalManualEvidenceFilename({
      filename: 'archive_20260826.zip',
      kind: 'SAAR',
      last: 'Brown',
      first: 'Jacob',
      organization: 'LM'
    }),
    undefined
  );
});

test('maps canonical evidence kinds to organization document-type folders', () => {
  assert.equal(artifactStorageFolder('SAAR'), 'SAAR');
  assert.equal(artifactStorageFolder('GEN and PRIV Agreement'), 'User Agreement');
  assert.equal(artifactStorageFolder('DoD Cyber Cert'), 'DoD Cyber Cert');
  assert.equal(artifactStorageFolder('8140 Cert Memo'), '8140 Certification Memo');
  assert.equal(artifactStorageFolder('Privileged User Training Cert'), 'Privileged User Training');
  assert.equal(artifactStorageFolder('Privileged User Training'), 'Privileged User Training');
  assert.equal(artifactStorageFolder('8140 Certification Memo'), '8140 Certification Memo');
  assert.equal(artifactStorageFolder('DTA Training'), 'DTA Training');
  assert.equal(artifactStorageFolder('DTA Training Cert'), 'DTA Training');
  assert.equal(organizationArtifactStorageFolder('SAAR', 'LM'), 'LM SAAR');
  assert.equal(organizationArtifactStorageFolder('DoD Cyber Cert', 'GOV'), 'GOV DoD Cyber Cert');
  assert.equal(organizationArtifactStorageFolder('DTA Training', 'Boeing'), 'Boeing DTA Training');
  assert.equal(artifactStorageFolder('Unknown'), undefined);
});

test('recognizes the reported DoD Cyber certificate filename', () => {
  assert.equal(looksLikeEvidenceFilename(dod), true);
  assert.equal(filenameMatchesKind(dod, 'DoD Cyber Cert'), true);
  assert.equal(filenameIdentityMatches(dod, {last: 'Brown', first: 'Jacob'}), true);
  assert.deepEqual(identityFromFilename(dod), {last: 'Brown', first: 'Jacob'});
  assert.equal(organizationFrom(dod), 'LM');
  assert.equal(parseDate(dod)?.toISOString(), '2026-08-26T00:00:00.000Z');
});

test('recognizes Cyber Awareness filename wording as DoD Cyber evidence', () => {
  for (const filename of [
    'Brown_Jacob_(LM)_Cyber_Awareness_Challenge_Certificate_08262026.pdf',
    'Brown, Jacob (LM) Cyber Awareness Certificate AUG262026.pdf',
    'Brown Jacob (LM) Awareness Challenge Certificate 26 AUG 26.pdf'
  ]) {
    assert.equal(filenameMatchesKind(filename, 'DoD Cyber Cert'), true, filename);
    assert.equal(looksLikeEvidenceFilename(filename), true, filename);
  }
});

test('does not use a standalone DoD marker to relabel another DoD artifact as cyber training', () => {
  const filename = 'Brown_Jacob_(LM)_DoD_8140_Qualification_Memo_26AUG2026.pdf';
  assert.equal(filenameMatchesKind(filename, 'DoD Cyber Cert'), false);
  assert.equal(filenameMatchesKind(filename, '8140 Cert Memo'), true);
  assert.equal(canonicalEvidenceFilename(filename, 'LM'), 'Brown_Jacob_(LM)_8140_Cert_Memo_26AUG2026.pdf');
});

test('gives the specific Data Transfer Agent rule precedence over a generic course rule', () => {
  const filename = 'Brown_Jacob_(LM)_Data_Transfer_Agent_Course_26AUG2026.pdf';
  assert.equal(filenameMatchesKind(filename, 'Privileged User Training Cert'), false);
  assert.equal(filenameMatchesKind(filename, 'DTA Training'), true);
  assert.equal(canonicalEvidenceFilename(filename, 'LM'), 'Brown_Jacob_(LM)_DTA_Training_26AUG2026.pdf');
});

test('never treats a certificate title as a Last Name and First Name', () => {
  for (const filename of [
    'Cyber_Awareness_(LM)_DoD_Cyber_Cert_26AUG2026.pdf',
    'Awareness Challenge (GOV) DoD Cyber Cert 26AUG2026.pdf',
    'DoD_Cyber_(NGC)_Cyber_Awareness_Challenge_Certificate_26AUG2026.pdf.zip'
  ]) {
    assert.equal(identityFromFilename(filename), undefined, filename);
  }
});

test('canonicalizes every recognized evidence filename from parsed metadata', () => {
  const cases: [string, string][] = [
    [
      'Brown, Jacob (LM) Cyber Awareness Challenge Certificate 2026-08-26.pdf',
      'Brown_Jacob_(GDMS)_DoD_Cyber_Cert_26AUG2026.pdf'
    ],
    ['Brown_Jacob_(LM)_GEN_User_Agreement_08262026.pdf', 'Brown_Jacob_(GDMS)_User_Agreement_26AUG2026.pdf'],
    ['Brown Jacob (LM) 8140 Memo AUG262026.pdf', 'Brown_Jacob_(GDMS)_8140_Cert_Memo_26AUG2026.pdf'],
    [
      'Brown_Jacob_(LM)_PRIV_User_Training_26 AUG 26.pdf',
      'Brown_Jacob_(GDMS)_Privileged_User_Training_Cert_26AUG2026.pdf'
    ],
    ['Brown_Jacob_(LM)_DTA_Training_20260826.pdf', 'Brown_Jacob_(GDMS)_DTA_Training_26AUG2026.pdf'],
    ['Brown_Jacob_(LM)_GEN_SAAR_26AUG2026.pdf', 'Brown_Jacob_(GDMS)_GEN_SAAR_26AUG2026.pdf'],
    ['Brown_Jacob_(LM)_PRIV_admin_SAAR_26AUG2026.pdf.zip', 'Brown_Jacob_(GDMS)_PRIV_ADMIN_SAAR_26AUG2026.pdf.zip']
  ];
  for (const [filename, expected] of cases)
    assert.equal(canonicalEvidenceFilename(filename, 'GDMS'), expected, filename);
});

test('normalizes any non-SAAR 8140 evidence marker to the required memo filename', () => {
  const cases: [string, string][] = [
    ['Brown Jacob draft 8140 08-26-2026.pdf', 'Brown_Jacob_(GDMS)_8140_Cert_Memo_26AUG2026.pdf'],
    ['Brown_Jacob_old_8140_document_20260826.zip', 'Brown_Jacob_(GDMS)_8140_Cert_Memo_26AUG2026.pdf.zip'],
    ['Brown, Jacob (WRONG) 8140 qualification 26 AUG 26.PDF', 'Brown_Jacob_(GDMS)_8140_Cert_Memo_26AUG2026.pdf']
  ];
  for (const [filename, expected] of cases) {
    assert.equal(filenameMatchesKind(filename, '8140 Cert Memo'), true, filename);
    assert.equal(canonicalEvidenceFilename(filename, 'GDMS'), expected, filename);
  }
});

test('routes a complete legacy 8570 filename as an 8140 memo without weakening the storage gate', () => {
  const filename = 'Brown_Jacob_(GDMS)_8570_Qualification_26AUG2026.pdf';
  assert.equal(legacy8570MemoFilename(filename), true);
  assert.equal(filenameMatchesKind(filename, '8140 Cert Memo'), true);
  assert.equal(canonicalEvidenceFilename(filename, 'GDMS'), undefined);
  assert.equal(evidenceFilenamePassesStorageGate(filename, 'GDMS'), true);
  assert.equal(pdfFilenameNeedsRework(filename, 'GDMS'), false);
  assert.equal(
    evidenceFilenamePassesStorageGate('Brown_Jacob_(WRONG)_8570_Qualification_26AUG2026.pdf', 'GDMS'),
    false
  );
  assert.equal(evidenceFilenamePassesStorageGate('Brown_Jacob_(GDMS)_8570_Qualification.pdf', 'GDMS'), false);
  assert.equal(evidenceFilenamePassesStorageGate('8570_Qualification_26AUG2026.pdf', 'GDMS'), false);
});

test('does not treat 8570 digits inside a user identity as an expired legacy credential', () => {
  const currentCyber = 'User8570_Test8570_(ORG)_DoD_Cyber_Cert_05SEP2025.pdf.zip';
  assert.equal(legacy8570MemoFilename(currentCyber), false);
  assert.equal(filenameMatchesKind(currentCyber, 'DoD Cyber Cert'), true);
  assert.equal(filenameMatchesKind(currentCyber, '8140 Cert Memo'), false);
});

test('recognizes the reported General User Agreement filename', () => {
  assert.equal(looksLikeEvidenceFilename(general), true);
  assert.equal(filenameMatchesKind(general, 'User Agreement'), true);
  assert.equal(filenameIdentityMatches(general, {last: 'Brown', first: 'Jacob'}), true);
  assert.equal(filenameMatchesKind(general, 'DoD Cyber Cert'), false);
});

test('applies every filename rule without regard to letter case', () => {
  const cases: [string, string][] = [
    ['brown_jacob_(gdms)_gen_saar_26aug2026.PDF', 'saar'],
    ['BROWN_JACOB_(GDMS)_dod_CyBeR_cert_26Aug2026.pdf', 'dod cyber cert'],
    ['Brown_Jacob_(GdMs)_uSeR_aGrEeMeNt_26aUg2026.PdF', 'USER AGREEMENT'],
    ['brown_jacob_(gdms)_8140_cErT_mEmO_26aug2026.pdf', '8140 CERT MEMO'],
    ['brown_jacob_(gdms)_pRiViLeGeD_uSeR_tRaInInG_cErT_26aug2026.pdf', 'privileged user training cert'],
    ['brown_jacob_(gdms)_dTa_tRaInInG_26aug2026.pdf', 'DTA TRAINING']
  ];
  for (const [filename, kind] of cases) {
    assert.equal(filenameMatchesKind(filename, kind), true, filename);
    assert.equal(evidenceFilenamePassesStorageGate(filename, 'GDMS'), true, filename);
  }
  assert.equal(canonicalArtifactKind('gen and priv agreement'), 'User Agreement');
  assert.equal(filenameMatchesKind('brown_jacob_(gdms)_dTa_tRaInInG_cErT_26aug2026.pdf', 'DTA TRAINING'), true);
  assert.equal(evidenceFilenamePassesStorageGate('brown_jacob_(gdms)_dTa_tRaInInG_cErT_26aug2026.pdf', 'GDMS'), false);
  assert.equal(disabledSaarFilename('brown_jacob_(gdms)_gen_saar_disabled_26aug2026.pdf'), true);
  const privileged = validateNewUserSaarFilename('brown_jacob_(gdms)_priv_cyber_saar_26aug2026.pdf');
  assert.equal(privileged.valid, true);
  if (privileged.valid) assert.deepEqual(privileged.privilegedTypes, ['CYBER']);
});

test('recognizes the stored one-PDF ZIP form of both filenames', () => {
  assert.equal(filenameMatchesKind(`${dod}.zip`, 'DoD Cyber Cert'), true);
  assert.equal(filenameMatchesKind(`${general}.zip`, 'User Agreement'), true);
  const bareZip = 'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.zip';
  assert.equal(looksLikeEvidenceFilename(bareZip), true);
  assert.equal(filenameIdentityMatches(bareZip, {last: 'Brown', first: 'Jacob'}), true);
  assert.equal(parseDate(bareZip)?.toISOString(), '2026-08-26T00:00:00.000Z');
  assert.equal(canonicalEvidenceFilename(bareZip, 'LM'), 'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf.zip');
});

test('tolerates commas, missing underscores, and additional spaces', () => {
  assert.equal(looksLikeEvidenceFilename(spacedDod), true);
  assert.equal(filenameMatchesKind(spacedDod, 'DoD Cyber Cert'), true);
  assert.equal(filenameIdentityMatches(spacedDod, {last: 'Brown', first: 'Jacob'}), true);
  assert.deepEqual(identityFromFilename(spacedDod), {last: 'Brown', first: 'Jacob'});
  assert.equal(organizationFrom(spacedDod), 'LM');
  assert.equal(looksLikeEvidenceFilename(extraSpaceGeneral), true);
  assert.equal(filenameMatchesKind(extraSpaceGeneral, 'User Agreement'), true);
  assert.equal(filenameIdentityMatches(extraSpaceGeneral, {last: 'Brown', first: 'Jacob'}), true);
});

test('tolerates omitted separators inside artifact and SAAR role markers', () => {
  const generalSaar = 'Brown_Jacob_(GDMS)_GENSAAR_26AUG2026.pdf';
  assert.equal(filenameMatchesKind(generalSaar, 'SAAR'), true);
  assert.deepEqual(validateNewUserSaarFilename(generalSaar), {
    valid: true,
    identity: {last: 'Brown', first: 'Jacob'},
    organization: 'GDMS',
    role: 'General',
    privilegedTypes: []
  });
  assert.equal(filenameMatchesKind('Brown_Jacob_(GDMS)_DoDCyberCert_26AUG2026.pdf', 'DoD Cyber Cert'), true);
  assert.equal(filenameMatchesKind('Brown_Jacob_(GDMS)_GENUserAgreement_26AUG2026.pdf', 'User Agreement'), true);
  assert.equal(
    filenameMatchesKind('Brown_Jacob_(GDMS)_PRIVUserTrainingCert_26AUG2026.pdf', 'Privileged User Training Cert'),
    true
  );
  assert.equal(filenameMatchesKind('Brown_Jacob_(GDMS)_DTAUserTrainingCert_26AUG2026.pdf', 'DTA Training'), true);
  assert.deepEqual(validateNewUserSaarFilename('Brown_Jacob_(GDMS)_PRIVadminSAAR_26AUG2026.pdf'), {
    valid: true,
    identity: {last: 'Brown', first: 'Jacob'},
    organization: 'GDMS',
    role: 'Privileged',
    privilegedTypes: ['ADMIN']
  });
});

test('tolerates repeated underscores between ordered Last and First filename identity', () => {
  assert.deepEqual(identityFromFilename('Brown__Jacob__(LM)__DoD__Cyber__Cert__26AUG2026.pdf'), {
    last: 'Brown',
    first: 'Jacob'
  });
  assert.equal(
    canonicalEvidenceFilename('Brown__Jacob__(LM)__DoD__Cyber__Cert__26AUG2026.pdf', 'LM'),
    'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf'
  );
});

test('recognizes Responsibilities and Course filenames as Privileged User Training', () => {
  const responsibilities = 'Brown_Jacob_(GDMS)_Responsibilities_26AUG2026.pdf',
    course = 'Shaw_Vivian_(LM)_Course_Completion_26AUG2026.pdf',
    dta = 'Jones_Alex_(GOV)_DTA_Course_26AUG2026.pdf';
  assert.equal(filenameMatchesKind(responsibilities, 'Privileged User Training Cert'), true);
  assert.equal(filenameMatchesKind(course, 'Privileged User Training Cert'), true);
  assert.equal(
    canonicalEvidenceFilename(responsibilities, 'GDMS'),
    'Brown_Jacob_(GDMS)_Privileged_User_Training_Cert_26AUG2026.pdf'
  );
  assert.equal(canonicalEvidenceFilename(course, 'LM'), 'Shaw_Vivian_(LM)_Privileged_User_Training_Cert_26AUG2026.pdf');
  assert.equal(filenameMatchesKind(dta, 'Privileged User Training Cert'), false);
  assert.equal(filenameMatchesKind(dta, 'DTA Training'), true);
  assert.equal(canonicalEvidenceFilename(dta, 'GOV'), 'Jones_Alex_(GOV)_DTA_Training_26AUG2026.pdf');
});

test('canonicalizes standalone Awareness filenames as DoD Cyber certificates', () => {
  const variants = [
    'Brown_Jacob_(LM)_Awareness_26AUG2026.pdf',
    'Brown, Jacob (LM) Awareness Certificate 26AUG2026.pdf',
    'Brown_Jacob_(LM)_Cyber_Awareness_26AUG2026.pdf'
  ];
  for (const filename of variants) {
    assert.equal(filenameMatchesKind(filename, 'DoD Cyber Cert'), true, filename);
    assert.equal(canonicalEvidenceFilename(filename, 'LM'), 'Brown_Jacob_(LM)_DoD_Cyber_Cert_26AUG2026.pdf', filename);
  }
});

test('routes unidentified or incomplete loose PDFs to Rework', () => {
  assert.equal(pdfFilenameNeedsRework('mystery-document.pdf', 'GDMS'), true);
  assert.equal(pdfFilenameNeedsRework('Brown_Jacob_(GDMS)_Responsibilities.pdf', 'GDMS'), true);
  assert.equal(pdfFilenameNeedsRework('Brown_Jacob_(GDMS)_Responsibilities_26AUG2026.pdf', 'GDMS'), true);
  assert.equal(pdfFilenameNeedsRework('Brown_Jacob_(GDMS)_Responsibilities_26AUG2026.pdf.zip', 'GDMS'), false);
  assert.equal(pdfFilenameNeedsRework('Brown_Jacob_(GDMS)_GEN_SAAR.pdf', 'GDMS'), true);
  assert.equal(evidenceFilenamePassesStorageGate('Brown_Jacob_(GDMS)_GEN_SAAR_26AUG2026.pdf', 'GDMS'), true);
  assert.equal(evidenceFilenamePassesStorageGate('Brown_Jacob_(GDMS)_GEN_SAAR.pdf', 'GDMS'), false);
  assert.equal(evidenceFilenamePassesStorageGate('Brown Jacob (GDMS) DoD Cyber Cert 26AUG2026.pdf', 'GDMS'), false);
  assert.equal(evidenceFilenamePassesStorageGate('Brown_Jacob_(GDMS)_DoD_Cyber_Cert_26AUG2026.pdf', 'GDMS'), true);
});

test('recognizes only a standalone operator Incomplete disposition', () => {
  assert.equal(operatorMarkedIncomplete('Brown_Jacob_(GDMS)_User_Agreement_INCOMPLETE.pdf'), true);
  assert.equal(operatorMarkedIncomplete('Incomplete.pdf'), true);
  assert.equal(operatorMarkedIncomplete('Brown_Jacob_(GDMS)_User_Agreement_Incompleteness.pdf'), false);
});

test('strictly gates every managed document type before folder organization', () => {
  const accepted = [
    'Brown_Jacob_(GDMS)_GEN_SAAR_26AUG2026.pdf',
    'Brown_Jacob_(GDMS)_DoD_Cyber_Cert_26AUG2026.pdf',
    'Brown_Jacob_(GDMS)_User_Agreement_26AUG2026.pdf',
    'Brown_Jacob_(GDMS)_8140_Cert_Memo_26AUG2026.pdf',
    'Brown_Jacob_(GDMS)_Privileged_User_Training_Cert_26AUG2026.pdf',
    'Brown_Jacob_(GDMS)_DTA_Training_26AUG2026.pdf'
  ];
  for (const filename of accepted) assert.equal(evidenceFilenamePassesStorageGate(filename, 'GDMS'), true, filename);
  for (const filename of accepted) {
    assert.equal(evidenceFilenamePassesStorageGate(filename.replace('_(GDMS)_', '_(WRONG)_'), 'GDMS'), false, filename);
    assert.equal(evidenceFilenamePassesStorageGate(filename.replace('_26AUG2026', ''), 'GDMS'), false, filename);
  }
});

test('distinguishes safely normalizable ZIP names from incomplete ZIPs requiring Rework', () => {
  assert.equal(zipFilenameNeedsRework('Brown_Jacob_(GDMS)_GEN_SAAR_26AUG2026.pdf.zip', 'GDMS'), false);
  assert.equal(zipFilenameNeedsRework('Brown_Jacob_(GDMS)_DoD_Cyber_Cert_26AUG2026.pdf.zip', 'GDMS'), false);
  assert.equal(zipFilenameNeedsRework('Brown_Jacob_(GDMS)_User_Agreement_26AUG2026.pdf.zip', 'GDMS'), false);
  const normalizable = [
    'Brown_Jacob_(GDMS)_GEN_SAAR_20260826.pdf.zip',
    'Brown Jacob (GDMS) GEN SAAR 26AUG2026.zip',
    'Brown_Jacob_(WRONG)_DoD_Cyber_Cert_26AUG2026.pdf.zip',
    'Brown_Jacob_(GDMS)_Cyber_Awareness_Challenge_Certificate_20260826.pdf.zip'
  ];
  for (const filename of normalizable) {
    assert.equal(zipFilenameNeedsRework(filename, 'GDMS'), true, filename);
    assert.ok(canonicalEvidenceFilename(filename, 'GDMS'), filename);
  }
  for (const filename of ['Brown_Jacob_(GDMS)_User_Agreement.pdf.zip', 'unidentified.zip']) {
    assert.equal(zipFilenameNeedsRework(filename, 'GDMS'), true, filename);
    assert.equal(canonicalEvidenceFilename(filename, 'GDMS'), undefined, filename);
  }
  assert.equal(zipFilenameNeedsRework('Brown_Jacob_(GDMS)_GEN_SAAR_20260826.pdf', 'GDMS'), false);
});

test('canonicalizes every supported long-form artifact name for PDF and ZIP storage', () => {
  const variants: [string, string][] = [
    ['Cyber_Awareness_Challenge_Certificate', 'DoD_Cyber_Cert'],
    ['GEN_and_PRIV_User_Agreement', 'User_Agreement'],
    ['8140_Certification_Memorandum', '8140_Cert_Memo'],
    ['Privileged_User_Cybersecurity_Responsibilities', 'Privileged_User_Training_Cert'],
    ['DTA_User_Training_Course', 'DTA_Training']
  ];
  for (const [legacy, canonical] of variants)
    for (const extension of ['.pdf', '.pdf.zip']) {
      const source = `Brown_Jacob_(GDMS)_${legacy}_20260826${extension}`;
      assert.equal(
        canonicalEvidenceFilename(source, 'GDMS'),
        `Brown_Jacob_(GDMS)_${canonical}_26AUG2026${extension}`,
        source
      );
    }
});

test('consolidates legacy agreement filenames into one User Agreement requirement', () => {
  for (const filename of [
    'Brown_Jacob_(LM)_GEN_User_Agreement_26AUG2026.pdf',
    'Brown_Jacob_(LM)_GEN_and_PRIV_Agreement_26AUG2026.pdf',
    'Brown_Jacob_(LM)_User_Agreements_26AUG2026.pdf'
  ])
    assert.equal(filenameMatchesKind(filename, 'User Agreement'), true, filename);
  for (const kind of ['GEN User Agreement', 'GEN and PRIV Agreement'])
    assert.equal(canonicalArtifactKind(kind), 'User Agreement');
});

test('DTA Agreement is retired and no longer counts as a User Agreement', () => {
  for (const filename of [
    'Brown_Jacob_(LM)_DTA_Agreement_26AUG2026.pdf',
    'Brown_Jacob_(LM)_DTAAgreement_26AUG2026.pdf',
    'Brown_Jacob_(LM)_Data_Transfer_Agent_Agreement_26AUG2026.pdf',
    'Brown Jacob (LM) dta agreement 26AUG2026.pdf'
  ])
    assert.equal(artifactKindFromFilename(filename), undefined, filename);
  assert.equal(
    canonicalArtifactKind('DTA Agreement'),
    'DTA Agreement',
    'the retired label is no longer mapped to a requirement'
  );
  assert.equal(
    artifactKindFromFilename('Brown_Jacob_(LM)_DTA_User_Agreement_26AUG2026.pdf'),
    'User Agreement',
    'an explicit User Agreement is still recognized'
  );
  assert.equal(artifactKindFromFilename('Brown_Jacob_(LM)_DTA_Training_26AUG2026.pdf'), 'DTA Training');
  assert.equal(filenameMatchesKind('Brown_Jacob_(LM)_PRIV_admin_SAAR_26AUG2026.pdf', 'User Agreement'), false);
});

test('still rejects a reversed First-Last identity for the expected user', () => {
  assert.equal(
    filenameIdentityMatches('Jacob Brown (LM) DoD Cyber Cert 26AUG2026.pdf', {last: 'Brown', first: 'Jacob'}),
    false
  );
});

test('admits only complete GEN or PRIV SAAR filenames for automatic new-user discovery', () => {
  assert.deepEqual(validateNewUserSaarFilename('Brown_Jacob_(LM)_GEN_SAAR_26AUG2026.pdf'), {
    valid: true,
    identity: {last: 'Brown', first: 'Jacob'},
    organization: 'LM',
    role: 'General',
    privilegedTypes: []
  });
  assert.deepEqual(validateNewUserSaarFilename('Brown, Jacob (LM) PRIV admin SAAR 26AUG2026.pdf'), {
    valid: true,
    identity: {last: 'Brown', first: 'Jacob'},
    organization: 'LM',
    role: 'Privileged',
    privilegedTypes: ['ADMIN']
  });
  for (const type of ['DADM', 'ADM', 'PADM', 'CYBER', 'DTA', 'DEV', 'CDA', 'CCL']) {
    assert.deepEqual(validateNewUserSaarFilename(`Brown_Jacob_(LM)_PRIV_${type}_SAAR_26AUG2026.pdf`), {
      valid: true,
      identity: {last: 'Brown', first: 'Jacob'},
      organization: 'LM',
      role: 'Privileged',
      privilegedTypes: [type]
    });
    assert.deepEqual(validateNewUserSaarFilename(`Brown_Jacob_(LM)_priv_${type.toLowerCase()}_saar_26aug2026.pdf`), {
      valid: true,
      identity: {last: 'Brown', first: 'Jacob'},
      organization: 'LM',
      role: 'Privileged',
      privilegedTypes: [type]
    });
  }
});

test('rejects template and incomplete SAAR filenames before automatic new-user discovery', () => {
  const invalid = [
    'Last_First_(Org)_GEN_SAAR_26AUG2026.pdf',
    'Brown_Jacob_GEN_SAAR_26AUG2026.pdf',
    'Brown_Jacob_(LM)_SAAR_26AUG2026.pdf',
    'Brown_Jacob_(LM)_GEN_PRIV_SAAR_26AUG2026.pdf',
    'Brown_Jacob_(LM)_PRIV_TYPE_SAAR_26AUG2026.pdf',
    'Brown_Jacob_(LM)_PRIV_SAAR_26AUG2026.pdf',
    'Brown_Jacob_(LM)_GEN_SAAR_31FEB2026.pdf'
  ];
  for (const filename of invalid) assert.equal(validateNewUserSaarFilename(filename).valid, false, filename);
});

test('uses fillable-PDF identity and organization only when filename values are unavailable', () => {
  assert.deepEqual(
    validateNewUserSaarFilename('Last_First_(Org)_GEN_SAAR_26AUG2026.pdf', {
      identity: {last: 'Shaw', first: 'Vivian'},
      organization: 'GOV'
    }),
    {
      valid: true,
      identity: {last: 'Shaw', first: 'Vivian'},
      organization: 'GOV',
      role: 'General',
      privilegedTypes: []
    }
  );
  assert.deepEqual(
    validateNewUserSaarFilename('Brown_Jacob_(LM)_GEN_SAAR_26AUG2026.pdf', {
      identity: {last: 'Wrong', first: 'Person'},
      organization: 'Wrong'
    }),
    {
      valid: true,
      identity: {last: 'Brown', first: 'Jacob'},
      organization: 'LM',
      role: 'General',
      privilegedTypes: []
    }
  );
});

test('canonicalizes a fallback-matched SAAR before it seeds a new user', () => {
  const validation = validateNewUserSaarFilename('Last_First_(ORG)_GEN_SAAR_26AUG2026.pdf.zip', {
    identity: {last: 'Shaw', first: 'Vivian'},
    organization: 'GOV'
  });
  assert.equal(validation.valid, true);
  if (validation.valid)
    assert.equal(
      canonicalValidatedSaarFilename('Last_First_(ORG)_GEN_SAAR_26AUG2026.pdf.zip', validation),
      'Shaw_Vivian_(GOV)_GEN_SAAR_26AUG2026.pdf.zip'
    );
  const privileged = validateNewUserSaarFilename('PRIV_dta_SAAR_20260826.pdf', {
    identity: {last: 'Brown', first: 'Jacob'},
    organization: 'LM'
  });
  assert.equal(privileged.valid, true);
  if (privileged.valid)
    assert.equal(
      canonicalValidatedSaarFilename('PRIV_dta_SAAR_20260826.pdf', privileged),
      'Brown_Jacob_(LM)_PRIV_DTA_SAAR_26AUG2026.pdf'
    );
});

test('uses a verified Part IV account-action date to canonicalize an otherwise complete SAAR', () => {
  const requestDate = new Date('2026-08-26T00:00:00.000Z'),
    filename = 'Brown_Jacob_(LM)_GEN_SAAR.pdf',
    validation = validateNewUserSaarFilename(filename, {requestDate});
  assert.equal(validation.valid, true);
  if (validation.valid)
    assert.equal(
      canonicalValidatedSaarFilename(filename, validation, requestDate),
      'Brown_Jacob_(LM)_GEN_SAAR_26AUG2026.pdf'
    );
});

test('rejects an invalid requester signature date fallback', () => {
  assert.equal(
    validateNewUserSaarFilename('Brown_Jacob_(LM)_GEN_SAAR.pdf', {accountActionDate: new Date(Number.NaN)}).valid,
    false
  );
});

test('adds the disabled state when a signed Part IV Disabled By action supplies the date', () => {
  const validation = validateNewUserSaarFilename('Brown_Jacob_(LM)_GEN_SAAR.pdf', {
    accountActionDate: new Date('2026-09-01T00:00:00.000Z')
  });
  assert.equal(validation.valid, true);
  if (validation.valid)
    assert.equal(
      canonicalValidatedSaarFilename(
        'Brown_Jacob_(LM)_GEN_SAAR.pdf',
        validation,
        new Date('2026-09-01T00:00:00.000Z'),
        true
      ),
      'Brown_Jacob_(LM)_GEN_SAAR_DISABLED_01SEP2026.pdf'
    );
});

test('opens only SAARs whose missing filename fields can be recovered from the form', () => {
  assert.equal(canRecoverNewUserSaarFromForm('Last_First_(ORG)_GEN_SAAR_26AUG2026.pdf', {organization: 'GDMS'}), true);
  assert.equal(canRecoverNewUserSaarFromForm('Brown_Jacob_GEN_SAAR_26AUG2026.pdf', {organization: 'GDMS'}), false);
  assert.equal(validateNewUserSaarFilename('Brown_Jacob_GEN_SAAR_26AUG2026.pdf', {organization: 'GDMS'}).valid, true);
  assert.equal(canRecoverNewUserSaarFromForm('Brown_Jacob_(GDMS)_SAAR_26AUG2026.pdf', {organization: 'GDMS'}), false);
  assert.equal(
    canRecoverNewUserSaarFromForm('Brown_Jacob_(GDMS)_PRIV_TYPE_SAAR_26AUG2026.pdf', {organization: 'GDMS'}),
    false
  );
});

test('treats a standalone DISABLED marker on a SAAR as archive-only evidence', () => {
  const disabled = 'Brown_Jacob_(LM)_GEN_SAAR_DISABLED_26AUG2026.pdf';
  assert.equal(disabledSaarFilename(disabled), true);
  assert.equal(validateNewUserSaarFilename(disabled).valid, false);
  assert.equal(validateNewUserSaarFilename(disabled, {allowDisabled: true}).valid, true);
  assert.equal(canRecoverNewUserSaarFromForm(disabled, {organization: 'LM'}), false);
  assert.equal(disabledSaarFilename('Disabledson_Jacob_(LM)_GEN_SAAR_26AUG2026.pdf'), false);
  assert.equal(disabledSaarFilename('Brown_Jacob_(LM)_GEN_SAAR_NOTDISABLED_26AUG2026.pdf'), false);
});

test('recognizes common date formats and normalizes them to DDMMMYYYY', () => {
  const variants = [
    ['20260826', '2026-08-26T00:00:00.000Z', '26AUG2026'],
    ['08262026', '2026-08-26T00:00:00.000Z', '26AUG2026'],
    ['AUG262026', '2026-08-26T00:00:00.000Z', '26AUG2026'],
    ['082626', '2026-08-26T00:00:00.000Z', '26AUG2026'],
    ['26-08-2026', '2026-08-26T00:00:00.000Z', '26AUG2026'],
    ['2026.8.26', '2026-08-26T00:00:00.000Z', '26AUG2026'],
    ['26 AUG 26', '2026-08-26T00:00:00.000Z', '26AUG2026'],
    ['26AUGUST2026', '2026-08-26T00:00:00.000Z', '26AUG2026'],
    ['26SEPT2026', '2026-09-26T00:00:00.000Z', '26SEP2026'],
    ['26SEPTEMBER2026', '2026-09-26T00:00:00.000Z', '26SEP2026']
  ] as const;
  for (const [value, iso, canonical] of variants) {
    const filename = `Brown_Jacob_(LM)_GEN_User_Agreement_${value}.pdf`,
      result = normalizeFilenameDate(filename);
    assert.equal(parseDate(filename)?.toISOString(), iso, filename);
    assert.equal(result?.normalized, `Brown_Jacob_(LM)_GEN_User_Agreement_${canonical}.pdf`, filename);
    assert.equal(result?.changed, true, filename);
  }
  assert.equal(normalizeFilenameDate('Brown_Jacob_(LM)_GEN_User_Agreement_26AUG2026.pdf')?.changed, false);
});

test('normalizes common month spelling mistakes and single-digit days without guessing the calendar date', () => {
  const variants = [
    ['26FEBUARY2026', '26FEB2026', '2026-02-26'],
    ['26FEBURARY2026', '26FEB2026', '2026-02-26'],
    ['26AGUST2026', '26AUG2026', '2026-08-26'],
    ['26SEPEMBER2026', '26SEP2026', '2026-09-26'],
    ['26SEPTMBER2026', '26SEP2026', '2026-09-26'],
    ['26SEPTEMER2026', '26SEP2026', '2026-09-26'],
    ['26SEPTEBER2026', '26SEP2026', '2026-09-26'],
    ['26SEPTEMEBER2026', '26SEP2026', '2026-09-26'],
    ['26OCTBER2026', '26OCT2026', '2026-10-26'],
    ['26NOVEMEBER2026', '26NOV2026', '2026-11-26'],
    ['26DECEMEBER2026', '26DEC2026', '2026-12-26'],
    ['3SEPT2026', '03SEP2026', '2026-09-03'],
    ['SEPT32026', '03SEP2026', '2026-09-03']
  ] as const;
  for (const [source, expected, iso] of variants) {
    const filename = `Brown_Jacob_(LM)_User_Agreement_${source}.pdf`,
      normalized = normalizeFilenameDate(filename);
    assert.equal(normalized?.normalized, `Brown_Jacob_(LM)_User_Agreement_${expected}.pdf`, source);
    assert.equal(normalized?.date.toISOString(), `${iso}T00:00:00.000Z`, source);
  }
});

test('recognizes IBM date-only filename formats and normalizes them to DDMMMYYYY', () => {
  const variants = [
    ['320826', '26AUG2032'],
    ['082626', '26AUG2026'],
    ['260826', '26AUG2026'],
    ['20260826', '26AUG2026'],
    ['08262026', '26AUG2026'],
    ['26082026', '26AUG2026'],
    ['2026-08-26', '26AUG2026'],
    ['20260826Z', '26AUG2026'],
    ['32AUG26', '26AUG2032'],
    ['26AUG26', '26AUG2026'],
    ['AUG2626', '26AUG2026'],
    ['2032AUG26', '26AUG2032'],
    ['26AUG2032', '26AUG2032'],
    ['AUG262032', '26AUG2032'],
    ['99349', '15DEC1999'],
    ['34999', '15DEC1999'],
    ['1999349', '15DEC1999'],
    ['3491999', '15DEC1999'],
    ['99-349', '15DEC1999'],
    ['349_99', '15DEC1999'],
    ['1999.349', '15DEC1999'],
    ['349 1999', '15DEC1999']
  ] as const;
  for (const [source, expected] of variants) {
    const filename = `Brown_Jacob_(LM)_User_Agreement_${source}.pdf`,
      normalized = normalizeFilenameDate(filename);
    assert.equal(normalized?.normalized, `Brown_Jacob_(LM)_User_Agreement_${expected}.pdf`, source);
  }
});

test('rejects ambiguous Julian, incomplete, and time-only IBM values', () => {
  for (const value of ['12045', '2026-08', '2026', '--08-26', '---26', '235959', '20260826T235959']) {
    const filename = `Brown_Jacob_(LM)_User_Agreement_${value}.pdf`;
    assert.equal(parseDate(filename), undefined, filename);
  }
});

test('rejects impossible dates rather than normalizing them', () => {
  for (const value of ['20260230', '13322026', '31FEB2026', '000000', '2026-32-13']) {
    const filename = `Brown_Jacob_(LM)_GEN_User_Agreement_${value}.pdf`;
    assert.equal(parseDate(filename), undefined, filename);
    assert.equal(normalizeFilenameDate(filename), undefined, filename);
  }
});

test('preserves the source evidence extension for every normalized target', () => {
  assert.equal(
    preserveEvidenceExtension('Brown_Jacob.pdf', 'Brown_Jacob_Normalized.pdf'),
    'Brown_Jacob_Normalized.pdf'
  );
  assert.equal(
    preserveEvidenceExtension('Brown_Jacob.pdf.zip', 'Brown_Jacob_Normalized.pdf'),
    'Brown_Jacob_Normalized.pdf.zip'
  );
  assert.equal(
    preserveEvidenceExtension('Brown_Jacob.pdf', 'Brown_Jacob_Normalized.pdf.zip'),
    'Brown_Jacob_Normalized.pdf'
  );
});
