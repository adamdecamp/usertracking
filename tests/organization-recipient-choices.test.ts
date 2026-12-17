import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';
import test from 'node:test';
import {elementAt} from './support/defined.ts';
import type {OrganizationContact} from '../app/domain/organization-contacts.ts';
import type {OrganizationNoticePolicy} from '../app/domain/organization-notice-policy.ts';
import {organizationRecipientChoices} from '../app/domain/organization-recipient-choices.ts';

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8');
const contact = (
  id: string,
  organization: string,
  position: string,
  name: string,
  ...methods: OrganizationContact['methods']
): OrganizationContact => ({id, organization, position, name, methods});
const email = (value: string) => ({type: 'Email' as const, value});

const contacts = [
  contact('c1', 'ORG-A', 'ISSO', 'Doe_Jane', email('isso@example.test')),
  contact('c2', 'ORG-A', 'Program Manager', 'Roe_Sam', email('pm@example.test'), email('pm.alt@example.test')),
  contact('c3', 'ORG-A', 'Facility Lead', 'Poe_Lee', email('facility@example.test')),
  contact('c4', 'ORG-A', 'Auditor', 'Moe_Kim', {type: 'Phone', value: '(555) 555-0100'}, email('audit@example.test')),
  contact('c5', 'org-a', 'Distro List', 'ORG-A Users', email('org-a-users@example.test')),
  contact('c6', 'ORG-A', 'GRP Email', 'ORG-A Accounts', email('ORG-A-ACCOUNTS@example.test')),
  contact('c7', 'ORG-A', 'Distribution List', 'ORG-A Security', email('org-a-security@example.test')),
  contact('c8', 'ORG-A', 'Group Mailbox', 'ORG-A Help', email('org-a-help@example.test')),
  contact('c9', 'ORG-A', 'Watch Officer', 'Duplicate', email('ISSO@example.test')),
  contact('c10', 'ORG-A', 'System Administrator', 'Phone Only', {type: 'Phone', value: '(555) 555-0101'}),
  contact('c11', 'ORG-B', 'ISSO', 'Other Org', email('other@example.test'))
];
const policies: OrganizationNoticePolicy[] = [
  {organization: 'Org-A', groupEmails: ['org-a-accounts@example.test', 'org-a-notices@example.test']},
  {organization: 'ORG-B', groupEmails: ['org-b@example.test']}
];

test('SAAR recipient choices group an organization’s group emails, distribution lists and contacts', () => {
  assert.deepEqual(organizationRecipientChoices(contacts, policies, 'org-a'), [
    {
      label: 'Group emails',
      choices: [
        {email: 'org-a-accounts@example.test', label: 'org-a-accounts@example.test (from Direct User Email)'},
        {email: 'org-a-notices@example.test', label: 'org-a-notices@example.test (from Direct User Email)'},
        {email: 'org-a-help@example.test', label: 'ORG-A Help — org-a-help@example.test'}
      ]
    },
    {
      label: 'Distribution lists',
      choices: [
        {email: 'org-a-security@example.test', label: 'ORG-A Security — org-a-security@example.test'},
        {email: 'org-a-users@example.test', label: 'ORG-A Users — org-a-users@example.test'}
      ]
    },
    {
      label: 'Contacts',
      choices: [
        {email: 'pm@example.test', label: 'Roe_Sam, Program Manager — pm@example.test'},
        {email: 'pm.alt@example.test', label: 'Roe_Sam, Program Manager — pm.alt@example.test'},
        {email: 'isso@example.test', label: 'Doe_Jane, ISSO — isso@example.test'},
        {email: 'audit@example.test', label: 'Moe_Kim, Auditor — audit@example.test'},
        {email: 'facility@example.test', label: 'Poe_Lee, Facility Lead — facility@example.test'}
      ]
    }
  ]);
});

test('each address is offered once, in any case, and only email entries are offered', () => {
  const all = organizationRecipientChoices(contacts, policies, 'ORG-A').flatMap(group => group.choices);
  const keys = all.map(choice => choice.email.toLowerCase());
  assert.equal(new Set(keys).size, keys.length, 'no address twice');
  assert.ok(!keys.includes('other@example.test') && !keys.includes('org-b@example.test'), 'other organizations');
  assert.ok(
    all.every(choice => choice.email.includes('@')),
    'phone numbers are never offered'
  );
  assert.equal(
    all.filter(choice => choice.email.toLowerCase() === 'org-a-accounts@example.test').length,
    1,
    'a GRP Email contact with the Direct User Email address appears once'
  );
});

test('an organization with no email contacts, or no organization, gets no choices', () => {
  assert.deepEqual(organizationRecipientChoices(contacts, policies, ''), []);
  assert.deepEqual(organizationRecipientChoices(contacts, [], 'ORG-C'), []);
  assert.deepEqual(organizationRecipientChoices([elementAt(contacts, 9)], [], 'ORG-A'), [], 'phone-only contacts');
  assert.deepEqual(organizationRecipientChoices([], policies, 'ORG-B'), [
    {
      label: 'Group emails',
      choices: [{email: 'org-b@example.test', label: 'org-b@example.test (from Direct User Email)'}]
    }
  ]);
});

