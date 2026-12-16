import assert from 'node:assert/strict';
// registerHooks first shipped in Node 22.15.0 (CI and .node-version pin 22.23.3), so this file needs Node 22.15 or later.
import {registerHooks} from 'node:module';
import test from 'node:test';
import type {RecognitionAlias, SystemRecord, TrackerDatabase, UserRecord} from '../app/domain/tracker-models.ts';

// manifest-service.ts uses extensionless relative imports (resolved by Next), which Node's ESM loader refuses.
// Retry such imports with .ts so the real function can be exercised here. Hooks apply to this test process only.
registerHooks({
  resolve(specifier, context, nextResolve) {
    try {
      return nextResolve(specifier, context);
    } catch (error) {
      if (
        specifier.startsWith('.') &&
        error instanceof Error &&
        'code' in error &&
        error.code === 'ERR_MODULE_NOT_FOUND'
      )
        return nextResolve(`${specifier}.ts`, context);
      throw error;
    }
  }
});
const {stripDemoData} = await import('../app/application/manifest-service.ts');

// Synthetic records only; no operational data.
const system = (id: string, name: string): SystemRecord => ({
  id,
  name,
  type: 'Business System',
  organization: 'Example',
  archived: false
});
const user = (id: string, systemId: string): UserRecord => ({
  id,
  systemId,
  organization: 'Example',
  affiliatedOrganizations: [],
  last: 'Sample',
  first: 'Jordan',
  middle: '',
  email: `${id}@example.test`,
  disabled: false,
  roles: ['General'],
  privilegedUsernames: [],
  privilegedTypes: [],
  artifacts: [],
  changes: [],
  exceptions: []
});
const alias = (id: string, systemId: string): RecognitionAlias => ({
  id,
  systemId,
  normalizedPattern: 'SAMPLE',
  userId: 'r1',
  organization: 'Example',
  operator: 'operator',
  createdAtUtc: '2026-01-01T00:00:00Z',
  originalFilename: 'Sample.pdf',
  affectedFilenames: []
});
const database = (
  systems: SystemRecord[],
  users: UserRecord[] = [],
  aliases: RecognitionAlias[] = []
): TrackerDatabase => ({
  systems,
  users,
  recognitionAliases: aliases
});

test('a real system named like an old demo system is kept with its users and aliases', () => {
  for (const name of ['Atlas Operations Network', 'Sentinel Records Environment', 'Legacy Personnel Portal']) {
    const id = '0f8e2a4c-1b3d-4e5f-8a9b-0c1d2e3f4a5b',
      data = database([system(id, name)], [user('r1', id)], [alias('a1', id)]),
      clean = stripDemoData(data);
    assert.deepEqual(clean, data, name);
  }
});

test('a real system that happens to use a demo id with another name is kept', () => {
  const data = database([system('atlas', 'Example Mission Network')], [user('r1', 'atlas')]);
  assert.deepEqual(stripDemoData(data), data);
});

test('the old demo systems (demo id and demo name together) and the demo users are still removed', () => {
  const real = system('0f8e2a4c-1b3d-4e5f-8a9b-0c1d2e3f4a5b', 'Example Records System'),
    clean = stripDemoData(
      database(
        [
          system('atlas', 'Atlas Operations Network'),
          system('sentinel', 'Sentinel Records Environment'),
          system('legacy', 'Legacy Personnel Portal'),
          real
        ],
        [user('u1', 'atlas'), user('u2', 'atlas'), user('u3', 'sentinel'), user('u4', 'legacy'), user('r1', real.id)],
        [alias('a1', 'atlas'), alias('a2', real.id)]
      )
    );
  assert.deepEqual(
    clean.systems.map(item => item.id),
    [real.id]
  );
  assert.deepEqual(
    clean.users.map(item => item.id),
    ['r1']
  );
  assert.deepEqual(
    clean.recognitionAliases.map(item => item.id),
    ['a2']
  );
});
