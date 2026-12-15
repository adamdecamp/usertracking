import assert from 'node:assert/strict';
// registerHooks first shipped in Node 22.15.0 (CI and .node-version pin 22.23.3), so this file needs Node 22.15 or later.
import {registerHooks} from 'node:module';
import test from 'node:test';
import {readSource} from './support/read-source.ts';

// manifest-service.ts uses extensionless relative imports (resolved by Next), which Node's ESM loader refuses.
// Retry such imports with .ts so the real decoder can be exercised here. Hooks apply to this test process only.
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
const {decodeTrackerManifest} = await import('../app/application/manifest-service.ts');

// Code only: comments may use the word as in prose.
const source = readSource(new URL('../app/application/manifest-service.ts', import.meta.url), 'utf8')
  .replace(/\/\*[\s\S]*?\*\//g, '')
  .replace(/\/\/.*$/gm, '');

const provenance = {source: 'Filename', detail: 'd', verifiedAtUtc: '2026-01-01T00:00:00Z', filename: 'f.pdf'};
const exception = {
  id: 'e1',
  artifact: 'SAAR',
  reason: 'r',
  approvedBy: 'b',
  createdAt: 'c',
  createdBy: 'cb',
  expiresOn: '2027-01-01'
};
function manifest() {
  return {
    version: 13,
    minimumApplicationVersion: '1.0.0',
    lastWriterVersion: '1.0.0',
    systems: [{id: 's1', name: 'N', type: 'T', organization: 'O', archived: true, timeZone: 'America/Denver'}],
    users: [
      {
        id: 'u9',
        systemId: 's1',
        organization: 'O',
        affiliatedOrganizations: ['A'],
        last: 'L',
        first: 'F',
        middle: 'M',
        email: 'e@x',
        disabled: false,
        roles: ['DTA', 'General'],
        privilegedUsernames: ['jdoe_SA'],
        privilegedTypes: ['DBA'],
        artifacts: [
          {
            kind: 'saar',
            filename: 'a.pdf',
            sha256: 'a'.repeat(64),
            storedAt: '2026-01-01',
            storedBy: 'me',
            source: 'Sync',
            recognitionAliasId: 'r1',
            recognitionReviewRequired: false
          }
        ],
        extractionProvenance: {identity: provenance, organization: {...provenance, source: 'Operator'}},
        changes: [
          {
            timestamp: 't',
            actor: 'a',
            action: 'x',
            description: 'd',
            rolesBefore: [],
            rolesAfter: ['General'],
            files: []
          }
        ],
        exceptions: [exception]
      }
    ],
    recognitionAliases: [
      {
        id: 'r1',
        systemId: 's1',
        normalizedPattern: 'p',
        organization: 'O',
        userId: 'u9',
        artifactKind: 'saar',
        operator: 'op',
        createdAtUtc: '2026-01-01T00:00:00Z',
        originalFilename: 'o',
        affectedFilenames: ['a'],
        revokedAtUtc: '2026-02-01T00:00:00Z',
        revokedBy: 'z'
      }
    ]
  };
}
type Manifest = ReturnType<typeof manifest>;
const decodeWith = (change: (value: Manifest) => void) => {
  const value = manifest();
  change(value);
  return decodeTrackerManifest(JSON.parse(JSON.stringify(value)));
};

// `x!` followed by member access, index, call end, separator, colon, brace, `?` or whitespace. `!=`, `!==` and `!!x` do not match.
const nonNullAssertion = /[\w)\]]!(?=[.;,)\][}:\s?])/;

test('the non-null pin catches the common forms and ignores inequality and negation', () => {
  for (const sample of ['a!.b', 'a![0]', 'f(a!)', 'a!;', 'a!,', '{a!}', 'a!:b', 'a! ', 'x[0]!.y', 'f()!.y', 'a!?.b'])
    assert.match(sample, nonNullAssertion, sample);
  for (const sample of ['a!==b', 'a!=b', 'return!!value', '!a', 'if(!a)'])
    assert.doesNotMatch(sample, nonNullAssertion, sample);
});

