import assert from 'node:assert/strict';
import test from 'node:test';
import type {ComplianceException} from '../app/domain/tracker-models.ts';
import {activeComplianceException} from '../app/workflow-utils.ts';

const exception = (change: Partial<ComplianceException> = {}): ComplianceException => ({
  id: 'e1',
  artifact: 'SAAR',
  reason: 'Awaiting signature',
  approvedBy: 'ISSM',
  createdAt: '2026-06-01T15:00:00.000Z',
  createdBy: 'Test Operator',
  expiresOn: '2026-12-31',
  ...change
});
const on = (date: string) => new Date(`${date}T12:00:00Z`);

test('an exception does not cover a reporting date before it was approved', () => {
  assert.equal(activeComplianceException([exception()], 'SAAR', on('2026-05-15'), 'UTC'), undefined);
  assert.equal(activeComplianceException([exception()], 'SAAR', on('2026-06-01'), 'UTC')?.id, 'e1');
});

test('a revoked exception still covers reporting dates before it was revoked', () => {
  const revoked = exception({revokedAt: '2026-09-10T18:00:00.000Z', revokedBy: 'Test Operator'});
  assert.equal(activeComplianceException([revoked], 'SAAR', on('2026-08-01'), 'UTC')?.id, 'e1');
  assert.equal(activeComplianceException([revoked], 'SAAR', on('2026-09-10'), 'UTC'), undefined);
  assert.equal(activeComplianceException([revoked], 'SAAR', on('2026-11-30'), 'UTC'), undefined);
});

test('today is unchanged: active until it expires, never once revoked', () => {
  assert.equal(activeComplianceException([exception()], 'SAAR', on('2026-11-30'), 'UTC')?.id, 'e1');
  assert.equal(activeComplianceException([exception()], 'SAAR', on('2027-01-01'), 'UTC'), undefined);
  assert.equal(
    activeComplianceException([exception({revokedAt: 'not a date'})], 'SAAR', on('2026-11-30'), 'UTC'),
    undefined
  );
  assert.equal(
    activeComplianceException([exception({createdAt: ''})], 'SAAR', on('2026-11-30'), 'UTC')?.id,
    'e1',
    'an exception without a readable approval time still counts'
  );
});
