import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';

import {
  annualRevalidationNotice,
  availableNotificationKinds,
  digitalSignatureNotice,
  dodCyberTrainingUrl,
  individualNotificationBody,
  notificationBody,
  notificationKindForState,
  notificationTemplateFor,
  notificationUsesUserAgreementTemplate,
  outlookDraftSubject,
  privilegedUserTrainingUrl,
  qualificationMemoNotice,
  qualificationMemoTemplatePattern,
  userAgreementTemplateFilename
} from '../app/notification-utils.ts';
import {readPageSource} from './page-source.ts';
import {defined} from './support/defined.ts';

test('creates the approved missing-artifact message', () => {
  const message = notificationBody('Missing', 'DoD Cyber Cert');
  assert.match(
    message,
    /^Sir\/Ma'am,\n\nOur records show that we do not have a current DoD Cyber Cert for your account\./
  );
  assert.match(message, /official DoD Cyber Exchange website/);
  assert.match(message, /Once complete, please send us a copy of your certificate/);
  assert.match(message, /If you have already submitted this document/);
  assert.match(message, /will never ask you to provide a password or other login credentials by email/);
  assert.match(message, /Thank you for your assistance\.$/);
});

test('adds the official training URL to every actionable DoD Cyber message only', () => {
  for (const state of ['Missing', 'Due Within 30 Days', 'Overdue'] as const)
    assert.equal(notificationBody(state, 'DoD Cyber Cert').split(dodCyberTrainingUrl).length, 2, state);
  for (const state of ['Missing', 'Due Within 30 Days', 'Overdue'] as const)
    assert.equal(notificationBody(state, 'User Agreement').includes(dodCyberTrainingUrl), false, state);
});

test('adds the official CDSE course and free-account note to every Privileged User Training notification', () => {
  for (const state of ['Missing', 'Due Within 30 Days', 'Overdue'] as const) {
    const message = notificationBody(state, 'Privileged User Training Cert');
    assert.equal(message.split(privilegedUserTrainingUrl).length, 2, state);
    assert.match(message, /free account is required to complete the training/i, state);
  }
  assert.equal(notificationBody('Missing', 'DTA Training').includes(privilegedUserTrainingUrl), false);
});

test('prominently adds the appropriate filename instructions to every notification', () => {
  const expected = [
    ['SAAR', 'Last_First_(ORG)_GEN_SAAR_DDMMMYYYY.pdf or Last_First_(ORG)_PRIV_TYPE_SAAR_DDMMMYYYY.pdf'],
    ['User Agreement', 'Last_First_(ORG)_User_Agreement_DDMMMYYYY.pdf'],
    ['8140 Cert Memo', 'Last_First_(ORG)_8140_Cert_Memo_DDMMMYYYY.pdf'],
    ['Privileged User Training Cert', 'Last_First_(ORG)_Privileged_User_Training_Cert_DDMMMYYYY.pdf']
  ] as const;
  // DTA Training is recorded by completion date, so its notice asks for the date and names no file.
  for (const state of ['Missing', 'Due Within 30 Days', 'Overdue'] as const) {
    const message = notificationBody(state, 'DTA Training');
    assert.match(message, /reply with the date you completed DTA Training/);
    assert.doesNotMatch(message, /REQUIRED FILE NAME|DTA_Training_DDMMMYYYY/);
  }
  for (const state of ['Missing', 'Due Within 30 Days', 'Overdue'] as const)
    for (const [requirement, format] of expected) {
      const message = notificationBody(state, requirement);
      assert.ok(message.includes(`Format: ${format}`), `${state}: ${requirement}`);
      assert.match(message, /Example: Brown_Jacob_\(LM\)_/);
      assert.match(message, /IMPORTANT — REQUIRED FILE NAME/);
      assert.match(message, /Files that do not follow this naming standard may be returned for correction/);
      assert.match(message, /accurately track its due date/i);
    }
});