test('manifest-service has no type assertions or non-null assertions left', () => {
  assert.doesNotMatch(source, /\sas (?!const\b)[A-Za-z{([]/, 'no `as T` casts');
  assert.doesNotMatch(source, /as unknown as/);
  assert.doesNotMatch(source, nonNullAssertion, 'no non-null assertions');
  assert.match(
    source,
    /function objectLike\(value:unknown\):value is Record<string,unknown>\{return!!value&&typeof value==='object'\}/
  );
});

test('a well-formed manifest decodes and canonicalizes exactly as before', () => {
  const decoded = decodeWith(() => {});
  assert.ok(decoded);
  assert.equal(decoded.systems[0]?.archived, false);
  const user = decoded.users[0];
  assert.ok(user);
  assert.deepEqual(user.roles, ['Privileged', 'General']);
  assert.deepEqual(user.privilegedUsernames, ['jdoe_SA']);
  assert.equal(user.artifacts[0]?.kind, 'SAAR');
  assert.equal(user.artifacts[0]?.source, 'Sync');
  assert.deepEqual(user.extractionProvenance?.organization, {...provenance, source: 'Operator'});
  assert.equal(user.changes?.length, 1);
  assert.deepEqual(user.exceptions, [exception]);
  assert.equal(decoded.recognitionAliases[0]?.artifactKind, 'SAAR');
  assert.deepEqual(decoded.recognitionAliases[0]?.affectedFilenames, ['a']);
});

test('the guards refuse the same malformed values the casts let the field checks refuse', () => {
  assert.equal(
    decodeWith(value => Reflect.set(value.systems, 0, null)),
    undefined
  );
  assert.equal(
    decodeWith(value => Reflect.set(value.systems, 0, 'system')),
    undefined
  );
  // Arrays still pass the object test and are then refused by the field checks.
  assert.equal(
    decodeWith(value => Reflect.set(value.users, 0, [])),
    undefined
  );
  assert.equal(
    decodeWith(value => Reflect.set(value.users[0]?.artifacts[0] ?? {}, 'source', 'Bogus')),
    undefined
  );
  assert.equal(
    decodeWith(value => Reflect.set(value.users[0]?.artifacts[0] ?? {}, 'storedAt', 5)),
    undefined
  );
  assert.equal(
    decodeWith(value => Reflect.set(value.users[0] ?? {}, 'extractionProvenance', {other: provenance})),
    undefined
  );
  assert.equal(
    decodeWith(value =>
      Reflect.set(value.users[0] ?? {}, 'extractionProvenance', {identity: {...provenance, source: 'X'}})
    ),
    undefined
  );
  assert.equal(
    decodeWith(value =>
      Reflect.set(value.users[0] ?? {}, 'extractionProvenance', {identity: {...provenance, filename: 1}})
    ),
    undefined
  );
  assert.equal(
    decodeWith(value => Reflect.set(value.users[0] ?? {}, 'privilegedUsernames', [1])),
    undefined
  );
  assert.equal(
    decodeWith(value => Reflect.set(value.recognitionAliases[0] ?? {}, 'affectedFilenames', [1])),
    undefined
  );
  assert.equal(
    decodeWith(value => Reflect.set(value.recognitionAliases[0] ?? {}, 'revokedBy', null)),
    undefined
  );
});

test('optional fields may still be left out', () => {
  const decoded = decodeWith(value => {
    const user = value.users[0],
      artifact = user?.artifacts[0],
      alias = value.recognitionAliases[0];
    for (const key of ['sha256', 'storedAt', 'storedBy', 'source', 'recognitionAliasId', 'recognitionReviewRequired'])
      if (artifact) Reflect.deleteProperty(artifact, key);
    if (user) Reflect.deleteProperty(user, 'privilegedUsernames');
    for (const key of ['userId', 'artifactKind', 'revokedAtUtc', 'revokedBy'])
      if (alias) Reflect.deleteProperty(alias, key);
    if (user) Reflect.set(user.extractionProvenance.identity, 'filename', undefined);
  });
  assert.ok(decoded);
  assert.deepEqual(decoded.users[0]?.privilegedUsernames, []);
  assert.equal(decoded.users[0]?.artifacts[0]?.source, undefined);
  assert.equal(decoded.recognitionAliases[0]?.userId, undefined);
});

test('malformed changes and exceptions are dropped, not fatal', () => {
  const decoded = decodeWith(value => {
    const user = value.users[0];
    if (!user) return;
    Reflect.set(user, 'changes', [null, 'x', {...user.changes[0], files: [1]}, user.changes[0]]);
    Reflect.set(user, 'exceptions', [null, {...exception, expiresOn: 20270101}, {...exception, id: 'e2'}]);
  });
  assert.equal(decoded?.users[0]?.changes?.length, 1);
  assert.deepEqual(
    decoded?.users[0]?.exceptions?.map(item => item.id),
    ['e2']
  );
});

test('an expiresOn that is not a string is dropped (the old regex test coerced ["2027-01-01"] to a match)', () => {
  const decoded = decodeWith(value => Reflect.set(value.users[0]?.exceptions[0] ?? {}, 'expiresOn', ['2027-01-01']));
  assert.ok(decoded, 'the manifest still opens');
  assert.deepEqual(decoded.users[0]?.exceptions, []);
});
