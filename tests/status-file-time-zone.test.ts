import assert from 'node:assert/strict';
import test from 'node:test';
import {createOrganizationStatusPackage, parseOrganizationStatusPackage} from '../app/organization-status-package.ts';
import {organizationStatusPayload} from '../app/application/organization-share-email.ts';
import {offlineSnapshotRecords} from '../app/application/offline-snapshot.ts';
import {registerSystemTimeZones} from '../app/compliance-time-zone.ts';
import type {SystemRecord, UserRecord} from '../app/domain/tracker-models.ts';

// Synthetic records only; no operational data.
registerSystemTimeZones([{id: 's1', timeZone: 'UTC'}]);
const system: SystemRecord = {
  id: 's1',
  name: 'Synthetic',
  type: 'Test',
  organization: 'GOV',
  archived: false,
  timeZone: 'America/Denver'
};
const users: UserRecord[] = [
  {
    id: 'u1',
    systemId: 's1',
    organization: 'GOV',
    affiliatedOrganizations: [],
    last: 'Ames',
    first: 'Test',
    middle: '',
    email: 'ames@example.test',
    disabled: false,
    roles: ['General'],
    privilegedUsernames: [],
    privilegedTypes: [],
    artifacts: [{kind: 'DoD Cyber Cert', filename: 'Ames_Test_(GOV)_DoD_Cyber_Cert_01MAR2026.pdf.zip'}]
  }
];
const asOf = new Date('2026-11-27T12:00:00Z');

test('a status file carries its system’s time zone, so its reader judges due dates on the same day', async () => {
  const created = await createOrganizationStatusPackage(organizationStatusPayload(system, users, 'GOV', asOf)),
    parsed = await parseOrganizationStatusPackage(JSON.stringify(created));
  assert.equal(parsed.payload.system.timeZone, 'America/Denver', 'the integrity check passes with the zone included');
  assert.equal(
    offlineSnapshotRecords(parsed.payload).system.timeZone,
    'America/Denver',
    'the opened snapshot uses the system’s zone'
  );
});

test('a status file from a system without its own zone is unchanged, and a damaged zone is refused', async () => {
  const plain = organizationStatusPayload({...system, timeZone: undefined}, users, 'GOV', asOf);
  assert.deepEqual(Object.keys(plain.system), ['id', 'name', 'type'], 'nothing new is written');
  const plainParsed = await parseOrganizationStatusPackage(
    JSON.stringify(await createOrganizationStatusPackage(plain))
  );
  assert.equal(plainParsed.payload.system.timeZone, undefined);
  assert.equal(offlineSnapshotRecords(plainParsed.payload).system.timeZone, undefined);
  const created = await createOrganizationStatusPackage(organizationStatusPayload(system, users, 'GOV', asOf));
  const zoned = structuredClone(created) as {payload: {system: {timeZone: unknown}}};
  zoned.payload.system.timeZone = 'Not/AZone';
  await assert.rejects(
    parseOrganizationStatusPackage(JSON.stringify(zoned)),
    /time zone in this status file is invalid/
  );
  const edited = structuredClone(created) as {payload: {system: {timeZone: string}}};
  edited.payload.system.timeZone = 'UTC';
  await assert.rejects(
    parseOrganizationStatusPackage(JSON.stringify(edited)),
    /SHA-256 integrity check/,
    'a changed zone fails the integrity check'
  );
});