test('the picker is a labelled select with optgroups that fills the field and hides when there is nothing to offer', () => {
  const picker = read('../app/components/OrganizationRecipientPicker.tsx');
  assert.match(picker, /if\(!groups\.length\)return null;/);
  assert.match(
    picker,
    /<label><span className=\{compact\?'visually-hidden':undefined\}>Organization contacts<\/span><select aria-label=\{`Organization contacts for \$\{purpose\}`\} value=""/
  );
  assert.match(picker, /compact=false,/, 'the caption shows unless a caller asks for the compact form');
  assert.match(picker, /<option value="">Choose a contact…<\/option>/);
  assert.match(picker, /<optgroup key=\{group\.label\}/);
  assert.match(picker, /onChange=\{event=>\{if\(event\.target\.value\)onPick\(event\.target\.value\)\}\}/);
});

test('every SAAR recipient field offers the right organization’s contacts', () => {
  const actions = read('../app/components/SaarRequestPanel.tsx');
  assert.match(
    actions,
    /signerOrganizationFor=\(stage:SaarStageKey\)=>stage==='accountCreated'\?\(request\.delegatedTo\?\.organization\?\?systemOrganization\):request\.person\.organization/,
    'Part IV goes to the delegated or system owner organization; other stages to the person’s organization'
  );
  assert.match(
    actions,
    /<OrganizationRecipientPicker contacts=\{contacts\} noticePolicies=\{noticePolicies\} organization=\{signerOrganizationFor\(stage\)\} purpose=\{purpose\} disabled=\{off\} onPick=\{change\}\/>/
  );
  // The next step and "Email a different signature…" each name whose signer the list is for.
  assert.match(actions, /recipient\(to,setTo,stage,`Signer email for \$\{label\}`,`the signer of \$\{label\}`\)/);
  assert.match(actions, /`the \$\{saarStageLabels\[otherStage\]\} signer of \$\{label\}`/);
  // A request's Part IV step drafts its batch: the contacts are the batch's organization's, and the To is the batch's.
  assert.match(
    actions,
    /<OrganizationRecipientPicker contacts=\{contacts\} noticePolicies=\{noticePolicies\} organization=\{batch\.organization\} purpose=\{`the \$\{followUp\?'follow-up':'account creation draft'\} for \$\{label\}`\} disabled=\{off\} onPick=\{email=>accountCreation\.setToFor\(batch,followUp,email\)\}\/>/
  );
  const drafts = read('../app/components/SaarAccountCreationDrafts.tsx');
  assert.match(
    drafts,
    /<OrganizationRecipientPicker contacts=\{contacts\} noticePolicies=\{noticePolicies\} organization=\{batch\.organization\} purpose=\{`the \$\{followUp\?'follow-up':'account creation draft'\} to \$\{target\}`\}[^>]*onPick=\{email=>setToFor\(batch,followUp,email\)\}\/>/,
    'each account-creation draft and follow-up offers its own organization'
  );
  assert.match(
    drafts,
    /part=siblings\.length>1\?` \(draft \$\{siblings\.indexOf\(batch\)\+1\} of \$\{siblings\.length\}\)`:'',target=`\$\{batch\.organization\}\$\{part\}`;/,
    'several drafts to one organization each get their own accessible name'
  );
  assert.match(drafts, /aria-label=\{`\$\{followUp\?'Follow-up':'Account creator'\} email for \$\{target\}`\}/);
  const list = read('../app/components/SaarRequests.tsx');
  assert.match(
    list,
    /<OrganizationRecipientPicker contacts=\{system\.organizationContacts\?\?\[\]\} noticePolicies=\{system\.organizationNoticePolicies\?\?\[\]\} organization=\{draft\.delegatedTo\.organization\} purpose="the Account Creator Email"/
  );
  assert.equal(
    list.match(/noticePolicies=\{system\.organizationNoticePolicies\?\?\[\]\}/g)?.length,
    4,
    'the request form, batch intake, account-creation drafts and the request panel all get the group emails'
  );
  const intake = read('../app/components/SaarBatchIntake.tsx');
  assert.match(
    intake,
    /<OrganizationRecipientPicker contacts=\{contacts\} noticePolicies=\{noticePolicies\} organization=\{input\.delegatedTo\.organization\} purpose=\{`the Account Creator Email for \$\{label\}`\} disabled=\{busy\} compact onPick=/,
    'the review table hides the caption like its other fields'
  );
});

test('the User Guide names the new positions and the Organization contacts list', () => {
  const guide = read('../app/user-guide/page.tsx');
  assert.match(guide, /<b>Distro List<\/b>, or <b>GRP Email<\/b>/);
  assert.match(
    guide,
    /These contacts, and those with a custom position that names a shared mailbox \(such as Distribution List or Group Mailbox\), are not offered for <b>CC<\/b> on an email about one user\./
  );
  assert.match(
    guide,
    /<b>Organization contacts<\/b> lists that organization&apos;s group emails, distribution lists and other contacts/
  );
  assert.match(guide, /The list is not shown for an organization with no contact email addresses or group emails\./);
});
