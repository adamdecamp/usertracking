import assert from 'node:assert/strict';
import test from 'node:test';
import type {UserRecord} from '../app/domain/tracker-models.ts';
import {isDueWithin30Days, newestArtifactFor, statusFor} from '../app/user-status-utils.ts';

const user = {
  id: 'u1',
  systemId: 's1',
  organization: 'GOV',
  affiliatedOrganizations: [],
  last: 'Shaw',
  first: 'Vivian',
  middle: '',
  email: 'vivian.shaw@example.test',
  disabled: false,
  roles: ['General'],
  privilegedUsernames: [],
  privilegedTypes: [],
  artifacts: [
    {kind: 'DoD Cyber Cert', filename: 'Shaw_Vivian_GOV_DoD_Cyber_Cert_01JAN2025.pdf'},
    {kind: 'DoD Cyber Cert', filename: 'Shaw_Vivian_GOV_DoD_Cyber_Cert_01NOV2026.pdf'}
  ]
} as unknown as UserRecord;

test('a past reporting date ignores evidence dated after it', () => {
  const asOf = new Date('2026-06-15T12:00:00Z');
  assert.equal(
    newestArtifactFor(user, 'DoD Cyber Cert', asOf)?.filename,
    'Shaw_Vivian_GOV_DoD_Cyber_Cert_01JAN2025.pdf'
  );
  assert.equal(statusFor(user, 'DoD Cyber Cert', asOf), 'Overdue');
  assert.equal(isDueWithin30Days(user, 'DoD Cyber Cert', asOf), false);
});

test('a reporting date before any evidence reports the item missing', () => {
  assert.equal(statusFor(user, 'DoD Cyber Cert', new Date('2024-12-01T12:00:00Z')), 'Missing');
});

test('the newest evidence still decides the status after it is dated', () => {
  assert.equal(statusFor(user, 'DoD Cyber Cert', new Date('2026-11-30T12:00:00Z')), 'Current');
});
