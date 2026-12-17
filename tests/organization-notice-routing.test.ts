import {readSource} from './support/read-source.ts';
import test from 'node:test';
import assert from 'node:assert/strict';

import {
  activeUserEmails,
  activeUsersWithoutEmail,
  allUsersEmailBatches,
  groupEmailedOrganizations
} from '../app/application/all-users-email.ts';
import {suggestedSaarRecipient} from '../app/application/saar-routing.ts';
import {
  outlookIntakeGroupSenders,
  outlookIntakeLookbackDays,
  outlookIntakeRequest,
  sentOnBehalf
} from '../app/application/outlook-intake.ts';
import type {SaarRequest} from '../app/domain/saar-requests.ts';

const policies = [{organization: 'LM', groupEmails: ['lm-accounts@example.test', 'lm-security@example.test']}],
  users = [
    {
      systemId: 's1',
      email: 'vivian.shaw@example.test',
      disabled: false,
      organization: 'GOV',
      last: 'Shaw',
      first: 'Vivian'
    },
    {
      systemId: 's1',
      email: 'sofia.lindqvist@example.test',
      disabled: false,
      organization: 'lm',
      last: 'Lindqvist',
      first: 'Sofia'
    },
    {systemId: 's1', email: '', disabled: false, organization: 'LM', last: 'Reyes', first: 'Mateo'},
    {
      systemId: 's1',
      email: 'maria.jones@example.test',
      disabled: false,
      organization: 'NGC',
      last: 'Jones',
      first: 'Maria'
    }
  ];

test('All Users Email leaves out a locked organization’s users and adds its group email once', () => {
  assert.deepEqual(activeUserEmails(users, 's1', policies), [
    'lm-accounts@example.test',
    'lm-security@example.test',
    'maria.jones@example.test',
    'vivian.shaw@example.test'
  ]);
  assert.equal(activeUsersWithoutEmail(users, 's1', policies), 0, 'an LM user without email is reached through LM');
  assert.equal(activeUsersWithoutEmail(users, 's1'), 1);
  assert.deepEqual(
    groupEmailedOrganizations(users, 's1', policies).map(policy => policy.organization),
    ['LM']
  );
  assert.deepEqual(
    groupEmailedOrganizations(
      users.filter(user => user.organization.toUpperCase() !== 'LM'),
      's1',
      policies
    ),
    [],
    'an organization with no enabled users adds no group email'
  );
  assert.equal(allUsersEmailBatches(users, 's1', policies).flat().length, 4);
  const component = readSource(new URL('../app/components/AllUsersEmail.tsx', import.meta.url), 'utf8');
  assert.match(component, /allUsersEmailBatches\(users,system\.id,policies\)/);
  assert.match(component, /group email instead of users for/);
});

test('the SAAR requester stage suggests the organization’s group email', () => {
  const request = {
    person: {last: 'Lindqvist', first: 'Sofia', organization: 'LM', email: 'sofia.lindqvist@example.test'}
  } as unknown as SaarRequest;
  assert.equal(suggestedSaarRecipient(request, 'requester', [], 'GOV', policies), 'lm-accounts@example.test');
  assert.equal(suggestedSaarRecipient(request, 'requester', [], 'GOV'), 'sofia.lindqvist@example.test');
  const actions = readSource(new URL('../app/components/SaarRequestPanel.tsx', import.meta.url), 'utf8'),
    list = readSource(new URL('../app/components/SaarRequests.tsx', import.meta.url), 'utf8');
  // The panel's suggestions all go through one helper, so every stage it suggests for gets the group emails.
  assert.match(actions, /suggestedSaarRecipient\(request,stage,contacts,systemOrganization,noticePolicies\)/);
  assert.equal(actions.match(/suggestedSaarRecipient\(/g)?.length, 1, 'one helper makes every suggestion');
  assert.match(list, /noticePolicies=\{system\.organizationNoticePolicies\?\?\[\]\}/);
});

test('Outlook intake sends group emails with their organization and flags their files for a closer look', () => {
  assert.deepEqual(outlookIntakeGroupSenders(policies), [
    {email: 'lm-accounts@example.test', organization: 'LM'},
    {email: 'lm-security@example.test', organization: 'LM'}
  ]);
  const request = JSON.parse(outlookIntakeRequest(users, 's1', outlookIntakeLookbackDays, policies));
  assert.deepEqual(request.groupSenders, outlookIntakeGroupSenders(policies));
  assert.equal('groupSenders' in JSON.parse(outlookIntakeRequest(users, 's1', outlookIntakeLookbackDays)), false);
  assert.ok(
    JSON.parse(outlookIntakeRequest([], 's1', outlookIntakeLookbackDays, policies)).groupSenders.length,
    'a system whose only senders are group emails can still check Outlook'
  );
  const file = {filename: 'Lindqvist_Sofia_(LM)_DTA_Training_26AUG2026.pdf', sender: 'LM-Accounts@example.test'};
  assert.equal(sentOnBehalf(file as never, users, 's1', policies), true);
  assert.equal(sentOnBehalf(file as never, users, 's1'), false);
  const panel = readSource(new URL('../app/components/OutlookIntakePanel.tsx', import.meta.url), 'utf8'),
    page = readSource(new URL('../app/page.tsx', import.meta.url), 'utf8'),
    launcher = readSource(new URL('../portable-launcher/OutlookIntake.cs', import.meta.url), 'utf8');
  assert.match(panel, /outlookIntakeRequest\(users,systemId,days,noticePolicies\)/);
  assert.match(
    page,
    /noticePolicies=\{systems\.find\(item=>item\.id===effectiveSelected\)\?\.organizationNoticePolicies\}/
  );
  assert.match(launcher, /A group email is accepted only for its own organization's files/);
});
