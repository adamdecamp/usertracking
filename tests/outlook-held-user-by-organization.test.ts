import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {outlookHeldOrganizationChange, outlookHeldUserChoices} from '../app/application/outlook-intake.ts';

const users = [
  {id: 'shaw', organization: 'GOV', last: 'Shaw'},
  {id: 'miller', organization: 'gov', last: 'Miller'},
  {id: 'okafor', organization: 'NAVY', last: 'Okafor'}
];
const draft = {
  userId: '',
  organization: '',
  kind: 'User Agreement',
  date: '2026-11-15',
  role: '' as const,
  privilegedType: ''
};

test('choosing an organization narrows the user list to that organization', () => {
  assert.deepEqual(
    outlookHeldUserChoices(users, '').map(user => user.id),
    ['shaw', 'miller', 'okafor'],
    'with no organization, every user is offered'
  );
  assert.deepEqual(
    outlookHeldUserChoices(users, 'GOV').map(user => user.id),
    ['shaw', 'miller'],
    'organizations match ignoring case'
  );
  assert.deepEqual(
    outlookHeldUserChoices(users, 'NAVY').map(user => user.id),
    ['okafor']
  );
  assert.deepEqual(outlookHeldUserChoices(users, 'ARMY'), [], 'an organization with no users offers none');
  assert.deepEqual(
    outlookHeldUserChoices(users, 'NAVY', 'shaw').map(user => user.id),
    ['shaw', 'okafor'],
    'a user already chosen stays listed'
  );
});

test('changing the organization clears a chosen user who is not in it', () => {
  assert.deepEqual(outlookHeldOrganizationChange({...draft, userId: 'shaw', organization: 'GOV'}, 'NAVY', users), {
    ...draft,
    userId: '',
    organization: 'NAVY'
  });
  assert.deepEqual(
    outlookHeldOrganizationChange({...draft, userId: 'miller'}, 'GOV', users),
    {...draft, userId: 'miller', organization: 'GOV'},
    'a user in the chosen organization stays chosen'
  );
  assert.deepEqual(
    outlookHeldOrganizationChange({...draft, userId: 'shaw', organization: 'GOV'}, '', users),
    {...draft, userId: 'shaw', organization: ''},
    'clearing the organization keeps the user'
  );
});

test('the Needs Attention correction uses the narrowed list', () => {
  const view = readSource(new URL('../app/components/OutlookNeedsAttention.tsx', import.meta.url), 'utf8');
  assert.match(
    view,
    /userChoices=editing\?outlookHeldUserChoices\(systemUsers,draft\.organization,draft\.userId\):\[\];/
  );
  assert.match(view, /\{userChoices\.map\(user=><option key=\{user\.id\} value=\{user\.id\}>/);
  assert.match(
    view,
    /<option value="">\{userChoices\.length\?'Choose…':`No users in \$\{draft\.organization\}`\}<\/option>/
  );
  assert.match(
    view,
    /onChange=\{event=>setDraft\(current=>current&&outlookHeldOrganizationChange\(current,event\.target\.value,systemUsers\)\)\}/
  );
});
