import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';
import {batchByOrganization, batchLabel} from '../app/application/organization-batches.ts';
import {allUsersEmailBatches, allUsersEmailBatchesByOrganization} from '../app/application/all-users-email.ts';
import {directOverdueOrMissing, overdueOrMissingIssues} from '../app/application/outstanding-requirements.ts';
import {groupOutstandingNotificationBody, individualNotificationBody} from '../app/notification-utils.ts';
import {recordBatchIssueNotificationHistory} from '../app/workflow-utils.ts';
import type {SystemRecord, UserRecord} from '../app/domain/tracker-models.ts';
import {elementAt} from './support/defined.ts';

// Synthetic data only.
const asOf = new Date('2026-12-10T12:00:00Z'),
  system: SystemRecord = {
    id: 's1',
    name: 'Synthetic System',
    type: 'Test',
    organization: 'GOV',
    archived: false,
    organizationNoticePolicies: [{organization: 'LM', groupEmails: ['LM-Accounts@example.test']}]
  },
  user = (id: string, organization: string, overrides: Partial<UserRecord> = {}): UserRecord => ({
    id,
    systemId: 's1',
    organization,
    affiliatedOrganizations: [],
    last: `Last${id}`,
    first: `First${id}`,
    middle: '',
    email: `${id}@example.test`,
    disabled: false,
    roles: ['General'],
    privilegedUsernames: [],
    privilegedTypes: [],
    artifacts: [],
    changes: [],
    ...overrides
  });

test('batches hold one organization each, sorted, case-insensitive, and split at the BCC limit', () => {
  const people = [
      ...Array.from({length: 45}, (_, index) => ({org: 'NGC', email: `n${index}@example.test`})),
      {org: 'gov', email: 'a@example.test'},
      {org: 'GOV', email: 'b@example.test'},
      {org: 'GOV', email: 'not-an-email'}
    ],
    batches = batchByOrganization(
      people,
      item => item.org,
      item => item.email
    );
  assert.deepEqual(
    batches.map(batch => [batch.organization, batch.number, batch.total, batch.emails.length]),
    [
      ['gov', 1, 1, 2],
      ['NGC', 1, 2, 40],
      ['NGC', 2, 2, 5]
    ]
  );
  assert.equal(new Set(batches.map(batch => batch.key)).size, batches.length, 'keys are unique');
  assert.equal(elementAt(batches, 0).items.length, 2, 'the invalid address is left out');
  assert.equal(batchLabel(elementAt(batches, 1)), 'Open NGC Batch 1 of 2 (40)');
  assert.equal(batchLabel({number: 1, total: 3, emails: ['x@example.test']}), 'Open Batch 1 of 3 (1)');
});

test('all-users batches by organization use the group email for a group-emailed organization', () => {
  const users = [user('u1', 'GOV'), user('u2', 'NGC'), user('u3', 'LM'), user('u4', 'GOV', {disabled: true})],
    batches = allUsersEmailBatchesByOrganization(users, 's1', system.organizationNoticePolicies);
  assert.deepEqual(
    batches.map(batch => [batch.organization, batch.emails]),
    [
      ['GOV', ['u1@example.test']],
      ['LM', ['lm-accounts@example.test']],
      ['NGC', ['u2@example.test']]
    ]
  );
  const everyone = new Set(allUsersEmailBatches(users, 's1', system.organizationNoticePolicies).flat());
  assert.deepEqual(new Set(batches.flatMap(batch => batch.emails)), everyone, 'the same people as the mixed batches');
});

test('directly emailed users with overdue or missing documents, leaving out group-emailed organizations', () => {
  const users = [user('u1', 'GOV'), user('u2', 'LM'), user('u3', 'NGC', {disabled: true}), user('u4', 'NGC')];
  assert.deepEqual(
    directOverdueOrMissing(system, users, 'all', asOf).map(entry => entry.user.id),
    ['u1', 'u4']
  );
  assert.deepEqual(
    directOverdueOrMissing(system, users, 'NGC', asOf).map(entry => entry.user.id),
    ['u4']
  );
  for (const entry of directOverdueOrMissing(system, users, 'all', asOf))
    assert.deepEqual(entry.issues, overdueOrMissingIssues(entry.user, asOf));
});

test('the group BCC message lists the batch documents and asks each recipient to check theirs', () => {
  const body = groupOutstandingNotificationBody([
    {state: 'Missing', requirement: 'User Agreement'},
    {state: 'Overdue', requirement: 'DoD Cyber Cert'},
    {state: 'Missing', requirement: 'User Agreement'}
  ]);
  assert.match(body, /• DoD Cyber Cert\n• User Agreement\n/);
  assert.match(body, /Not every document applies to everyone/);
  assert.match(body, /REQUIRED FILE NAMES/);
  assert.match(body, /never ask you to provide a password/);
  assert.doesNotMatch(body, /Contact Attempt/);
  assert.throws(() => groupOutstandingNotificationBody([]));
  // The individual message is unchanged by the shared guidance.
  assert.match(individualNotificationBody([{state: 'Missing', requirement: 'User Agreement'}]), /Contact Attempt 1/);
});

test('each user in an all-documents batch gets a history entry with only their own documents', () => {
  const users = [user('u1', 'GOV'), user('u2', 'GOV'), user('u3', 'GOV')],
    next = recordBatchIssueNotificationHistory(
      users,
      new Map([
        ['u1', [{state: 'Missing', requirement: 'User Agreement'}]],
        ['u2', [{state: 'Overdue', requirement: 'DoD Cyber Cert'}]]
      ]),
      '2026-12-10T12:00:00.000Z',
      'Synthetic Operator',
      1,
      2
    );
  assert.match(
    elementAt(next, 0).changes!.at(-1)!.description,
    /requirements: User Agreement \(Missing\); BCC batch 1 of 2/
  );
  assert.match(elementAt(next, 1).changes!.at(-1)!.description, /requirements: DoD Cyber Cert \(Overdue\)/);
  assert.equal(next[2], users[2], 'a user not in the batch is unchanged');
});

test('Contact Users offers organization batches in every view', () => {
  const automation = readSource(new URL('../app/components/MessageAutomation.tsx', import.meta.url), 'utf8'),
    allUsers = readSource(new URL('../app/components/AllUsersEmail.tsx', import.meta.url), 'utf8');
  assert.match(automation, /Batch by Organization/);
  assert.match(automation, /batches:DraftBatch\[\]=byOrganization\?byOrganizationBatches\(notices,false\)/);
  assert.match(
    automation,
    /allDocumentUsers=allDocuments\?directOverdueOrMissing\(systemsById\.get\(sys\),users,selectedOrg,asOf\):\[\]/
  );
  assert.match(automation, /organizationUserBatches=allDocuments\?byOrganizationBatches\(allDocumentUsers,true\)/);
  assert.match(automation, /aria-label="Email Each Organization's Users"/);
  assert.match(automation, /body=batch\.allIssues\?groupOutstandingNotificationBody\(batchIssues\)/);
  assert.match(automation, /JSON\.stringify\(\{bcc:batch\.emails\.join\(';'\),subject,body,templateTypes,/);
  assert.match(allUsers, /Batch by Organization/);
  assert.match(allUsers, /allUsersEmailBatchesByOrganization\(users,system\.id,policies\)/);
});
