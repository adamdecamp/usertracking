import assert from 'node:assert/strict';
import test from 'node:test';
import type {UserRecord} from '../app/domain/tracker-models.ts';
import {userNextSteps} from '../app/application/user-next-steps.ts';
import {daysToDueFor, daysUntilDueFor, requiredKinds, statusFor} from '../app/user-status-utils.ts';
import {elementAt} from './support/defined.ts';

const asOf = new Date('2026-12-01T12:00:00Z');
const base = {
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
  artifacts: []
} as unknown as UserRecord;
const file = (kind: string, date: string) => ({
  kind,
  filename: `Shaw_Vivian_GOV_${kind.replace(/[^A-Za-z0-9]+/g, '_')}_${date}.pdf`
});
const user = {...base, artifacts: requiredKinds(base).map(kind => file(kind, '01JUN2026'))};

test('the fixture has every required item current and none due within 30 days', () => {
  for (const kind of requiredKinds(user)) {
    assert.equal(statusFor(user, kind, asOf), 'Current', kind);
    assert.equal(daysUntilDueFor(user, kind, asOf), undefined, kind);
  }
});

test('days to due are counted at any distance', () => {
  const counted = requiredKinds(user)
    .map(kind => daysToDueFor(user, kind, asOf))
    .filter((value): value is number => value !== undefined);
  assert.ok(counted.length > 0, 'at least one required item expires');
  assert.ok(
    counted.every(value => value > 30),
    'all of them are more than 30 days out'
  );
});

test('User Next Steps names the next item due when everything is current', () => {
  const next = userNextSteps(user, asOf),
    expiring = elementAt(
      requiredKinds(user)
        .map(kind => ({kind, days: daysToDueFor(user, kind, asOf)}))
        .filter((item): item is {kind: string; days: number} => item.days !== undefined)
        .sort((left, right) => left.days - right.days),
      0
    );
  assert.equal(next.summary, 'Nothing is needed now. Every required item is current.');
  assert.ok(next.steps.includes(`Next item due: ${expiring.kind} in ${expiring.days} days.`), next.steps.join(' | '));
});
