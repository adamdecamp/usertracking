import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import {test} from 'node:test';
import {
  compareApplicationVersions,
  currentManifestVersion,
  migrateAuditEntryPayload,
  migrateBackupPayload,
  migrateManifestPayload,
  migrateSyncIndexPayload,
  rollbackManifestV6ToV5,
  rollbackManifestV7ToV6,
  rollbackManifestV8ToV7,
  rollbackManifestV9ToV8,
  rollbackManifestV10ToV9,
  rollbackManifestV11ToV10
} from '../app/data-migrations.ts';
import {applicationVersion} from '../app/version.ts';
import {elementAt} from './support/defined.ts';

const fixture = (name: string) =>
  JSON.parse(readSource(new URL(`./fixtures/migrations/${name}`, import.meta.url), 'utf8')) as unknown;
const current = (value: Record<string, unknown>) => ({
  version: currentManifestVersion,
  minimumApplicationVersion: applicationVersion,
  lastWriterVersion: applicationVersion,
  ...value
});

test('migrates released manifest v1 to the current schema without changing identity data', () => {
  const migrated = migrateManifestPayload(fixture('manifest-v1.json'))!;
  assert.equal(migrated.version, currentManifestVersion);
  const user = elementAt(migrated.users as Record<string, unknown>[], 0);
  assert.equal(user.last, 'Sample');
  assert.deepEqual(user.affiliatedOrganizations, []);
  assert.deepEqual(user.privilegedTypes, []);
  assert.deepEqual(user.exceptions, []);
});

test('accepts each currently released persisted format and rejects future versions', () => {
  const v2 = migrateManifestPayload(fixture('manifest-v2.json'))!;
  assert.equal(v2.version, currentManifestVersion);
  assert.deepEqual(v2.users, []);
  const v2User = migrateManifestPayload({version: 2, systems: [], users: [{id: 'legacy-v2'}]})!;
  assert.deepEqual(elementAt(v2User.users as Record<string, unknown>[], 0).affiliatedOrganizations, []);
  assert.equal(
    (migrateBackupPayload(fixture('backup-v1.json'))!.database as Record<string, unknown>).version,
    currentManifestVersion
  );
  assert.ok(migrateAuditEntryPayload(fixture('audit-v1.json')));
  assert.ok(migrateSyncIndexPayload(fixture('sync-index-v1.json')));
  assert.equal(migrateManifestPayload({version: 999, systems: [], users: []}), undefined);
  assert.equal(migrateBackupPayload({backupVersion: 999, database: {}}), undefined);
  assert.equal(migrateAuditEntryPayload({version: 999}), undefined);
  assert.equal(migrateSyncIndexPayload({version: 999}), undefined);
});

test('migrates v5 to an empty alias store and preserves a v6 alias store', () => {
  const v5 = migrateManifestPayload({
    version: 5,
    minimumApplicationVersion: applicationVersion,
    lastWriterVersion: applicationVersion,
    systems: [],
    users: []
  })!;
  assert.deepEqual(v5.recognitionAliases, []);
  const v6 = migrateManifestPayload(fixture('manifest-v6.json'))!;
  assert.equal(v6.version, currentManifestVersion);
  assert.equal((v6.recognitionAliases as unknown[]).length, 1);
});

test('migrates v6 to v7 without inventing a system time zone and preserves one that is set', () => {
  const fixtureV6 = fixture('manifest-v6.json') as Record<string, unknown>,
    v7 = migrateManifestPayload(fixtureV6)!;
  assert.deepEqual(v7.systems, fixtureV6.systems);
  for (const system of v7.systems as Record<string, unknown>[]) assert.equal('timeZone' in system, false);
  const zoned = migrateManifestPayload(
    current({
      systems: [
        {id: 's1', name: 'System', type: 'Test', organization: 'GOV', archived: false, timeZone: 'America/Denver'}
      ],
      users: []
    })
  )!;
  assert.equal(elementAt(zoned.systems as Record<string, unknown>[], 0).timeZone, 'America/Denver');
});

