import test from 'node:test';
import assert from 'node:assert/strict';
import {canonicalEvidenceFilename, saarLabelFromFilename, validateNewUserSaarFilename} from '../app/filename-utils.ts';
import {
  isDtaPrivilegedType,
  normalizePrivilegedType,
  normalizePrivilegedTypes,
  privilegedTypesFromUsernames
} from '../app/privileged-type-utils.ts';

test('S-DTA spellings normalize to one S-DTA type', () => {
  for (const spelling of ['S-DTA', 's-dta', 'SDTA', 'S_DTA', 'S DTA', '_sdta'])
    assert.equal(normalizePrivilegedType(spelling), 'S-DTA');
  assert.deepEqual(normalizePrivilegedTypes(['SDTA', 'S-DTA', 'dta']), ['S-DTA', 'DTA']);
  assert.deepEqual(privilegedTypesFromUsernames(['jdoe_sdta', 'jdoe_S-DTA']), ['S-DTA']);
  assert.equal(isDtaPrivilegedType('S_DTA'), true);
  assert.equal(isDtaPrivilegedType('DTA'), true);
  assert.equal(normalizePrivilegedType('SDTAX'), 'SDTAX');
  assert.equal(isDtaPrivilegedType('DTA-ADMIN'), false);
});

test('a PRIV_S-DTA_SAAR filename is read as one S-DTA privileged SAAR', () => {
  const filename = 'Brown_Jacob_(LM)_PRIV_S-DTA_SAAR_26AUG2026.pdf';
  assert.deepEqual(saarLabelFromFilename(filename), {role: 'PRIV', privilegedType: 'S-DTA'});
  assert.deepEqual(validateNewUserSaarFilename(filename), {
    valid: true,
    identity: {last: 'Brown', first: 'Jacob'},
    organization: 'LM',
    role: 'Privileged',
    privilegedTypes: ['S-DTA']
  });
  assert.equal(canonicalEvidenceFilename(filename, 'LM'), filename);
  assert.deepEqual(saarLabelFromFilename('Brown_Jacob_(LM)_PRIV_DTA_SAAR_26AUG2026.pdf'), {
    role: 'PRIV',
    privilegedType: 'DTA'
  });
  assert.deepEqual(saarLabelFromFilename('Brown_Jacob_(LM)_PRIV_DTASAAR_26AUG2026.pdf'), {
    role: 'PRIV',
    privilegedType: 'DTA'
  });
});
