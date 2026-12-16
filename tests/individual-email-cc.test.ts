import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {
  ccContactChoices,
  individualEmailCc,
  individualEmailCcLimit,
  type OrganizationContact
} from '../app/domain/organization-contacts.ts';
import {readPageSource} from './page-source.ts';

const contact = (
  id: string,
  organization: string,
  position: string,
  name: string,
  ...methods: OrganizationContact['methods']
): OrganizationContact => ({id, organization, position, name, methods});
const contacts = [
  contact('c1', 'ORG', 'ISSO', 'Pat Example', {type: 'Email', value: 'isso@example.test'}),
  contact(
    'c2',
    'ORG',
    'ISSM',
    'Lee Example',
    {type: 'Phone', value: '(555) 555-0100'},
    {type: 'Email', value: 'issm@example.test'}
  ),
  contact('c3', 'ORG', 'Program Manager', 'Sam Example', {type: 'Phone', value: '(555) 555-0101'}),
  contact('c4', 'OTHER', 'ISSO', 'Other Org', {type: 'Email', value: 'other@example.test'}),
  contact('c5', 'org', 'CPSO/FSO/GSSO', 'Kim Example', {type: 'Email', value: 'ISSO@example.test'})
];

test("CC choices are the user's organization contacts that have an email address", () => {
  assert.deepEqual(
    ccContactChoices(contacts, 'org').map(item => item.id),
    ['c5', 'c2', 'c1'],
    'any case match, phone-only contacts and other organizations are excluded, standard position order'
  );
});

test('Distro List and GRP Email contacts are never offered as CC on an email about one user', () => {
  const mailboxes = [
    ...contacts,
    contact('d1', 'ORG', 'Distro List', 'ORG Users', {type: 'Email', value: 'org-users@example.test'}),
    contact('d2', 'ORG', 'grp email', 'ORG Accounts', {type: 'Email', value: 'org-accounts@example.test'})
  ];
  assert.deepEqual(
    ccContactChoices(mailboxes, 'ORG').map(item => item.id),
    ['c5', 'c2', 'c1']
  );
  assert.deepEqual(individualEmailCc(mailboxes, 'ORG', ['d1', 'd2'], 'user@example.test').emails, []);
});

test('custom positions the SAAR lists show as distribution lists or group emails are not offered as CC either', () => {
  const custom = [
    ...contacts,
    contact('d3', 'ORG', 'Distribution List', 'ORG Security', {type: 'Email', value: 'org-security@example.test'}),
    contact('d4', 'ORG', 'Group Mailbox', 'ORG Help', {type: 'Email', value: 'org-help@example.test'}),
    contact('d5', 'ORG', 'Shared Inbox', 'ORG Desk', {type: 'Email', value: 'org-desk@example.test'})
  ];
  assert.deepEqual(
    ccContactChoices(custom, 'ORG').map(item => item.id),
    ['c5', 'c2', 'c1']
  );
  assert.deepEqual(individualEmailCc(custom, 'ORG', ['d3', 'd4', 'd5'], 'user@example.test').emails, []);
});

test('a person whose position only mentions the organization and email is still offered as CC', () => {
  const people = [
    contact('p1', 'ORG', 'Org Email Admin', 'Kim Example', {type: 'Email', value: 'kim@example.test'}),
    contact('p2', 'ORG', 'Organization Email POC', 'Lee Example', {type: 'Email', value: 'lee@example.test'})
  ];
  assert.deepEqual(
    ccContactChoices(people, 'ORG').map(item => item.id),
    ['p1', 'p2']
  );
});

test("CC recipients use each chosen contact's first email, without duplicates or the user's own address", () => {
  assert.deepEqual(individualEmailCc(contacts, 'ORG', ['c1', 'c2', 'c3', 'c4'], 'user@example.test'), {
    emails: ['issm@example.test', 'isso@example.test'],
    labels: ['ISSM Lee Example', 'ISSO Pat Example']
  });
  assert.deepEqual(
    individualEmailCc(contacts, 'ORG', ['c1', 'c5'], 'user@example.test').emails,
    ['isso@example.test'],
    'two contacts sharing an address are copied once'
  );
  assert.deepEqual(
    individualEmailCc(contacts, 'ORG', ['c1'], 'ISSO@example.test'),
    {emails: [], labels: []},
    'the user is never copied on their own email'
  );
  assert.deepEqual(individualEmailCc(contacts, 'ORG', [], 'user@example.test'), {emails: [], labels: []});
  const many = Array.from({length: 25}, (_, index) =>
    contact(`m${index}`, 'ORG', 'ISSO', `Person ${String(index).padStart(2, '0')}`, {
      type: 'Email',
      value: `p${index}@example.test`
    })
  );
  assert.equal(
    individualEmailCc(
      many,
      'ORG',
      many.map(item => item.id),
      'user@example.test'
    ).emails.length,
    individualEmailCcLimit
  );
});

test('the User Record offers CC choices and the draft carries them to Outlook and the audit', () => {
  const page = readPageSource();
  assert.match(
    page,
    /<IndividualEmailCc contacts=\{system\.organizationContacts\?\?\[\]\} organization=\{draft\.organization\} userEmail=\{draft\.email\} selected=\{ccContactIds\}/
  );
  assert.match(page, /onPrepareNotification\(draft,notificationIssues,ccContactIds\)/);
  assert.match(
    page,
    /cc=individualEmailCc\(system\?\.organizationContacts\?\?\[\],user\.organization,ccContactIds,user\.email\)/
  );
  assert.match(page, /\.\.\.\(cc\.emails\.length\?\{cc:cc\.emails\.join\(';'\)\}:\{\}\)/);
  assert.match(
    page,
    /\$\{cc\.labels\.length\?`; CC \$\{cc\.labels\.join\(', '\)\}`:''\}/,
    'the audit names who was copied by position and name'
  );
  assert.match(page, /&cc=\$\{encodeURIComponent\(cc\.emails\.join\(','\)\)\}/, 'the mailto fallback carries CC too');
});

test('the launcher validates CC and sets it on the Outlook draft and both fallbacks', () => {
  const program = readSource(new URL('../portable-launcher/Program.cs', import.meta.url), 'utf8'),
    fallback = readSource(new URL('../portable-launcher/OutlookDraftFallback.cs', import.meta.url), 'utf8');
  assert.match(program, /cc = OutlookDraftFallback\.NormalizeCc\(cc, to\);/);
  assert.match(program, /messageType\.InvokeMember\("CC", BindingFlags\.SetProperty/);
  assert.match(program, /OutlookDraftFallback\.Open\(to, recipients, subject, htmlBody, body, attachmentPaths, cc\)/);
  assert.match(fallback, /writer\.WriteLine\("Cc: " \+ safeCc\)/);
  assert.match(fallback, /"&cc=" \+ Uri\.EscapeDataString/);
});
