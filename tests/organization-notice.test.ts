import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';
import {PDFDocument} from 'pdf-lib';

import {
  createOrganizationNoticePdf,
  organizationNoticeCsv,
  organizationNoticeEmail,
  organizationNoticeEntries,
  organizationNoticeFilename,
  organizationNoticeTemplates,
  prepareOrganizationNotice,
  type OrganizationNoticeInput,
  type OrganizationNoticeServices
} from '../app/application/organization-notice.ts';
import {recordOrganizationNoticeHistory, isComplianceNotificationChange} from '../app/workflow-utils.ts';
import type {SystemRecord, UserRecord} from '../app/domain/tracker-models.ts';
import {elementAt} from './support/defined.ts';

const system: SystemRecord = {id: 's1', name: 'Synthetic System', type: 'Test', organization: 'GOV', archived: false},
  person = (id: string, last: string, first: string, organization = 'LM'): UserRecord => ({
    id,
    systemId: 's1',
    organization,
    last,
    first,
    middle: '',
    email: `${first}.${last}@example.test`.toLowerCase(),
    disabled: false,
    roles: ['General'],
    privilegedUsernames: [],
    privilegedTypes: [],
    affiliatedOrganizations: [],
    artifacts: [],
    changes: []
  }),
  reyes = person('u2', 'Reyes', 'Mateo'),
  lindqvist = person('u1', 'Lindqvist', 'Sofia'),
  input = (
    entries = [
      {user: reyes, issues: [{state: 'Missing' as const, requirement: 'User Agreement'}]},
      {
        user: lindqvist,
        issues: [
          {state: 'Overdue' as const, requirement: 'DoD Cyber Cert'},
          {state: 'Overdue' as const, requirement: 'DoD Cyber Cert'}
        ]
      }
    ]
  ): OrganizationNoticeInput => ({
    system,
    organization: 'LM',
    groupEmails: ['lm-accounts@example.test', 'lm-security@example.test'],
    entries,
    operator: 'Synthetic Operator',
    generatedAt: new Date('2026-12-09T15:00:00Z'),
    noticeId: 'A1B2C3D4'
  });

test('entries are sorted by name with repeated requirements removed, and templates follow the requirements', () => {
  const entries = organizationNoticeEntries(input().entries);
  assert.deepEqual(
    entries.map(entry => [entry.user.last, entry.issues.length]),
    [
      ['Lindqvist', 1],
      ['Reyes', 1]
    ]
  );
  assert.deepEqual(organizationNoticeTemplates(entries), ['user-agreement']);
  assert.equal(organizationNoticeEntries([{user: reyes, issues: []}]).length, 0);
});

test('the report name matches the launcher pattern and the spreadsheet is the compliance CSV of the same users', () => {
  const filename = organizationNoticeFilename({...input(), organization: 'L&M / Ops.'});
  assert.match(filename, /^Organization-Notice_[A-Za-z0-9_-]{1,160}\.pdf$/);
  assert.equal(filename, 'Organization-Notice_L-M-Ops_20261209_A1B2C3D4.pdf');
  const csv = organizationNoticeCsv(input());
  assert.ok(csv.csv.startsWith('﻿"Compliance","Last name","First name","Official email","Storage organization",'));
  assert.equal(csv.rowCount, 2);
  assert.match(csv.filename, /_LM_Compliance_20261209\.csv$/);
});

test('the email goes to the organization, lists each user and the file names, and stays within Outlook limits', () => {
  const email = organizationNoticeEmail(input(), ['user-agreement']);
  assert.match(email.subject, /^Action Required — Synthetic System — Account Documents — LM$/);
  assert.match(email.body, /LM has asked that its users not be emailed directly/);
  assert.match(
    email.body,
    /• Lindqvist, Sofia: DoD Cyber Cert \(Overdue\)\n• Reyes, Mateo: User Agreement \(Missing\)/
  );
  assert.match(email.body, /REQUIRED FILE NAMES/);
  assert.match(email.body, /with the forms they need/);
  const many = organizationNoticeEmail(
    input(
      Array.from({length: 120}, (_, index) => ({
        user: person(`m${index}`, `Last${String(index).padStart(3, '0')}`, 'Synthetic'),
        issues: [{state: 'Missing' as const, requirement: 'DoD Cyber Cert'}]
      }))
    ),
    []
  );
  assert.match(many.body, /and 80 more in the attached report/);
  assert.ok(many.body.length < 20000);
});

