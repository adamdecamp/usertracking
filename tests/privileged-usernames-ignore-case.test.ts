import assert from 'node:assert/strict';
import test from 'node:test';
import {parsePrivilegedUsernames, privilegedTypesFromUsernames} from '../app/privileged-type-utils.ts';

test('privileged usernames are listed once each, ignoring case as Windows does', () => {
  assert.deepEqual(
    parsePrivilegedUsernames('JDOE_SA, jdoe_sa, jdoe_dba'),
    ['JDOE_SA', 'jdoe_dba'],
    'the first spelling is kept'
  );
  assert.deepEqual(parsePrivilegedUsernames(' a_sa ,, b_sa,A_SA '), ['a_sa', 'b_sa']);
  assert.deepEqual(parsePrivilegedUsernames(''), []);
  assert.deepEqual(privilegedTypesFromUsernames(parsePrivilegedUsernames('jdoe_sa, JDOE_SA')), ['SA']);
});

test('at most 50 different usernames are kept', () => {
  const many = Array.from({length: 60}, (_, index) => `user${index}_sa`).join(',');
  assert.equal(parsePrivilegedUsernames(many).length, 50);
  const repeated = [
    'ONE_SA',
    ...Array.from({length: 55}, (_, index) => (index % 2 ? 'one_sa' : `user${index}_sa`))
  ].join(',');
  assert.equal(parsePrivilegedUsernames(repeated).length, 29, 'repeats do not use up the 50');
});