test('rolls v7 back to v6 by removing only the system time zone', () => {
  const v7 = {
      ...current({
        systems: [
          {id: 's1', name: 'System', type: 'Test', organization: 'GOV', archived: false, timeZone: 'America/Denver'}
        ],
        users: [{id: 'u1'}],
        recognitionAliases: []
      }),
      version: 7
    },
    rolled = rollbackManifestV7ToV6(v7)!;
  assert.equal(rolled.version, 6);
  assert.deepEqual(rolled.systems, [{id: 's1', name: 'System', type: 'Test', organization: 'GOV', archived: false}]);
  assert.deepEqual(rolled.users, [{id: 'u1'}]);
  assert.equal(rollbackManifestV7ToV6({...v7, version: 6}), undefined);
});

test('rolls v6 back to v5 by removing only additive alias metadata', () => {
  const fixtureV6 = fixture('manifest-v6.json') as Record<string, unknown>,
    rolled = rollbackManifestV6ToV5(fixtureV6)!;
  assert.equal(rolled.version, 5);
  assert.equal('recognitionAliases' in rolled, false);
  assert.deepEqual(rolled.systems, fixtureV6.systems);
  assert.deepEqual(rolled.users, fixtureV6.users);
});

test('normalizes multi-value affiliated organizations in current manifests', () => {
  const migrated = migrateManifestPayload(
    current({
      systems: [],
      users: [
        {id: 'u1', affiliatedOrganizations: [' Agency One ', 'agency one', 'Prime Contractor', 'Subcontractor Blue']}
      ]
    })
  )!;
  const users = migrated.users as Array<{affiliatedOrganizations: string[]}>;
  assert.deepEqual(elementAt(users, 0).affiliatedOrganizations, [
    'Agency One',
    'Prime Contractor',
    'Subcontractor Blue'
  ]);
});

test('normalizes privileged account types case-insensitively in current manifests', () => {
  const migrated = migrateManifestPayload(
    current({systems: [{id: 's1'}], users: [{id: 'u1', privilegedTypes: ['DEV', 'dev', '_Dev', 'DTA']}]})
  )!;
  const users = migrated.users as Array<{privilegedTypes: string[]}>;
  assert.deepEqual(elementAt(users, 0).privilegedTypes, ['DEV', 'DTA']);
});

test('repairs historical change entries that predate the persisted array fields', () => {
  const migrated = migrateManifestPayload(
    current({
      systems: [],
      users: [
        {
          id: 'u1',
          changes: [
            {
              timestamp: '2026-01-01T00:00:00Z',
              actor: 'operator',
              action: 'Legacy update',
              description: 'Historical record'
            }
          ]
        }
      ]
    })
  )!;
  const users = migrated.users as Array<{
    changes: Array<{rolesBefore: string[]; rolesAfter: string[]; files: string[]}>;
  }>;
  assert.deepEqual(elementAt(users, 0).changes[0], {
    timestamp: '2026-01-01T00:00:00Z',
    actor: 'operator',
    action: 'Legacy update',
    description: 'Historical record',
    rolesBefore: [],
    rolesAfter: [],
    files: []
  });
});

test('does not use compatibility defaults to hide malformed persisted arrays', () => {
  const malformed = current({
    systems: [{id: 's1', name: 'System', type: 'Test', organization: 'GOV', archived: false}],
    users: [
      {
        id: 'u1',
        systemId: 's1',
        organization: 'GOV',
        last: 'Sample',
        first: 'User',
        middle: '',
        email: 'user@example.mil',
        disabled: false,
        roles: ['General'],
        privilegedUsernames: [],
        privilegedTypes: [],
        artifacts: [],
        changes: [
          {
            timestamp: '2026-01-01T00:00:00Z',
            actor: 'operator',
            action: 'Malformed',
            description: 'Invalid array must fail closed.',
            rolesBefore: [],
            rolesAfter: [],
            files: null
          }
        ],
        exceptions: []
      }
    ]
  });
  const migrated = migrateManifestPayload(malformed)!;
  const users = migrated.users as Array<{changes: Array<{files: unknown}>}>;
  assert.equal(elementAt(elementAt(users, 0).changes, 0).files, null);
});

test('migrates version 3 manifests through extraction provenance and client compatibility schema version 5', () => {
  const migrated = migrateManifestPayload({version: 3, systems: [], users: [{id: 'u1'}]})!;
  assert.equal(migrated.version, currentManifestVersion);
  assert.equal(migrated.minimumApplicationVersion, applicationVersion);
  assert.deepEqual(elementAt(migrated.users as Array<{extractionProvenance: unknown}>, 0).extractionProvenance, {});
});

