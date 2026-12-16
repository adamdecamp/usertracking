import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import test from 'node:test';
import {aliasesFromReviewedItems, approvedAliasUserId} from '../app/application/recognition-alias-service.ts';
import {elementAt} from './support/defined.ts';

const users = [
  {id: 'shaw', systemId: 's1', last: 'Shaw', first: 'Vivian', organization: 'GOV'},
  {id: 'lee', systemId: 's1', last: 'Lee', first: 'Jordan', organization: 'GOV'},
  {id: 'lee-other-system', systemId: 's2', last: 'Lee', first: 'Jordan', organization: 'GOV'}
];
const candidates = [{userId: 'shaw', last: 'Shaw', first: 'Vivian', organization: 'GOV'}];
const reviewed = {
  decisionSource: 'review' as const,
  normalizedPattern: 'LEE|J|GOV',
  last: 'Lee',
  first: 'Jordan',
  organization: 'GOV',
  kind: 'User Agreement',
  filename: 'lee j gov agreement.pdf',
  candidates
};

test('an approved correction binds the alias to the user the operator named, not the first candidate', () => {
  assert.equal(
    approvedAliasUserId(reviewed, 's1', users),
    'lee',
    'the named user in this system, though not a candidate'
  );
  assert.equal(
    approvedAliasUserId({...reviewed, last: 'lee', first: 'JORDAN'}, 's1', users),
    'lee',
    'names match ignoring case'
  );
  assert.equal(
    approvedAliasUserId(reviewed, 's1', []),
    undefined,
    'no named user and no matching candidate: no user, never the first candidate'
  );
  assert.equal(
    approvedAliasUserId({...reviewed, last: 'Shaw', first: 'Vivian'}, 's1', []),
    'shaw',
    'an exactly matching candidate still binds'
  );
  assert.equal(
    approvedAliasUserId(reviewed, 's1', [
      ...users,
      {id: 'lee-2', systemId: 's1', last: 'Lee', first: 'Jordan', organization: 'GOV'}
    ]),
    undefined,
    'two users with the same name are not guessed between'
  );
  assert.equal(approvedAliasUserId(reviewed, 's3', users), undefined, 'users of other systems are not used');
});

test('the renamer passes the system users when it saves approved aliases', () => {
  const result = aliasesFromReviewedItems([], [reviewed], {
    systemId: 's1',
    operator: 'operator',
    atUtc: '2026-12-01T00:00:00.000Z',
    id: () => 'alias-1',
    users
  });
  assert.equal(result.approved, 1);
  assert.equal(elementAt(result.aliases, 0).userId, 'lee');
  const renamer = readSource(new URL('../app/components/DocumentRenamerModal.tsx', import.meta.url), 'utf8');
  assert.match(
    renamer,
    /aliasesFromReviewedItems\([^;]*\{systemId:system\.id,operator:currentActor\(\),atUtc:new Date\(\)\.toISOString\(\),id:uid,users:bridge\.users\}\);/
  );
});