test('creates the approved overdue-artifact message', () => {
  assert.match(
    notificationBody('Overdue', 'User Agreement'),
    /^Sir\/Ma'am,\n\nOur records show that your User Agreement is overdue\./
  );
  assert.match(
    notificationBody('Overdue', 'User Agreement'),
    /IMPORTANT — REQUIRED FILE NAME\n\nFormat: Last_First_\(ORG\)_User_Agreement_DDMMMYYYY\.pdf\nExample: Brown_Jacob_\(LM\)_User_Agreement_26AUG2026\.pdf/
  );
});

test('creates the approved due-within-30-days message', () => {
  const message = notificationBody('Due Within 30 Days', 'Privileged User Training Cert');
  assert.match(
    message,
    /^Sir\/Ma'am,\n\nOur records show that your Privileged User Training Cert is due within 30 days\./
  );
  assert.match(
    message,
    /IMPORTANT — REQUIRED FILE NAME\n\nFormat: Last_First_\(ORG\)_Privileged_User_Training_Cert_DDMMMYYYY\.pdf\nExample: Brown_Jacob_\(LM\)_Privileged_User_Training_Cert_26AUG2026\.pdf/
  );
  assert.match(message, /A free account is required to complete the training\./);
});

test('uses the approved friendly anti-phishing tone for every state and artifact', () => {
  const requirements = [
    'SAAR',
    'DoD Cyber Cert',
    'User Agreement',
    '8140 Cert Memo',
    'Privileged User Training Cert',
    'DTA Training'
  ];
  for (const state of ['Missing', 'Due Within 30 Days', 'Overdue'] as const)
    for (const requirement of requirements) {
      if (state !== 'Missing' && requirement === 'SAAR') continue;
      const message = notificationBody(state, requirement);
      assert.match(message, /^Sir\/Ma'am,/);
      assert.doesNotMatch(message, /Failure to provide/i);
      assert.match(message, /please/i);
      assert.match(message, /If you have already submitted this document/);
      assert.match(message, /For security, this message will never ask you to provide a password/);
      assert.match(message, /Thank you for your assistance\.$/);
    }
});

test('states the annual revalidation policy in every automated email', () => {
  const requirements = [
    'SAAR',
    'DoD Cyber Cert',
    'User Agreement',
    '8140 Cert Memo',
    'Privileged User Training Cert',
    'DTA Training'
  ];
  assert.equal(
    annualRevalidationNotice,
    'DoD Cyber Certifications, 8140 Certification Memos, DTA Training, Privileged User Training, and User Agreements must be revalidated annually.'
  );
  for (const state of ['Missing', 'Due Within 30 Days', 'Overdue'] as const)
    for (const requirement of requirements) {
      if (state !== 'Missing' && requirement === 'SAAR') continue;
      assert.equal(
        notificationBody(state, requirement).split(annualRevalidationNotice).length,
        2,
        `${state}: ${requirement}`
      );
    }
});

test('warns every recipient that all required form fields must be completed before digital signature', () => {
  const requirements = [
    'SAAR',
    'DoD Cyber Cert',
    'User Agreement',
    '8140 Cert Memo',
    'Privileged User Training Cert',
    'DTA Training'
  ];
  assert.match(digitalSignatureNotice, /digital signature cannot be applied/i);
  assert.match(digitalSignatureNotice, /all fields on the form/i);
  for (const state of ['Missing', 'Due Within 30 Days', 'Overdue'] as const)
    for (const requirement of requirements) {
      if (state !== 'Missing' && requirement === 'SAAR') continue;
      assert.equal(
        notificationBody(state, requirement).split(digitalSignatureNotice).length,
        2,
        `${state}: ${requirement}`
      );
    }
});

test('replaces an invalid artifact selection when the notification status changes', () => {
  const kinds = ['SAAR', 'DoD Cyber Cert', 'User Agreement'];
  assert.deepEqual(availableNotificationKinds('Missing', kinds), kinds);
  assert.deepEqual(availableNotificationKinds('Overdue', kinds), ['DoD Cyber Cert', 'User Agreement']);
  assert.equal(notificationKindForState('Overdue', 'SAAR', kinds), 'DoD Cyber Cert');
  assert.equal(notificationKindForState('Overdue', 'User Agreement', kinds), 'User Agreement');
});

test('attaches only the exact User Agreement template for every actionable notice', () => {
  assert.equal(userAgreementTemplateFilename, 'Last_First_(ORG)_User_Agreement_DDMMMYYYY.pdf');
  assert.equal(notificationUsesUserAgreementTemplate('Missing', 'User Agreement'), true);
  assert.equal(notificationUsesUserAgreementTemplate('Overdue', 'User Agreement'), true);
  assert.equal(notificationUsesUserAgreementTemplate('Due Within 30 Days', 'User Agreement'), true);
  assert.equal(notificationUsesUserAgreementTemplate('Missing', 'DoD Cyber Cert'), false);
  assert.equal(notificationUsesUserAgreementTemplate('Due Within 30 Days', 'DoD Cyber Cert'), false);
});

test('attaches the dated 8140 qualification memo and explains certification handling', () => {
  assert.equal(qualificationMemoTemplatePattern, 'Last_First_(Org)_8140_Qualification_Memo_DDMMMYYYY.pdf');
  for (const state of ['Missing', 'Due Within 30 Days', 'Overdue'] as const) {
    assert.equal(notificationTemplateFor(state, '8140 Cert Memo'), '8140-qualification-memo');
    const message = notificationBody(state, '8140 Cert Memo');
    assert.match(message, /return only the attached 8140 Qualification Memo/i);
    assert.match(message, /no longer require copies of your certifications/i);
    assert.match(message, /do not attach certification documents/i);
    assert.match(message, /enter the supporting certification information on the memo/i);
    assert.match(message, /cannot self-certify/i);
    assert.match(message, /appropriate authorized official/i);
  }
  assert.match(qualificationMemoNotice, /return only the attached 8140 Qualification Memo/i);
  assert.match(qualificationMemoNotice, /DoD 8570 has been superseded by DoD 8140/i);
  assert.equal(notificationTemplateFor('Missing', 'User Agreement'), 'user-agreement');
  assert.equal(notificationTemplateFor('Missing', 'DoD Cyber Cert'), null);
});

test('creates one polite individual draft for multiple actionable requirements', () => {
  const message = individualNotificationBody(
    [
      {state: 'Missing', requirement: 'User Agreement'},
      {state: 'Overdue', requirement: 'DoD Cyber Cert'},
      {state: 'Due Within 30 Days', requirement: 'Privileged User Training Cert'},
      {state: 'Missing', requirement: '8140 Cert Memo'}
    ],
    4
  );
  assert.match(message, /^Sir\/Ma'am,/);
  assert.match(message, /• User Agreement — Missing/);
  assert.match(message, /• DoD Cyber Cert — Overdue/);
  assert.match(message, /• Privileged User Training Cert — Due Within 30 Days/);
  assert.match(message, /Contact Attempt 4: Our records show that 3 previous Outlook drafts were prepared/);
  assert.equal(message.split(dodCyberTrainingUrl).length, 2);
  assert.equal(message.split(privilegedUserTrainingUrl).length, 2);
  assert.match(message, /complete and return the attached User Agreement/i);
  assert.match(message, /return only the attached 8140 Qualification Memo/i);
  assert.match(message, /cannot self-certify/i);
  assert.equal(message.split(digitalSignatureNotice).length, 2);
  assert.match(message, /IMPORTANT — REQUIRED FILE NAMES/);
  assert.match(message, /Last_First_\(ORG\)_User_Agreement_DDMMMYYYY\.pdf/);
  assert.match(message, /Last_First_\(ORG\)_8140_Cert_Memo_DDMMMYYYY\.pdf/);
  assert.match(message, /Thank you for your assistance\.$/);
});

test('labels a first individual outreach without implying prior delivery', () => {
  const message = individualNotificationBody([{state: 'Missing', requirement: 'SAAR'}]);
  assert.match(message, /Contact Attempt 1: This is our first documented outreach/);
  assert.doesNotMatch(message, /previous Outlook draft/);
  assert.throws(
    () => individualNotificationBody([{state: 'Missing', requirement: 'SAAR'}], 0),
    /positive whole number/
  );
});
test('every Outlook draft subject uses Tag — System — Topic — Detail', () => {
  assert.equal(
    outlookDraftSubject('Action Required', 'ALPHA', 'Account Documents', 'Contact Attempt 2'),
    'Action Required — ALPHA — Account Documents — Contact Attempt 2'
  );
  assert.equal(
    outlookDraftSubject('Action Required', 'ALPHA', 'DTA Training', 'Due Within 30 Days'),
    'Action Required — ALPHA — DTA Training — Due Within 30 Days'
  );
  assert.equal(
    outlookDraftSubject('Action Required', 'ALPHA', 'DoD Cyber Cert', 'Overdue'),
    'Action Required — ALPHA — DoD Cyber Cert — Overdue'
  );
  assert.equal(
    outlookDraftSubject('For Review', 'ALPHA', 'User Status Snapshot', 'GOV'),
    'For Review — ALPHA — User Status Snapshot — GOV'
  );
  assert.equal(
    outlookDraftSubject('Action Required', '  ', 'User\r\nAgreement', ' Missing '),
    'Action Required — Information System — User Agreement — Missing',
    'blank systems get a label and line breaks never reach the subject'
  );
  const page =
      readPageSource() +
      readSource(new URL('../app/components/OrganizationStatusModal.tsx', import.meta.url), 'utf8') +
      readSource(new URL('../app/application/organization-share-email.ts', import.meta.url), 'utf8'),
    organizationEmail = readSource(new URL('../app/application/organization-report-email.ts', import.meta.url), 'utf8');
  assert.equal(
    (page.match(/subject[=:]outlookDraftSubject\(/g) ?? []).length,
    4,
    'all four draft builders (two user notices, the Status File, and the CSV) use the shared subject'
  );
  assert.match(page, /subject:organizationReportSubject\(/);
  assert.match(
    organizationEmail,
    /return outlookDraftSubject\('For Review'/,
    'organization Compliance Snapshot emails use the shared subject too'
  );
  assert.equal(/subject=`/.test(page), false, 'no draft builds its own subject template');
});

test('every filename format the notices and the User Guide give passes the app’s own storage check', async () => {
  const {notificationFilenameStandard} = await import('../app/notification-utils.ts');
  const {canonicalEvidenceFilename, evidenceFilenamePassesStorageGate} = await import('../app/filename-utils.ts');
  const passes = (name: string, where: string) => {
    assert.ok(
      evidenceFilenamePassesStorageGate(name, 'LM'),
      `${where}: ${name} would be flagged for renaming as ${canonicalEvidenceFilename(name, 'LM')}`
    );
  };
  for (const requirement of [
    'SAAR',
    'DoD Cyber Cert',
    'User Agreement',
    '8140 Cert Memo',
    'Privileged User Training Cert',
    'DTA Training'
  ]) {
    const {format, example} = notificationFilenameStandard(requirement);
    for (const name of example.split(' or ')) passes(name, `${requirement} notice example`);
    for (const name of format.split(' or '))
      passes(
        name
          .replace('Last_First_(ORG)', 'Brown_Jacob_(LM)')
          .replace('PRIV_TYPE_', 'PRIV_DTA_')
          .replace('DDMMMYYYY', '26AUG2026'),
        `${requirement} notice format`
      );
  }
  const guide = readSource(new URL('../app/user-guide/page.tsx', import.meta.url), 'utf8'),
    formats = [...guide.slice(0, guide.indexOf('];')).matchAll(/'(Last_First_\(ORG\)_[A-Za-z0-9_]+_DDMMMYYYY)'/g)].map(
      match => defined(match[1], 'the format')
    );
  assert.equal(formats.length, 7, 'the guide lists every built-in format');
  for (const format of formats)
    passes(
      `${format.replace('Last_First_(ORG)', 'Brown_Jacob_(LM)').replace('PRIV_TYPE_', 'PRIV_DTA_').replace('DDMMMYYYY', '26AUG2026')}.pdf`,
      'User Guide'
    );
});