test('rejects a current manifest that omits its client compatibility metadata', () => {
  assert.equal(migrateManifestPayload({version: currentManifestVersion, systems: [], users: []}), undefined);
});

test('enforces the persisted minimum client version policy', () => {
  assert.equal(compareApplicationVersions('1.3.17', '1.3.17'), 0);
  assert.equal(compareApplicationVersions('1.3.18', '1.3.17'), 1);
  assert.equal(compareApplicationVersions('1.3.16', '1.3.17'), -1);
  assert.equal(compareApplicationVersions('invalid', '1.3.17'), undefined);
  assert.equal(compareApplicationVersions('1.9.10', '1.9.9'), 1, 'numbers, not text');
  assert.equal(compareApplicationVersions('1.9.9', '1.9.10'), -1);
  assert.equal(
    migrateManifestPayload({
      version: currentManifestVersion,
      minimumApplicationVersion: '999.0.0',
      lastWriterVersion: '999.0.0',
      systems: [],
      users: []
    }),
    undefined
  );
  assert.equal(
    migrateManifestPayload({
      version: currentManifestVersion,
      minimumApplicationVersion: 'invalid',
      lastWriterVersion: applicationVersion,
      systems: [],
      users: []
    }),
    undefined
  );
});

const contact = {
  id: 'c1',
  organization: 'GOV',
  position: 'ISSM',
  name: 'Jordan Lee',
  methods: [
    {type: 'Email', value: 'jordan.lee@example.mil'},
    {type: 'Phone', value: '(555) 555-0100 x12'}
  ]
};

test('migrates v7 to v8 without inventing contacts and preserves organization contacts that are set', () => {
  const v7 = migrateManifestPayload({
    version: 7,
    minimumApplicationVersion: applicationVersion,
    lastWriterVersion: applicationVersion,
    systems: [
      {id: 's1', name: 'System', type: 'Test', organization: 'GOV', archived: false, timeZone: 'America/Denver'}
    ],
    users: [],
    recognitionAliases: []
  })!;
  assert.equal(v7.version, currentManifestVersion);
  assert.equal('organizationContacts' in elementAt(v7.systems as Record<string, unknown>[], 0), false);
  const withContacts = migrateManifestPayload(
    current({
      systems: [
        {id: 's1', name: 'System', type: 'Test', organization: 'GOV', archived: false, organizationContacts: [contact]}
      ],
      users: [],
      recognitionAliases: []
    })
  )!;
  assert.deepEqual(elementAt(withContacts.systems as Record<string, unknown>[], 0).organizationContacts, [contact]);
});

test('rolls v8 back to v7 by removing only organization contacts', () => {
  const v8 = {
      ...current({
        systems: [
          {
            id: 's1',
            name: 'System',
            type: 'Test',
            organization: 'GOV',
            archived: false,
            timeZone: 'America/Denver',
            organizationContacts: [contact]
          }
        ],
        users: [{id: 'u1'}],
        recognitionAliases: []
      }),
      version: 8
    },
    rolled = rollbackManifestV8ToV7(v8)!;
  assert.equal(rolled.version, 7);
  assert.deepEqual(rolled.systems, [
    {id: 's1', name: 'System', type: 'Test', organization: 'GOV', archived: false, timeZone: 'America/Denver'}
  ]);
  assert.deepEqual(rolled.users, [{id: 'u1'}]);
  assert.equal(rollbackManifestV8ToV7({...v8, version: 7}), undefined);
});

const queued = {
  id: 'm1',
  work: 'archive-user',
  userId: 'u1',
  userLabel: 'Test, Synthetic',
  requestedAt: '2026-11-25T12:00:00.000Z',
  requestedBy: 'Operator'
};

test('migrates v8 forward without inventing pending file moves and keeps a queue that is set', () => {
  assert.equal(currentManifestVersion, 14);
  const v8 = migrateManifestPayload({
    version: 8,
    minimumApplicationVersion: applicationVersion,
    lastWriterVersion: applicationVersion,
    systems: [
      {id: 's1', name: 'System', type: 'Test', organization: 'GOV', archived: false, organizationContacts: [contact]}
    ],
    users: [],
    recognitionAliases: []
  })!;
  assert.equal(v8.version, currentManifestVersion);
  assert.equal('pendingEvidenceMoves' in elementAt(v8.systems as Record<string, unknown>[], 0), false);
  const withQueue = migrateManifestPayload(
    current({
      systems: [
        {id: 's1', name: 'System', type: 'Test', organization: 'GOV', archived: false, pendingEvidenceMoves: [queued]}
      ],
      users: [],
      recognitionAliases: []
    })
  )!;
  assert.deepEqual(elementAt(withQueue.systems as Record<string, unknown>[], 0).pendingEvidenceMoves, [queued]);
});

