import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';
import {
  individualOutstandingDrafts,
  outstandingIssues,
  overdueOrMissingIssues,
  overdueOrMissingNotices
} from '../app/application/outstanding-requirements.ts';
import {requiredKinds} from '../app/user-status-utils.ts';
import type {SystemRecord, UserRecord} from '../app/domain/tracker-models.ts';
import {elementAt} from './support/defined.ts';

const asOf = new Date('2026-12-09T12:00:00Z'),
  system: SystemRecord = {
    id: 's1',
    name: 'Synthetic System',
    type: 'Test',
    organization: 'GOV',
    archived: false,
    organizationNoticePolicies: [
      {organization: 'LM', groupEmails: ['lm-accounts@example.test']},
      {organization: 'ACME', groupEmails: ['acme-accounts@example.test']}
    ]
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

test('a user with no evidence has every required document listed as missing', () => {
  const record = user('u1', 'LM'),
    issues = overdueOrMissingIssues(record, asOf);
  assert.deepEqual(
    issues.map(issue => issue.requirement),
    requiredKinds(record)
  );
  assert.ok(issues.length > 1, 'the notice must cover more than one document');
  assert.ok(issues.every(issue => issue.state === 'Missing'));
});

test('documents under an active exception and disabled users are left out', () => {
  const record = user('u1', 'LM'),
    excepted = elementAt(requiredKinds(record), 0),
    withException = user('u1', 'LM', {
      exceptions: [
        {
          id: 'e1',
          artifact: excepted,
          reason: 'Synthetic exception',
          approvedBy: 'Synthetic Approver',
          createdAt: '2026-12-01T12:00:00.000Z',
          createdBy: 'Synthetic Operator',
          expiresOn: '2027-01-31'
        }
      ]
    });
  assert.equal(
    overdueOrMissingIssues(withException, asOf).some(issue => issue.requirement === excepted),
    false
  );
  assert.deepEqual(overdueOrMissingIssues(user('u2', 'LM', {disabled: true}), asOf), []);
});

test('one notice per group-emailed organization, covering every overdue or missing document', () => {
  const users = [
      user('u1', 'LM'),
      user('u2', 'lm'),
      user('u3', 'ACME'),
      user('u4', 'GOV'),
      user('u5', 'LM', {systemId: 's2'}),
      user('u6', 'ACME', {disabled: true})
    ],
    notices = overdueOrMissingNotices(system, users, 'all', asOf);
  assert.deepEqual(
    notices.map(group => [group.policy.organization, group.entries.map(entry => entry.user.id)]),
    [
      ['LM', ['u1', 'u2']],
      ['ACME', ['u3']]
    ]
  );
  assert.ok(notices.every(group => group.entries.every(entry => entry.issues.length > 1)));
  assert.deepEqual(
    overdueOrMissingNotices(system, users, 'LM', asOf).map(group => group.policy.organization),
    ['LM']
  );
  assert.deepEqual(overdueOrMissingNotices(system, users, 'GOV', asOf), []);
  assert.deepEqual(overdueOrMissingNotices({...system, archived: true}, users, 'all', asOf), []);
  assert.deepEqual(overdueOrMissingNotices(undefined, users, 'all', asOf), []);
});

test('Message Automation offers all overdue and missing documents for organization notices', () => {
  const source = readSource(new URL('../app/components/MessageAutomation.tsx', import.meta.url), 'utf8');
  assert.match(source, /Include All Overdue and Missing Documents/);
  assert.match(source, /overdueOrMissingNotices\(systemsById\.get\(sys\),users,selectedOrg,asOf\)/);
  assert.match(source, /onOrganizationNotice\(group\.policy\.organization,group\.entries\)/);
});

test('each directly emailed user gets one draft covering all outstanding requirements', () => {
  const users = [
      user('u1', 'GOV', {last: 'Zeller'}),
      user('u2', 'GOV', {last: 'Abbott'}),
      user('u3', 'GOV', {email: 'not-an-email'}),
      user('u4', 'LM'),
      user('u5', 'GOV', {disabled: true}),
      user('u6', 'GOV', {systemId: 's2'}),
      user('u7', 'OTHER')
    ],
    drafts = individualOutstandingDrafts(system, users, 'all', asOf);
  assert.deepEqual(
    drafts.ready.map(entry => entry.user.id),
    ['u2', 'u7', 'u1']
  );
  assert.deepEqual(
    drafts.withoutEmail.map(entry => entry.user.id),
    ['u3']
  );
  for (const entry of drafts.ready) {
    assert.deepEqual(entry.issues, outstandingIssues(entry.user, asOf));
    assert.ok(entry.issues.length > 1);
  }
  assert.deepEqual(
    individualOutstandingDrafts(system, users, 'OTHER', asOf).ready.map(entry => entry.user.id),
    ['u7']
  );
  assert.deepEqual(individualOutstandingDrafts(system, users, 'LM', asOf).ready, []);
  assert.deepEqual(individualOutstandingDrafts({...system, archived: true}, users, 'all', asOf).ready, []);
});

test('outstanding requirements include due-soon documents; organization notices do not', () => {
  const record = user('u1', 'GOV');
  assert.deepEqual(overdueOrMissingIssues(record, asOf), outstandingIssues(record, asOf, {dueSoon: false}));
});

test('Message Automation prepares per-user drafts through the User Record email path', () => {
  const component = readSource(new URL('../app/components/IndividualOutstandingEmails.tsx', import.meta.url), 'utf8'),
    automation = readSource(new URL('../app/components/MessageAutomation.tsx', import.meta.url), 'utf8'),
    page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8');
  assert.match(component, /individualOutstandingDrafts\(system,users,organization\)/);
  assert.match(component, /Email Each User All Outstanding Requirements/);
  assert.match(automation, /<IndividualOutstandingEmails/);
  assert.match(
    page,
    /onIndividualDraft=\{async\(user,issues\)=>\(await prepareIndividualNotificationDraft\(user,issues\)\)\.message/
  );
});