test('the PDF lists every user over as many pages as it needs', async () => {
  const bytes = await createOrganizationNoticePdf(
      input(
        Array.from({length: 90}, (_, index) => ({
          user: person(`p${index}`, `Last${index}`, 'Synthetic'),
          issues: [{state: 'Overdue' as const, requirement: 'DoD Cyber Cert'}]
        }))
      )
    ),
    pdf = await PDFDocument.load(bytes);
  assert.ok(pdf.getPageCount() >= 2);
  assert.match(pdf.getTitle() ?? '', /Organization Notice - LM - Synthetic System/);
  await assert.rejects(createOrganizationNoticePdf(input([])), /No user/);
});

test('preparing a notice stores the report, audits, records history, then opens one draft to the group email', async () => {
  const calls: string[] = [];
  let request: Parameters<OrganizationNoticeServices['draft']>[0] | undefined,
    history: string[] = [];
  const services: OrganizationNoticeServices = {
    portable: true,
    storeReport: async filename => {
      calls.push('store');
      return {filename, sha256: 'a'.repeat(64)};
    },
    audit: async action => {
      calls.push(`audit:${action}`);
      return true;
    },
    recordHistory: async (ids, describe) => {
      calls.push('history');
      history = ids.map(id => describe(id === reyes.id ? reyes : lindqvist));
    },
    draft: async value => {
      calls.push('draft');
      request = value;
      return 'OP1';
    }
  };
  const result = await prepareOrganizationNotice(input(), services);
  assert.deepEqual(
    calls.map(call => call.split(':')[0]),
    ['store', 'audit', 'history', 'draft']
  );
  assert.match(
    elementAt(calls, 1),
    /^audit:PREPARE ORGANIZATION NOTICE: organization LM; group email lm-accounts@example\.test, lm-security@example\.test; 2 users; 2 requirements; notice A1B2C3D4; report Organization-Notice_LM_20261209_A1B2C3D4\.pdf; SHA-256 a{64}; spreadsheet .+\.csv; managed templates user-agreement$/
  );
  assert.equal(request!.to, 'lm-accounts@example.test; lm-security@example.test');
  assert.equal(request!.reportFilename, 'Organization-Notice_LM_20261209_A1B2C3D4.pdf');
  assert.deepEqual(request!.templateTypes, ['user-agreement']);
  assert.ok(request!.attachmentText.startsWith('﻿"Compliance"'));
  assert.match(
    elementAt(history, 0),
    /via organization group email lm-accounts@example\.test, lm-security@example\.test/
  );
  assert.match(result.message, /queued to lm-accounts@example\.test/);

  await assert.rejects(
    prepareOrganizationNotice(input(), {...services, portable: false}),
    /opened from its Windows launcher/
  );
  await assert.rejects(
    prepareOrganizationNotice(input(), {...services, audit: async () => false}),
    /audit record could not be written/
  );
});

test('notice history counts as a contact attempt and clears with the other notice entries', () => {
  const next = elementAt(
    recordOrganizationNoticeHistory(
      [reyes],
      [reyes.id],
      () => 'Organization notice prepared',
      '2026-12-09T15:00:00.000Z',
      'Synthetic Operator'
    ),
    0
  );
  assert.equal(next.changes!.filter(isComplianceNotificationChange).length, 1);
  assert.equal(elementAt(next.changes!, 0).description, 'Organization notice prepared');
});

test('Notifications and the User Record route a locked organization through its notice', () => {
  const messages = readSource(new URL('../app/components/MessageAutomation.tsx', import.meta.url), 'utf8'),
    modal = readSource(new URL('../app/components/UserModal.tsx', import.meta.url), 'utf8'),
    page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
  assert.match(
    messages,
    /policyOf=new Map\(actionable\.map\(notice=>\[notice\.user,noticePolicyFor\(policies,notice\.user\.organization\)\]\)\),notices=actionable\.filter\(notice=>!policyOf\.get\(notice\.user\)\)/
  );
  assert.match(messages, /onOrganizationNotice\(/);
  assert.match(modal, /Prepare Organization Notice/);
  assert.match(page, /if\(noticePolicyFor\(system\?\.organizationNoticePolicies\?\?\[\],user\.organization\)\)/);
  assert.match(page, /onOrganizationNotice=\{/);
});