test('rolls v9 back to v8 only when no file move is still waiting', () => {
  const empty = current({
      systems: [
        {
          id: 's1',
          name: 'System',
          type: 'Test',
          organization: 'GOV',
          archived: false,
          organizationContacts: [contact],
          pendingEvidenceMoves: []
        }
      ],
      users: [{id: 'u1'}],
      recognitionAliases: []
    }),
    rolled = rollbackManifestV9ToV8({...empty, version: 9})!;
  assert.equal(rolled.version, 8);
  assert.deepEqual(rolled.systems, [
    {id: 's1', name: 'System', type: 'Test', organization: 'GOV', archived: false, organizationContacts: [contact]}
  ]);
  assert.equal(
    rollbackManifestV9ToV8({
      ...current({
        systems: [
          {id: 's1', name: 'System', type: 'Test', organization: 'GOV', archived: false, pendingEvidenceMoves: [queued]}
        ],
        users: [],
        recognitionAliases: []
      }),
      version: 9
    }),
    undefined,
    'v8 would forget the waiting move, so rollback must wait for Session Commit'
  );
  assert.equal(rollbackManifestV9ToV8({...empty, version: 8}), undefined);
});

test('migrates v9 to v10 without inventing compliance history, and rolls v10 back by dropping only that history', () => {
  const v9 = migrateManifestPayload({
    version: 9,
    minimumApplicationVersion: applicationVersion,
    lastWriterVersion: applicationVersion,
    systems: [{id: 's1', name: 'System', type: 'Test', organization: 'GOV', archived: false}],
    users: [{id: 'u1', systemId: 's1'}],
    recognitionAliases: []
  })!;
  assert.equal(v9.version, currentManifestVersion);
  assert.equal('complianceLog' in elementAt(v9.users as Record<string, unknown>[], 0), false);
  const log = [
      {on: '2026-11-01', compliant: false},
      {on: '2026-11-20', compliant: true}
    ],
    withLog = current({
      systems: [{id: 's1', name: 'System', type: 'Test', organization: 'GOV', archived: false}],
      users: [{id: 'u1', systemId: 's1', complianceLog: log}],
      recognitionAliases: []
    });
  assert.deepEqual(
    elementAt(migrateManifestPayload(withLog)!.users as Record<string, unknown>[], 0).complianceLog,
    log
  );
  const rolled = rollbackManifestV10ToV9({...withLog, version: 10})!;
  assert.equal(rolled.version, 9);
  assert.deepEqual(rolled.users, [{id: 'u1', systemId: 's1'}]);
  assert.equal(rollbackManifestV10ToV9({...withLog, version: 9}), undefined);
});

test('migrates v10 to v11 without inventing SAAR requests, and rolls v11 back only when no system has one', () => {
  const system = {id: 's1', name: 'System', type: 'Test', organization: 'GOV', archived: false};
  const v10 = migrateManifestPayload({
    version: 10,
    minimumApplicationVersion: applicationVersion,
    lastWriterVersion: applicationVersion,
    systems: [system],
    users: [],
    recognitionAliases: []
  })!;
  assert.equal(v10.version, currentManifestVersion);
  assert.equal('saarRequests' in elementAt(v10.systems as Record<string, unknown>[], 0), false);
  const request = {id: 'r1', status: 'open'},
    withRequest = current({systems: [{...system, saarRequests: [request]}], users: [], recognitionAliases: []});
  assert.deepEqual(
    elementAt(migrateManifestPayload(withRequest)!.systems as Record<string, unknown>[], 0).saarRequests,
    [request]
  );
  assert.equal(rollbackManifestV11ToV10({...withRequest, version: 11}), undefined, 'v10 would forget the SAAR request');
  const rolled = rollbackManifestV11ToV10({
    ...current({systems: [{...system, saarRequests: []}], users: [], recognitionAliases: []}),
    version: 11
  })!;
  assert.equal(rolled.version, 10);
  assert.deepEqual(rolled.systems, [system]);
  assert.equal(rollbackManifestV11ToV10({...withRequest, version: 10}), undefined);
});
