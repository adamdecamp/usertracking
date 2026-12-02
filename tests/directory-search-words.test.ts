import assert from 'node:assert/strict';
import test from 'node:test';
import {userMatchesDirectoryQuery} from '../app/affiliated-organization-utils.ts';

const user = {
  last: 'Shaw',
  first: 'Vivian',
  email: 'vivian.shaw@example.test',
  organization: 'GOV',
  affiliatedOrganizations: ['Army Cyber'],
  privilegedUsernames: ['vivian.adm'],
  privilegedTypes: ['Domain Admin']
};

test('a full name finds the user in either order, with or without the comma the directory shows', () => {
  for (const query of ['Vivian Shaw', 'Shaw, Vivian', 'shaw vivian', '  VIVIAN   SHAW  '])
    assert.equal(userMatchesDirectoryQuery(user, query), true, query);
});

test('words can come from different fields', () => {
  assert.equal(userMatchesDirectoryQuery(user, 'shaw gov'), true);
  assert.equal(userMatchesDirectoryQuery(user, 'army cyber vivian'), true);
  assert.equal(userMatchesDirectoryQuery(user, 'domain admin'), true);
});

test('every word must match, and an empty search shows everyone', () => {
  assert.equal(userMatchesDirectoryQuery(user, 'Vivian Miller'), false);
  assert.equal(userMatchesDirectoryQuery(user, 'shaw lm'), false);
  assert.equal(userMatchesDirectoryQuery(user, '   '), true);
  assert.equal(userMatchesDirectoryQuery(user, ', ;'), true);
});
